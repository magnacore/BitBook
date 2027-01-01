// SPDX-License-Identifier: GPL-3.0-or-later
//! The gRPC service (`bitbook.sidecar.v1.Sidecar`): checks the session token on every call and forwards to
//! the [`Node`]. Everything but `GetVersion` and `Start` needs a started node.

use std::pin::Pin;
use std::sync::Arc;

use tokio::sync::{Mutex, Notify, mpsc};
use tokio_stream::wrappers::{BroadcastStream, ReceiverStream};
use tokio_stream::{Stream, StreamExt};
use tonic::metadata::MetadataMap;
use tonic::{Request, Response, Status, Streaming};

use crate::api::API_VERSION;
use crate::api::v1::{self, sidecar_server::Sidecar};
use crate::bootstrap::Launch;
use crate::events::EventBus;
use crate::node::{Node, StartConfig};
use crate::requests::{Outcome, RequestHub};
use crate::{BITBOOK_ALPN, FORMAT_VERSION};

/// The metadata key carrying the session token (hex).
pub const TOKEN_METADATA: &str = "x-bitbook-sidecar-token";

/// The pinned iroh version (root invariant 9), reported by `GetVersion`.
pub const IROH_VERSION: &str = "1.2.0";

/// The most hashes in one `KeptBlobs`: about 34 KiB.
const BLOBS_PER_MESSAGE: usize = 1000;

type BoxStream<T> = Pin<Box<dyn Stream<Item = Result<T, Status>> + Send>>;

/// Checks the session token in `metadata` in constant time.
///
/// # Errors
///
/// `UNAUTHENTICATED` when it's missing or wrong.
pub fn check_token(expected: &[u8; 32], metadata: &MetadataMap) -> Result<(), Status> {
    let presented = metadata
        .get(TOKEN_METADATA)
        .and_then(|v| v.to_str().ok())
        .and_then(decode_hex)
        .ok_or_else(|| Status::unauthenticated("missing session token"))?;
    let difference = presented
        .iter()
        .zip(expected)
        .fold(u8::from(presented.len() != 32), |acc, (a, b)| acc | (a ^ b));
    if difference == 0 {
        Ok(())
    } else {
        Err(Status::unauthenticated("wrong session token"))
    }
}

/// Encodes a token as the lowercase hex the metadata carries.
#[must_use]
pub fn encode_hex(bytes: &[u8]) -> String {
    use std::fmt::Write;
    bytes
        .iter()
        .fold(String::with_capacity(bytes.len() * 2), |mut hex, byte| {
            let _ = write!(hex, "{byte:02x}");
            hex
        })
}

fn decode_hex(text: &str) -> Option<Vec<u8>> {
    if !text.len().is_multiple_of(2) {
        return None;
    }
    (0..text.len())
        .step_by(2)
        .map(|i| {
            text.get(i..i + 2)
                .and_then(|pair| u8::from_str_radix(pair, 16).ok())
        })
        .collect()
}

/// The service state.
#[derive(Debug)]
pub struct SidecarService {
    launch: Arc<Launch>,
    node: Mutex<Option<Arc<Node>>>,
    events: EventBus,
    hub: Arc<RequestHub>,
    shutdown: Arc<Notify>,
}

impl SidecarService {
    /// Creates the service. `shutdown` is notified when the daemon calls `Shutdown`.
    #[must_use]
    pub fn new(launch: Launch, shutdown: Arc<Notify>) -> Self {
        Self {
            launch: Arc::new(launch),
            node: Mutex::default(),
            events: EventBus::default(),
            hub: Arc::default(),
            shutdown,
        }
    }

    async fn node(&self) -> Result<Arc<Node>, Status> {
        self.node
            .lock()
            .await
            .clone()
            .ok_or_else(|| Status::failed_precondition("Start hasn't been called"))
    }

    /// Stops the node, if it runs.
    pub async fn stop(&self) {
        if let Some(node) = self.node.lock().await.take() {
            node.shutdown().await;
        }
    }
}

#[tonic::async_trait]
impl Sidecar for SidecarService {
    type ServeStream = BoxStream<v1::IncomingRequest>;
    type FetchStream = BoxStream<v1::FetchProgress>;
    type EventsStream = BoxStream<v1::Event>;
    type ListBlobsStream = BoxStream<v1::KeptBlobs>;

    async fn get_version(
        &self,
        _: Request<v1::GetVersionRequest>,
    ) -> Result<Response<v1::GetVersionResponse>, Status> {
        Ok(Response::new(v1::GetVersionResponse {
            sidecar_version: crate::version().to_owned(),
            api_version: API_VERSION,
            alpn: String::from_utf8_lossy(BITBOOK_ALPN).into_owned(),
            format_version: FORMAT_VERSION,
            iroh_version: IROH_VERSION.to_owned(),
        }))
    }

