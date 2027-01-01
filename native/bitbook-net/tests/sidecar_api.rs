// SPDX-License-Identifier: GPL-3.0-or-later
//! The sidecar API end to end (TODO 2.2): real sidecars on Unix sockets, driven through the generated
//! client exactly as the daemon will drive them.
#![cfg(unix)]

mod common;
use common::Scratch;
use std::os::unix::fs::PermissionsExt;
use std::path::{Path, PathBuf};
use std::time::Duration;

use bitbook_net::api::v1::sidecar_client::SidecarClient;
use bitbook_net::api::v1::{self, event::Kind};
use bitbook_net::bootstrap::Launch;
use bitbook_net::service::{TOKEN_METADATA, encode_hex};
use iroh::SecretKey;
use tokio::sync::oneshot;
use tokio_stream::StreamExt;
use tonic::service::Interceptor;
use tonic::service::interceptor::InterceptedService;
use tonic::transport::Channel;
use tonic::{Code, Request, Status};

type TestResult = Result<(), Box<dyn std::error::Error>>;
type Client = SidecarClient<InterceptedService<Channel, Token>>;

/// Adds the session token to every call.
#[derive(Clone)]
struct Token(String);

impl Interceptor for Token {
    fn call(&mut self, mut request: Request<()>) -> Result<Request<()>, Status> {
        request.metadata_mut().insert(
            TOKEN_METADATA,
            self.0.parse().map_err(|_| Status::internal("token"))?,
        );
        Ok(request)
    }
}

/// One sidecar with its own folder, store and socket.
struct Sidecar {
    client: Client,
    id: Vec<u8>,
    folder: PathBuf,
    socket: PathBuf,
    token: [u8; 32],
    _stop: oneshot::Sender<()>,
}

fn scratch(name: &str) -> Scratch {
    Scratch::new(&format!("api-{name}"))
}

async fn connect(socket: PathBuf, token: &[u8; 32]) -> Result<Client, Box<dyn std::error::Error>> {
    for _ in 0..100 {
        if socket.exists() {
            break;
        }
        tokio::time::sleep(Duration::from_millis(20)).await;
    }
    let channel = tonic::transport::Endpoint::try_from("http://[::]:50051")?
        .connect_with_connector(tower::service_fn(move |_: tonic::transport::Uri| {
            let socket = socket.clone();
            async move {
                Ok::<_, std::io::Error>(hyper_util::rt::TokioIo::new(
                    tokio::net::UnixStream::connect(socket).await?,
                ))
            }
        }))
        .await?;
    Ok(SidecarClient::with_interceptor(channel, Token(encode_hex(token))))
}

impl Sidecar {
    async fn spawn(dir: &Path, name: &str) -> Result<Self, Box<dyn std::error::Error>> {
        Self::spawn_with(
            dir,
            name,
            v1::StartRequest {
                bind_addrs: vec!["127.0.0.1:0".into()],
                mdns: v1::MdnsMode::Off.into(),
                ..Default::default()
            },
        )
        .await
    }

    async fn spawn_with(
        dir: &Path,
        name: &str,
        start: v1::StartRequest,
    ) -> Result<Self, Box<dyn std::error::Error>> {
        let root = dir.join(name);
        let run = root.join("run");
        std::fs::create_dir_all(&run)?;
        std::fs::set_permissions(&run, std::fs::Permissions::from_mode(0o700))?;
        let folder = root.join("BitBook");
        std::fs::create_dir_all(folder.join("feeds/main/media"))?;
        let token: [u8; 32] = std::array::from_fn(|i| u8::try_from(i).unwrap_or(0) ^ name.as_bytes()[0]);
        let launch = Launch {
            token,
            secret_key: SecretKey::generate(),
            store_dir: root.join("blobs"),
            staging_dir: root.join("staging"),
            folder_root: folder.clone(),
        };
        let socket = run.join("net.sock");
        let (stop, stopped) = oneshot::channel::<()>();
        let path = socket.clone();
        tokio::spawn(async move {
            let _ = bitbook_net::server::serve_unix(&path, launch, async {
                let _ = stopped.await;
            })
            .await;
        });
        let mut client = connect(socket.clone(), &token).await?;
        let started = client.start(start).await?.into_inner();
        Ok(Self {
            client,
            id: started.endpoint_id,
            folder,
            socket,
            token,
            _stop: stop,
        })
    }

