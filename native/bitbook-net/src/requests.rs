// SPDX-License-Identifier: GPL-3.0-or-later
//! `bitbook/1` request/response (SPEC §9.1, §9.3): one framed JSON message and one framed reply per
//! bidirectional stream. The sidecar frames, limits and enforces the stranger rules; the daemon decides what
//! every message means, through the `Serve` stream.
//!
//! - **Peers** (on the allowlist) may open any number of streams.
//! - **Strangers** may send one message per connection, which is then closed, and are rate-limited per
//!   endpoint and overall. Their messages are marked `from_stranger`, so the daemon applies the
//!   stranger-allowed list (`FRIEND_REQUEST`, `DEVICE_ANNOUNCE`, pairing, replies to a pending invite).

use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicU64, Ordering};
use std::sync::{Arc, Mutex, PoisonError};
use std::time::{Duration, Instant};

use iroh::endpoint::{Connection, RecvStream, SendStream, VarInt};
use iroh::protocol::{AcceptError, ProtocolHandler};
use iroh::{Endpoint, EndpointAddr, EndpointId, TransportAddr};
use tokio::sync::{mpsc, oneshot};
use tonic::Status;

use crate::BITBOOK_ALPN;
use crate::access::Allowlist;
use crate::api::v1;
use crate::framing::{read_frame, write_frame};

/// How long a peer has to send its message once a stream is open.
pub const READ_TIMEOUT: Duration = Duration::from_secs(30);

/// How long the daemon has to answer an incoming message.
pub const REPLY_TIMEOUT: Duration = Duration::from_mins(1);

/// How long a peer has to take the reply.
pub const WRITE_TIMEOUT: Duration = Duration::from_secs(30);

/// How long a stranger has to open its one stream.
pub const STRANGER_STREAM_TIMEOUT: Duration = Duration::from_secs(10);

/// QUIC error code when a stranger is rate-limited.
pub const RATE_LIMITED_CODE: u32 = 429;

/// QUIC error code when the daemon closes a stream without a reply.
pub const NO_REPLY_CODE: u32 = 1;

/// What the daemon answered.
#[derive(Debug)]
pub enum Outcome {
    /// Send this reply.
    Reply(Vec<u8>),
    /// Close the stream without a reply.
    Close,
}

/// Passes incoming messages to the daemon's `Serve` stream and routes its replies back by request ID.
#[derive(Debug, Default)]
pub struct RequestHub {
    next_id: AtomicU64,
    serve: Mutex<Option<mpsc::Sender<Result<v1::IncomingRequest, Status>>>>,
    pending: Mutex<HashMap<u64, oneshot::Sender<Outcome>>>,
}

impl RequestHub {
    /// Attaches the daemon's `Serve` stream, replacing any earlier one.
    pub fn attach(&self, serve: mpsc::Sender<Result<v1::IncomingRequest, Status>>) {
        *self.serve.lock().unwrap_or_else(PoisonError::into_inner) = Some(serve);
    }

    /// Routes a reply from the daemon. An unknown or late ID is ignored.
    pub fn resolve(&self, request_id: u64, outcome: Outcome) {
        let waiter = self
            .pending
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .remove(&request_id);
        if let Some(waiter) = waiter {
            let _ = waiter.send(outcome);
        }
    }

    /// Asks the daemon about one message. Without an attached `Serve` stream, or without an answer within
    /// [`REPLY_TIMEOUT`], the answer is [`Outcome::Close`].
    pub async fn dispatch(
        &self,
        endpoint: EndpointId,
        from_stranger: bool,
        seen_at: String,
        message: Vec<u8>,
    ) -> Outcome {
        let Some(serve) = self.serve.lock().unwrap_or_else(PoisonError::into_inner).clone() else {
            return Outcome::Close;
        };
        let request_id = self.next_id.fetch_add(1, Ordering::Relaxed);
        let (sender, receiver) = oneshot::channel();
        self.pending
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .insert(request_id, sender);
        let request = v1::IncomingRequest {
            request_id,
            endpoint_id: endpoint.as_bytes().to_vec(),
            from_stranger,
            message,
            seen_at,
        };
        let outcome = if serve.send(Ok(request)).await.is_ok() {
            tokio::time::timeout(REPLY_TIMEOUT, receiver)
                .await
                .ok()
                .and_then(Result::ok)
        } else {
            None
        };
        self.pending
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .remove(&request_id);
        outcome.unwrap_or(Outcome::Close)
    }
}

/// Rate limits for strangers (SPEC §9.3: "Nodes MUST rate-limit these attempts").
#[derive(Debug)]
pub struct StrangerLimiter {
    per_endpoint: usize,
    overall: usize,
    window: Duration,
    state: Mutex<LimiterState>,
}