    async fn start(&self, request: Request<v1::StartRequest>) -> Result<Response<v1::StartResponse>, Status> {
        let config = StartConfig::parse(request.get_ref())?;
        let mut slot = self.node.lock().await;
        if slot.is_some() {
            return Err(Status::failed_precondition("Start was already called"));
        }
        let node = Node::start(&self.launch, config, self.events.clone(), Arc::clone(&self.hub)).await?;
        let response = v1::StartResponse {
            endpoint_id: node.id().as_bytes().to_vec(),
            addresses: Some(node.addresses()),
        };
        *slot = Some(node);
        Ok(Response::new(response))
    }

    async fn get_addresses(
        &self,
        _: Request<v1::GetAddressesRequest>,
    ) -> Result<Response<v1::Addresses>, Status> {
        Ok(Response::new(self.node().await?.addresses()))
    }

    async fn shutdown(
        &self,
        _: Request<v1::ShutdownRequest>,
    ) -> Result<Response<v1::ShutdownResponse>, Status> {
        self.stop().await;
        self.shutdown.notify_one();
        Ok(Response::new(v1::ShutdownResponse {}))
    }

    async fn set_peers(
        &self,
        request: Request<v1::SetPeersRequest>,
    ) -> Result<Response<v1::SetPeersResponse>, Status> {
        self.node().await?.set_peers(&request.get_ref().peers)?;
        Ok(Response::new(v1::SetPeersResponse {}))
    }

    async fn set_feed_access(
        &self,
        request: Request<v1::SetFeedAccessRequest>,
    ) -> Result<Response<v1::SetFeedAccessResponse>, Status> {
        let r = request.get_ref();
        self.node().await?.set_feed_access(&r.feed_id, &r.endpoint_ids)?;
        Ok(Response::new(v1::SetFeedAccessResponse {}))
    }

    async fn update_feed_blobs(
        &self,
        request: Request<v1::UpdateFeedBlobsRequest>,
    ) -> Result<Response<v1::UpdateFeedBlobsResponse>, Status> {
        let r = request.get_ref();
        self.node()
            .await?
            .update_feed_blobs(&r.feed_id, &r.add, &r.remove)?;
        Ok(Response::new(v1::UpdateFeedBlobsResponse {}))
    }

    async fn add_address_hints(
        &self,
        request: Request<v1::AddAddressHintsRequest>,
    ) -> Result<Response<v1::AddAddressHintsResponse>, Status> {
        let r = request.get_ref();
        self.node()
            .await?
            .add_address_hints(&r.endpoint_id, &r.direct, &r.relay)?;
        Ok(Response::new(v1::AddAddressHintsResponse {}))
    }

    async fn set_external_addresses(
        &self,
        request: Request<v1::SetExternalAddressesRequest>,
    ) -> Result<Response<v1::SetExternalAddressesResponse>, Status> {
        self.node()
            .await?
            .set_external_addresses(&request.get_ref().addresses)
            .await?;
        Ok(Response::new(v1::SetExternalAddressesResponse {}))
    }

    async fn set_relays(
        &self,
        request: Request<v1::SetRelaysRequest>,
    ) -> Result<Response<v1::SetRelaysResponse>, Status> {
        self.node().await?.set_relays(&request.get_ref().relays).await?;
        Ok(Response::new(v1::SetRelaysResponse {}))
    }

    async fn set_mdns(
        &self,
        request: Request<v1::SetMdnsRequest>,
    ) -> Result<Response<v1::SetMdnsResponse>, Status> {
        let r = request.get_ref();
        self.node().await?.set_mdns(r.mode, &r.trusted)?;
        Ok(Response::new(v1::SetMdnsResponse {}))
    }

    async fn get_connections(
        &self,
        _: Request<v1::GetConnectionsRequest>,
    ) -> Result<Response<v1::GetConnectionsResponse>, Status> {
        Ok(Response::new(v1::GetConnectionsResponse {
            connections: self.node().await?.connections(),
        }))
    }

    async fn request(
        &self,
        request: Request<v1::OutgoingRequest>,
    ) -> Result<Response<v1::RequestReply>, Status> {
        let (message, seen_at) = self.node().await?.request(request.get_ref()).await?;
        Ok(Response::new(v1::RequestReply { message, seen_at }))
    }

    async fn serve(
        &self,
        request: Request<Streaming<v1::ServeReply>>,
    ) -> Result<Response<Self::ServeStream>, Status> {
        self.node().await?;
        let (sender, receiver) = mpsc::channel(64);
        self.hub.attach(sender);
        let hub = Arc::clone(&self.hub);
        let mut replies = request.into_inner();
        tokio::spawn(async move {
            while let Some(Ok(reply)) = replies.next().await {
                let outcome = match reply.outcome {
                    Some(v1::serve_reply::Outcome::Reply(bytes)) => Outcome::Reply(bytes),
                    _ => Outcome::Close,
                };
                hub.resolve(reply.request_id, outcome);
            }
        });
        Ok(Response::new(Box::pin(ReceiverStream::new(receiver))))
    }

    async fn add_file(
        &self,
        request: Request<v1::AddFileRequest>,
    ) -> Result<Response<v1::AddedBlob>, Status> {
        let r = request.get_ref();
        Ok(Response::new(
            self.node().await?.add_file(&r.path, &r.feed_id).await?,
        ))
    }