    async fn hints(&mut self) -> Result<v1::AddAddressHintsRequest, Status> {
        let addresses = self
            .client
            .get_addresses(v1::GetAddressesRequest {})
            .await?
            .into_inner();
        Ok(v1::AddAddressHintsRequest {
            endpoint_id: self.id.clone(),
            direct: addresses.direct,
            relay: addresses.relay,
        })
    }

    async fn befriend(&mut self, other: &mut Sidecar) -> TestResult {
        let hints = other.hints().await?;
        self.client.add_address_hints(hints).await?;
        let peers = vec![v1::Peer {
            endpoint_id: other.id.clone(),
            kind: v1::PeerKind::Peer.into(),
        }];
        self.client.set_peers(v1::SetPeersRequest { peers }).await?;
        Ok(())
    }

    /// Answers every incoming bitbook/1 message with `reply`, reporting each request on the channel.
    async fn serve(
        &mut self,
        reply: &'static [u8],
    ) -> Result<tokio::sync::mpsc::Receiver<v1::IncomingRequest>, Status> {
        let (replies, outbound) = tokio::sync::mpsc::channel::<v1::ServeReply>(16);
        let mut incoming = self
            .client
            .serve(tokio_stream::wrappers::ReceiverStream::new(outbound))
            .await?
            .into_inner();
        let (seen, observed) = tokio::sync::mpsc::channel(16);
        tokio::spawn(async move {
            while let Some(Ok(request)) = incoming.next().await {
                let answer = v1::ServeReply {
                    request_id: request.request_id,
                    outcome: Some(v1::serve_reply::Outcome::Reply(reply.to_vec())),
                };
                let _ = seen.send(request).await;
                if replies.send(answer).await.is_err() {
                    break;
                }
            }
        });
        Ok(observed)
    }
}

#[tokio::test]
async fn the_dht_nodes_port_is_reported_for_friends_only_when_it_runs() -> TestResult {
    // SPEC §10.3 `dht` (E10): friends bootstrap the DHT from it. No public bootstrap and no friends: nothing leaves.
    let dir = scratch("dht-port");
    let mut with = Sidecar::spawn_with(
        &dir,
        "with",
        v1::StartRequest {
            bind_addrs: vec!["127.0.0.1:0".into()],
            mdns: v1::MdnsMode::Off.into(),
            dht: true,
            dht_publish: false,
            dht_public_bootstrap: false,
            ..Default::default()
        },
    )
    .await?;
    let port = with
        .client
        .get_addresses(v1::GetAddressesRequest {})
        .await?
        .into_inner()
        .dht_port;
    assert_ne!(port, 0, "a running DHT reports its port");
    assert!(
        std::net::UdpSocket::bind(("0.0.0.0", u16::try_from(port)?)).is_err(),
        "the DHT node holds that port"
    );

    let mut without = Sidecar::spawn(&dir, "without").await?;
    let addresses = without
        .client
        .get_addresses(v1::GetAddressesRequest {})
        .await?
        .into_inner();
    assert_eq!(addresses.dht_port, 0, "no DHT, no port");
    Ok(())
}

#[tokio::test]
async fn a_restarted_node_listens_where_it_did_unless_someone_else_does() -> TestResult {
    // TODO 5.34: friends know this device by its address, so it keeps its port while it can.
    let dir = scratch("kept-port");
    let at = |port: u32| v1::StartRequest {
        bind_addrs: vec!["127.0.0.1:0".into()],
        mdns: v1::MdnsMode::Off.into(),
        preferred_port: port,
        ..Default::default()
    };
    let taken = std::net::UdpSocket::bind("127.0.0.1:0")?;
    let port = u32::from(taken.local_addr()?.port());

    // Someone else has the port: a free one instead of an error.
    let mut elsewhere = Sidecar::spawn_with(&dir, "elsewhere", at(port)).await?;
    let addresses = elsewhere
        .client
        .get_addresses(v1::GetAddressesRequest {})
        .await?
        .into_inner();
    assert_ne!(addresses.port, 0);
    assert_ne!(addresses.port, port);
    assert_eq!(addresses.direct, vec![format!("127.0.0.1:{}", addresses.port)]);

    // It's free again only a moment after the node starts: worth another try.
    let release = tokio::spawn(async move {
        tokio::time::sleep(Duration::from_millis(400)).await;
        drop(taken);
    });
    let mut back = Sidecar::spawn_with(&dir, "back", at(port)).await?;
    release.await?;
    let addresses = back
        .client
        .get_addresses(v1::GetAddressesRequest {})
        .await?
        .into_inner();
    assert_eq!(addresses.port, port, "the same port once it's free");
    assert_eq!(addresses.direct, vec![format!("127.0.0.1:{port}")]);
    Ok(())
}