#[derive(Debug, Default)]
struct LimiterState {
    by_endpoint: HashMap<EndpointId, VecDeque<Instant>>,
    all: VecDeque<Instant>,
}

impl Default for StrangerLimiter {
    /// 5 connections per stranger and 60 overall, per minute.
    fn default() -> Self {
        Self::new(5, 60, Duration::from_mins(1))
    }
}

impl StrangerLimiter {
    /// At most `per_endpoint` connections from one stranger and `overall` from all strangers per `window`.
    #[must_use]
    pub fn new(per_endpoint: usize, overall: usize, window: Duration) -> Self {
        Self {
            per_endpoint,
            overall,
            window,
            state: Mutex::default(),
        }
    }

    /// Records an attempt and returns whether it's within the limits.
    pub fn allow(&self, endpoint: EndpointId) -> bool {
        self.allow_at(endpoint, Instant::now())
    }

    fn allow_at(&self, endpoint: EndpointId, now: Instant) -> bool {
        let mut state = self.state.lock().unwrap_or_else(PoisonError::into_inner);
        let window = self.window;
        let fresh = |times: &mut VecDeque<Instant>| {
            while times.front().is_some_and(|t| now.duration_since(*t) >= window) {
                times.pop_front();
            }
        };
        fresh(&mut state.all);
        if state.by_endpoint.len() > 10_000 {
            // Many distinct strangers: forget the idle ones so the map stays bounded.
            state
                .by_endpoint
                .retain(|_, times| times.back().is_some_and(|t| now.duration_since(*t) < window));
        }
        let overall = self.overall;
        let per_endpoint = self.per_endpoint;
        let LimiterState { by_endpoint, all } = &mut *state;
        let times = by_endpoint.entry(endpoint).or_default();
        fresh(times);
        if all.len() >= overall || times.len() >= per_endpoint {
            return false;
        }
        times.push_back(now);
        all.push_back(now);
        true
    }
}

/// The `bitbook/1` protocol handler, mounted on the router.
#[derive(Debug, Clone)]
pub struct BitbookProtocol {
    hub: Arc<RequestHub>,
    peers: Allowlist,
    limiter: Arc<StrangerLimiter>,
}

impl BitbookProtocol {
    /// Creates the handler. `peers` is the connection allowlist: everyone else is a stranger.
    #[must_use]
    pub fn new(hub: Arc<RequestHub>, peers: Allowlist, limiter: Arc<StrangerLimiter>) -> Self {
        Self { hub, peers, limiter }
    }
}

impl ProtocolHandler for BitbookProtocol {
    async fn accept(&self, connection: Connection) -> Result<(), AcceptError> {
        let remote = connection.remote_id();
        if !self.peers.contains(&remote) {
            if !self.limiter.allow(remote) {
                connection.close(VarInt::from_u32(RATE_LIMITED_CODE), b"rate limited");
                return Ok(());
            }
            if let Ok(Ok((send, recv))) =
                tokio::time::timeout(STRANGER_STREAM_TIMEOUT, connection.accept_bi()).await
            {
                serve_stream(&self.hub, remote, true, seen_address(&connection), send, recv).await;
            }
            // One message per connection for strangers (SPEC §9.3).
            connection.close(VarInt::from_u32(0), b"done");
            connection.closed().await;
            return Ok(());
        }
        while let Ok((send, recv)) = connection.accept_bi().await {
            let hub = Arc::clone(&self.hub);
            let seen = seen_address(&connection);
            tokio::spawn(async move { serve_stream(&hub, remote, false, seen, send, recv).await });
        }
        Ok(())
    }
}

async fn serve_stream(
    hub: &RequestHub,
    remote: EndpointId,
    from_stranger: bool,
    seen_at: String,
    mut send: SendStream,
    mut recv: RecvStream,
) {
    let Ok(Ok(message)) = tokio::time::timeout(READ_TIMEOUT, read_frame(&mut recv)).await else {
        let _ = send.reset(VarInt::from_u32(NO_REPLY_CODE));
        return;
    };
    match hub.dispatch(remote, from_stranger, seen_at, message).await {
        Outcome::Reply(reply) => {
            let answer = async {
                if write_frame(&mut send, &reply).await.is_ok() {
                    let _ = send.finish();
                    // Let the reply reach the peer before the stream (or a stranger's connection) goes away.
                    let _ = send.stopped().await;
                }
            };
            if tokio::time::timeout(WRITE_TIMEOUT, answer).await.is_err() {
                let _ = send.reset(VarInt::from_u32(NO_REPLY_CODE));
            }
        }
        Outcome::Close => {
            let _ = send.reset(VarInt::from_u32(NO_REPLY_CODE));
        }
    }
}