    async fn add_chunked(
        &self,
        request: Request<v1::AddChunkedRequest>,
    ) -> Result<Response<v1::AddedBlob>, Status> {
        let r = request.get_ref();
        Ok(Response::new(
            self.node()
                .await?
                .add_chunked(&r.path, &r.feed_id, r.part_size)
                .await?,
        ))
    }

    async fn fetch(&self, request: Request<v1::FetchRequest>) -> Result<Response<Self::FetchStream>, Status> {
        let node = self.node().await?;
        let (sender, receiver) = mpsc::channel(32);
        let request = request.into_inner();
        tokio::spawn(async move {
            let result = node.fetch(request, &sender).await;
            let last = result.map(|done| v1::FetchProgress {
                kind: Some(v1::fetch_progress::Kind::Done(done)),
            });
            let _ = sender.send(last).await;
        });
        Ok(Response::new(Box::pin(ReceiverStream::new(receiver))))
    }

    async fn fetch_bytes(
        &self,
        request: Request<v1::FetchBytesRequest>,
    ) -> Result<Response<v1::FetchBytesResponse>, Status> {
        let data = self.node().await?.fetch_bytes(request.get_ref()).await?;
        Ok(Response::new(v1::FetchBytesResponse { data }))
    }

    async fn drop(&self, request: Request<v1::DropRequest>) -> Result<Response<v1::DropResponse>, Status> {
        self.node().await?.drop_blobs(&request.get_ref().hashes).await?;
        Ok(Response::new(v1::DropResponse {}))
    }

    async fn list_blobs(
        &self,
        _request: Request<v1::ListBlobsRequest>,
    ) -> Result<Response<Self::ListBlobsStream>, Status> {
        let kept = self.node().await?.list_blobs().await?;
        let messages: Vec<Result<v1::KeptBlobs, Status>> = kept
            .chunks(BLOBS_PER_MESSAGE)
            .map(|some| {
                Ok(v1::KeptBlobs {
                    hashes: some.iter().map(|hash| hash.as_bytes().to_vec()).collect(),
                })
            })
            .collect();
        Ok(Response::new(Box::pin(tokio_stream::iter(messages))))
    }

    async fn join_topic(
        &self,
        request: Request<v1::JoinTopicRequest>,
    ) -> Result<Response<v1::JoinTopicResponse>, Status> {
        let r = request.get_ref();
        self.node().await?.join_topic(&r.topic_id, &r.bootstrap).await?;
        Ok(Response::new(v1::JoinTopicResponse {}))
    }

    async fn leave_topic(
        &self,
        request: Request<v1::LeaveTopicRequest>,
    ) -> Result<Response<v1::LeaveTopicResponse>, Status> {
        self.node().await?.leave_topic(&request.get_ref().topic_id)?;
        Ok(Response::new(v1::LeaveTopicResponse {}))
    }

    async fn broadcast(
        &self,
        request: Request<v1::BroadcastRequest>,
    ) -> Result<Response<v1::BroadcastResponse>, Status> {
        let r = request.get_ref();
        self.node().await?.broadcast(&r.topic_id, &r.message).await?;
        Ok(Response::new(v1::BroadcastResponse {}))
    }

    async fn events(&self, _: Request<v1::EventsRequest>) -> Result<Response<Self::EventsStream>, Status> {
        // A subscriber that falls behind skips the missed events rather than ending the stream.
        let stream = BroadcastStream::new(self.events.subscribe())
            .filter_map(Result::ok)
            .map(Ok);
        Ok(Response::new(Box::pin(stream)))
    }
}

#[cfg(test)]
mod tests {
    use tonic::metadata::MetadataMap;

    use super::{IROH_VERSION, TOKEN_METADATA, check_token, encode_hex};

    #[test]
    fn only_the_exact_token_is_accepted() {
        let token = [7u8; 32];
        let mut metadata = MetadataMap::new();
        assert!(check_token(&token, &metadata).is_err(), "missing");
        metadata.insert(TOKEN_METADATA, encode_hex(&token).parse().expect("ascii"));
        assert!(check_token(&token, &metadata).is_ok());
        let mut wrong = token;
        wrong[31] ^= 1;
        metadata.insert(TOKEN_METADATA, encode_hex(&wrong).parse().expect("ascii"));
        assert!(check_token(&token, &metadata).is_err(), "one bit off");
        metadata.insert(TOKEN_METADATA, encode_hex(&token[..31]).parse().expect("ascii"));
        assert!(check_token(&token, &metadata).is_err(), "too short");
        metadata.insert(TOKEN_METADATA, "zz".repeat(32).parse().expect("ascii"));
        assert!(check_token(&token, &metadata).is_err(), "not hex");
    }

    #[test]
    fn the_reported_iroh_version_is_the_pinned_one() {
        assert!(include_str!("../Cargo.toml").contains(&format!("iroh = \"={IROH_VERSION}\"")));
    }
}