#[tokio::test]
async fn calls_without_the_session_token_are_refused() -> TestResult {
    let dir = scratch("token");
    let node = Sidecar::spawn(&dir, "a").await?;
    let mut wrong = node.token;
    wrong[0] ^= 1;
    let mut intruder = connect(node.socket.clone(), &wrong).await?;
    let error = intruder
        .get_version(v1::GetVersionRequest {})
        .await
        .expect_err("wrong token");
    assert_eq!(error.code(), Code::Unauthenticated);

    // Control: the right token works.
    let mut client = node.client.clone();
    let version = client.get_version(v1::GetVersionRequest {}).await?.into_inner();
    assert_eq!(
        (version.api_version, version.alpn.as_str(), version.format_version),
        (bitbook_net::api::API_VERSION, "bitbook/1", 1)
    );
    let again = client
        .start(v1::StartRequest::default())
        .await
        .expect_err("Start twice");
    assert_eq!(again.code(), Code::FailedPrecondition);
    let mode = std::fs::metadata(&node.socket)?.permissions().mode() & 0o777;
    assert_eq!(mode, 0o600, "the socket is private to the user");
    Ok(())
}

#[tokio::test]
async fn friends_exchange_bitbook_messages_and_strangers_are_marked_and_limited() -> TestResult {
    let dir = scratch("requests");
    let mut alice = Sidecar::spawn(&dir, "a").await?;
    let mut bob = Sidecar::spawn(&dir, "b").await?;
    let mut carol = Sidecar::spawn(&dir, "c").await?;
    alice.befriend(&mut bob).await?;
    bob.befriend(&mut alice).await?;
    let mut seen = bob.serve(br#"{"type":"HEADS","feeds":[]}"#).await?;

    let hints = bob.hints().await?;
    let reply = alice
        .client
        .request(v1::OutgoingRequest {
            endpoint_id: bob.id.clone(),
            message: br#"{"type":"HEADS_QUERY","owner":"bb1x","feeds":null}"#.to_vec(),
            ..Default::default()
        })
        .await?
        .into_inner();
    assert_eq!(reply.message, br#"{"type":"HEADS","feeds":[]}"#);
    let request = seen.recv().await.ok_or("bob saw the request")?;
    assert_eq!(
        (request.endpoint_id.as_slice(), request.from_stranger),
        (alice.id.as_slice(), false)
    );

    // Carol isn't Bob's friend: her message reaches Bob's daemon marked as a stranger's, with the hints she
    // got from an invite (SPEC §9.2).
    let stranger = v1::OutgoingRequest {
        endpoint_id: bob.id.clone(),
        message: br#"{"type":"FRIEND_REQUEST"}"#.to_vec(),
        direct: hints.direct.clone(),
        ..Default::default()
    };
    carol.client.request(stranger.clone()).await?;
    assert!(seen.recv().await.ok_or("bob saw carol")?.from_stranger);

    // Strangers are rate-limited: 5 connections per minute each.
    let mut refused = 0;
    for _ in 0..6 {
        if carol.client.request(stranger.clone()).await.is_err() {
            refused += 1;
        }
    }
    assert!(
        refused >= 2,
        "the 6th and later stranger connections within a minute are refused"
    );
    Ok(())
}

#[tokio::test]
async fn each_side_learns_where_the_other_is_seen_and_external_addresses_are_advertised() -> TestResult {
    let dir = scratch("seen");
    let mut alice = Sidecar::spawn(&dir, "a").await?;
    let mut bob = Sidecar::spawn(&dir, "b").await?;
    alice.befriend(&mut bob).await?;
    bob.befriend(&mut alice).await?;
    let mut seen = bob.serve(br#"{"type":"HEADS","feeds":[]}"#).await?;

    // Over a direct path (loopback here), Bob's daemon is told where Alice's query came from, and Alice's where
    // Bob answered from (SPEC 1.3 §9.5): each is one of the other's own addresses.
    let reply = alice
        .client
        .request(v1::OutgoingRequest {
            endpoint_id: bob.id.clone(),
            message: br#"{"type":"HEADS_QUERY","owner":"bb1x","feeds":null}"#.to_vec(),
            ..Default::default()
        })
        .await?
        .into_inner();
    let alice_addresses = alice.hints().await?.direct;
    let bob_addresses = bob.hints().await?.direct;
    let request = seen.recv().await.ok_or("bob saw the request")?;
    assert!(
        alice_addresses.contains(&request.seen_at),
        "bob sees alice at {} (her addresses: {alice_addresses:?})",
        request.seen_at
    );
    assert!(
        bob_addresses.contains(&reply.seen_at),
        "alice sees bob at {} (his addresses: {bob_addresses:?})",
        reply.seen_at
    );

    // An external address joins the advertised ones, and leaves again when the list no longer names it.
    let external = "203.0.113.7:41641".to_owned();
    alice
        .client
        .set_external_addresses(v1::SetExternalAddressesRequest {
            addresses: vec![external.clone()],
        })
        .await?;
    assert!(alice.hints().await?.direct.contains(&external));
    alice
        .client
        .set_external_addresses(v1::SetExternalAddressesRequest { addresses: vec![] })
        .await?;
    assert!(!alice.hints().await?.direct.contains(&external));

    // Anything but ip:port is refused.
    let bad = alice
        .client
        .set_external_addresses(v1::SetExternalAddressesRequest {
            addresses: vec!["example.org:80".to_owned()],
        })
        .await;
    assert_eq!(
        bad.map(|_| ()).map_err(|s| s.code()),
        Err(tonic::Code::InvalidArgument)
    );
    Ok(())
}

#[tokio::test]
async fn blobs_flow_only_through_feed_grants_and_are_placed_safely() -> TestResult {
    let dir = scratch("blobs");
    let mut alice = Sidecar::spawn(&dir, "a").await?;
    let mut bob = Sidecar::spawn(&dir, "b").await?;
    alice.befriend(&mut bob).await?;
    bob.befriend(&mut alice).await?;

    let content = b"a photo from the trip".repeat(2000);
    let original = alice.folder.join("feeds/main/media/photo.jpg");
    std::fs::write(&original, &content)?;
    let feed = vec![42u8; 32];
    let added = alice
        .client
        .add_file(v1::AddFileRequest {
            path: original.to_string_lossy().into_owned(),
            feed_id: feed.clone(),
        })
        .await?
        .into_inner();
    assert_eq!(added.size, content.len() as u64);
    assert_eq!(added.file_hash, blake3::hash(&content).as_bytes().to_vec());

    let target = bob.folder.join("feeds/main/media/photo.jpg");
    let fetch = |path: &Path| v1::FetchRequest {
        hash: added.hash.clone(),
        format: v1::BlobFormat::Raw.into(),
        providers: vec![alice.id.clone()],
        destination: Some(v1::fetch_request::Destination::FolderPath(
            path.to_string_lossy().into_owned(),
        )),
        expected_size: content.len() as u64,
        ..Default::default()
    };
    // No grant yet: the feed's blobs are closed to Bob.
    assert!(run_fetch(&mut bob.client, fetch(&target)).await.is_err());
    assert!(!target.exists(), "nothing is placed when the fetch fails");

    // Control: once Alice grants the feed to Bob, the same fetch succeeds.
    alice
        .client
        .set_feed_access(v1::SetFeedAccessRequest {
            feed_id: feed.clone(),
            endpoint_ids: vec![bob.id.clone()],
        })
        .await?;
    let done = run_fetch(&mut bob.client, fetch(&target)).await?;
    assert_eq!(std::fs::read(&target)?, content);
    assert_eq!(done.size, content.len() as u64);

    // Never overwrite, never leave the folder.
    let again = run_fetch(&mut bob.client, fetch(&target))
        .await
        .expect_err("exists");
    assert_eq!(again.code(), Code::AlreadyExists);
    let outside = dir.join("outside.jpg");
    assert_eq!(
        run_fetch(&mut bob.client, fetch(&outside))
            .await
            .expect_err("outside")
            .code(),
        Code::InvalidArgument
    );
    let sneaky = bob.folder.join("feeds/../../outside.jpg");
    assert_eq!(
        run_fetch(&mut bob.client, fetch(&sneaky))
            .await
            .expect_err("dot-dot")
            .code(),
        Code::InvalidArgument
    );
    assert!(!outside.exists());

    // A file outside the folder can't be imported, and a symbolic link isn't followed.
    // A link to a real file inside the folder: only the no-follow rule refuses it.
    let link = alice.folder.join("feeds/main/media/link.jpg");
    std::os::unix::fs::symlink(&original, &link)?;
    for path in [dir.join("x.jpg"), link] {
        let error = alice
            .client
            .add_file(v1::AddFileRequest {
                path: path.to_string_lossy().into_owned(),
                feed_id: vec![],
            })
            .await
            .expect_err("refused");
        assert_eq!(error.code(), Code::InvalidArgument);
    }

    // FetchBytes stops at its limit.
    let small = v1::FetchBytesRequest {
        hash: added.hash.clone(),
        providers: vec![alice.id.clone()],
        limit: 100,
    };
    assert_eq!(
        bob.client.fetch_bytes(small).await.expect_err("too big").code(),
        Code::ResourceExhausted
    );

    // Dropping the blob keeps Alice's own file (it was only referenced); until then, it's listed.
    assert_eq!(kept(&mut alice.client).await?, vec![added.hash.clone()]);
    assert!(kept(&mut bob.client).await?.contains(&added.hash));
    alice
        .client
        .drop(v1::DropRequest {
            hashes: vec![added.hash.clone()],
        })
        .await?;
    assert!(kept(&mut alice.client).await?.is_empty());
    assert_eq!(std::fs::read(&original)?, content);
    Ok(())
}

/// Everything the store keeps.
async fn kept(client: &mut Client) -> Result<Vec<Vec<u8>>, Status> {
    let mut messages = client.list_blobs(v1::ListBlobsRequest {}).await?.into_inner();
    let mut hashes = Vec::new();
    while let Some(some) = messages.message().await? {
        hashes.extend(some.hashes);
    }
    Ok(hashes)
}

#[tokio::test]
async fn large_files_travel_as_hash_sequences_into_staging() -> TestResult {
    let dir = scratch("chunked");
    let mut alice = Sidecar::spawn(&dir, "a").await?;
    let mut bob = Sidecar::spawn(&dir, "b").await?;
    alice.befriend(&mut bob).await?;
    bob.befriend(&mut alice).await?;

    // Two parts: 32 MiB and 8 MiB.
    let content: Vec<u8> = (0..40u32 * 1024 * 1024)
        .map(|i| u8::try_from(i % 251).unwrap_or(0))
        .collect();
    let original = alice.folder.join("feeds/main/media/video.mp4");
    std::fs::write(&original, &content)?;
    let feed = vec![7u8; 32];
    let added = alice
        .client
        .add_chunked(v1::AddChunkedRequest {
            path: original.to_string_lossy().into_owned(),
            feed_id: feed.clone(),
            part_size: 32 * 1024 * 1024,
        })
        .await?
        .into_inner();
    assert_eq!(added.format, i32::from(v1::BlobFormat::HashSeq));
    assert_eq!(
        added.file_hash,
        blake3::hash(&content).as_bytes().to_vec(),
        "file_hash is the whole file's"
    );
    alice
        .client
        .set_feed_access(v1::SetFeedAccessRequest {
            feed_id: feed,
            endpoint_ids: vec![bob.id.clone()],
        })
        .await?;
    let done = run_fetch(
        &mut bob.client,
        v1::FetchRequest {
            hash: added.hash,
            format: v1::BlobFormat::HashSeq.into(),
            providers: vec![alice.id.clone()],
            split: true,
            destination: Some(v1::fetch_request::Destination::StagingName("video.part".into())),
            expected_size: content.len() as u64,
        },
    )
    .await?;
    assert!(done.path.ends_with("staging/video.part"));
    assert_eq!(
        blake3::hash(&std::fs::read(&done.path)?).as_bytes().to_vec(),
        added.file_hash
    );
    Ok(())
}

/// Nobody having a large file is the daemon's cue to ask elsewhere: it must read as that, not as an internal error, and
/// leave nothing in staging (TODO 5.32).
#[tokio::test]
async fn a_large_file_nobody_has_is_not_found() -> TestResult {
    let dir = scratch("chunked-none");
    let mut alice = Sidecar::spawn(&dir, "a").await?;
    let mut bob = Sidecar::spawn(&dir, "b").await?;
    alice.befriend(&mut bob).await?;
    bob.befriend(&mut alice).await?;
    let refused = run_fetch(
        &mut bob.client,
        v1::FetchRequest {
            hash: vec![5u8; 32],
            format: v1::BlobFormat::HashSeq.into(),
            providers: vec![alice.id.clone()],
            split: true,
            destination: Some(v1::fetch_request::Destination::StagingName("none.part".into())),
            expected_size: 40 * 1024 * 1024,
        },
    )
    .await
    .expect_err("nobody has it");
    assert_eq!(refused.code(), Code::NotFound, "{refused}");
    Ok(())
}

#[tokio::test]
async fn gossip_events_and_unfriending() -> TestResult {
    let dir = scratch("gossip");
    let mut alice = Sidecar::spawn(&dir, "a").await?;
    let mut bob = Sidecar::spawn(&dir, "b").await?;
    alice.befriend(&mut bob).await?;
    bob.befriend(&mut alice).await?;
    let mut events = bob.client.events(v1::EventsRequest {}).await?.into_inner();

    let topic = vec![9u8; 32];
    bob.client
        .join_topic(v1::JoinTopicRequest {
            topic_id: topic.clone(),
            bootstrap: vec![alice.id.clone()],
        })
        .await?;
    alice
        .client
        .join_topic(v1::JoinTopicRequest {
            topic_id: topic.clone(),
            bootstrap: vec![bob.id.clone()],
        })
        .await?;
    let announce = br#"{"type":"HEAD_ANNOUNCE"}"#.to_vec();
    let too_big = alice
        .client
        .broadcast(v1::BroadcastRequest {
            topic_id: topic.clone(),
            message: vec![b' '; 4097],
        })
        .await
        .expect_err("over 4 KiB");
    assert_eq!(too_big.code(), Code::InvalidArgument);

    let mut connected = false;
    let mut received = false;
    let deadline = tokio::time::Instant::now() + Duration::from_secs(20);
    while !(connected && received) && tokio::time::Instant::now() < deadline {
        // Gossip is best effort: rebroadcast until it arrives (anti-entropy covers real losses, SPEC §9.4).
        alice
            .client
            .broadcast(v1::BroadcastRequest {
                topic_id: topic.clone(),
                message: announce.clone(),
            })
            .await?;
        if let Ok(Some(Ok(event))) = tokio::time::timeout(Duration::from_millis(500), events.next()).await {
            match event.kind {
                Some(Kind::PeerConnected(p)) if p.endpoint_id == alice.id => connected = true,
                Some(Kind::GossipReceived(g)) if g.topic_id == topic && g.message == announce => {
                    received = true;
                }
                _ => {}
            }
        }
    }
    assert!(connected, "bob saw alice connect");
    assert!(received, "bob received alice's announcement");
    let connections = bob
        .client
        .get_connections(v1::GetConnectionsRequest {})
        .await?
        .into_inner()
        .connections;
    assert!(connections.iter().any(|c| c.endpoint_id == alice.id));

    // Unfriending closes the open connections at once, not just new ones.
    bob.client
        .set_peers(v1::SetPeersRequest { peers: vec![] })
        .await?;
    let mut disconnected = false;
    let deadline = tokio::time::Instant::now() + Duration::from_secs(10);
    while !disconnected && tokio::time::Instant::now() < deadline {
        if let Ok(Some(Ok(event))) = tokio::time::timeout(Duration::from_millis(500), events.next()).await {
            disconnected = matches!(event.kind, Some(Kind::PeerDisconnected(p)) if p.endpoint_id == alice.id);
        }
    }
    assert!(disconnected, "bob's connections to alice were closed");

    bob.client.shutdown(v1::ShutdownRequest {}).await?;
    let deadline = tokio::time::Instant::now() + Duration::from_secs(5);
    while bob.socket.exists() && tokio::time::Instant::now() < deadline {
        tokio::time::sleep(Duration::from_millis(100)).await;
    }
    assert!(
        !bob.socket.exists(),
        "the server stops and removes its socket, despite the open event stream"
    );
    Ok(())
}

async fn run_fetch(client: &mut Client, request: v1::FetchRequest) -> Result<v1::FetchDone, Status> {
    let mut progress = client.fetch(request).await?.into_inner();
    while let Some(item) = progress.next().await {
        if let Some(v1::fetch_progress::Kind::Done(done)) = item?.kind {
            return Ok(done);
        }
    }
    Err(Status::internal("the fetch ended without a result"))
}