/// Errors of an outgoing request.
#[derive(Debug)]
pub enum RequestError {
    /// No connection could be made.
    Connect(String),
    /// The stream failed, or the peer closed it without a reply.
    Stream(String),
    /// The whole exchange took too long.
    Timeout,
}

impl std::fmt::Display for RequestError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Connect(e) => write!(f, "connecting failed: {e}"),
            Self::Stream(e) => write!(f, "the exchange failed: {e}"),
            Self::Timeout => write!(f, "the exchange timed out"),
        }
    }
}

impl std::error::Error for RequestError {}

/// Sends one message on a new connection and stream, and returns the reply.
///
/// # Errors
///
/// A [`RequestError`] if connecting, sending or receiving fails, or `timeout` passes.
pub async fn request(
    endpoint: &Endpoint,
    addr: EndpointAddr,
    message: &[u8],
    timeout: Duration,
) -> Result<(Vec<u8>, String), RequestError> {
    tokio::time::timeout(timeout, async {
        let connection = endpoint
            .connect(addr, BITBOOK_ALPN)
            .await
            .map_err(|e| RequestError::Connect(e.to_string()))?;
        let result = exchange(&connection, message).await;
        let seen = seen_address(&connection);
        connection.close(VarInt::from_u32(0), b"done");
        result.map(|reply| (reply, seen))
    })
    .await
    .map_err(|_| RequestError::Timeout)?
}

/// Where the remote is seen (SPEC 1.3 §9.5): `ip:port` of the connection's selected path when it's direct, otherwise
/// empty (a relayed path, or none selected yet).
#[must_use]
pub fn seen_address(connection: &Connection) -> String {
    connection
        .paths()
        .iter()
        .find(iroh::endpoint::Path::is_selected)
        .and_then(|path| match path.remote_addr() {
            TransportAddr::Ip(addr) => Some(addr.to_string()),
            _ => None,
        })
        .unwrap_or_default()
}

async fn exchange(connection: &Connection, message: &[u8]) -> Result<Vec<u8>, RequestError> {
    let (mut send, mut recv) = connection
        .open_bi()
        .await
        .map_err(|e| RequestError::Stream(e.to_string()))?;
    write_frame(&mut send, message)
        .await
        .map_err(|e| RequestError::Stream(e.to_string()))?;
    send.finish().map_err(|e| RequestError::Stream(e.to_string()))?;
    read_frame(&mut recv)
        .await
        .map_err(|e| RequestError::Stream(e.to_string()))
}

#[cfg(test)]
mod tests {
    use std::time::{Duration, Instant};

    use iroh::SecretKey;

    use super::{Outcome, RequestHub, StrangerLimiter};

    #[test]
    fn strangers_are_limited_per_endpoint_and_overall() {
        let limiter = StrangerLimiter::new(2, 3, Duration::from_mins(1));
        let (a, b) = (SecretKey::generate().public(), SecretKey::generate().public());
        let now = Instant::now();
        assert!(limiter.allow_at(a, now));
        assert!(limiter.allow_at(a, now));
        assert!(!limiter.allow_at(a, now), "per-endpoint limit");
        assert!(limiter.allow_at(b, now));
        assert!(!limiter.allow_at(b, now), "overall limit");
        assert!(
            limiter.allow_at(a, now + Duration::from_secs(61)),
            "the window slides"
        );
    }

    #[tokio::test]
    async fn without_a_serve_stream_every_message_is_closed() {
        let hub = RequestHub::default();
        let outcome = hub
            .dispatch(
                SecretKey::generate().public(),
                false,
                String::new(),
                b"{}".to_vec(),
            )
            .await;
        assert!(matches!(outcome, Outcome::Close));
    }

    #[tokio::test]
    async fn replies_are_routed_by_request_id() {
        let hub = std::sync::Arc::new(RequestHub::default());
        let (sender, mut receiver) = tokio::sync::mpsc::channel(4);
        hub.attach(sender);
        let daemon = {
            let hub = std::sync::Arc::clone(&hub);
            tokio::spawn(async move {
                let request = receiver.recv().await.expect("a request").expect("ok");
                assert!(request.from_stranger);
                hub.resolve(request.request_id + 1000, Outcome::Reply(b"wrong".to_vec()));
                hub.resolve(request.request_id, Outcome::Reply(b"right".to_vec()));
            })
        };
        let outcome = hub
            .dispatch(
                SecretKey::generate().public(),
                true,
                String::new(),
                b"{}".to_vec(),
            )
            .await;
        daemon.await.expect("daemon task");
        assert!(matches!(outcome, Outcome::Reply(r) if r == b"right"));
    }
}
