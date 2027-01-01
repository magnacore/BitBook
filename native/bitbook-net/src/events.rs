// SPDX-License-Identifier: GPL-3.0-or-later
//! The sidecar's event stream (`Sidecar.Events`) and connection tracking.
//!
//! A peer usually has several connections at once (`bitbook/1`, blobs and gossip each use their own), so the
//! tracker counts them: `PeerConnected` when the first opens, `PeerDisconnected` when the last closes, and
//! `ConnectionTypeChanged` when the selected path moves between relay and direct.

use std::collections::HashMap;
use std::sync::{Arc, Mutex, PoisonError};

use iroh::EndpointId;
use iroh::endpoint::{Connection, VarInt, WeakConnectionHandle};
use tokio::sync::broadcast;
use tokio_stream::StreamExt;

use crate::api::v1::{self, event::Kind};

/// How many events a slow subscriber may fall behind before it misses some.
pub const EVENT_BUFFER: usize = 1024;

/// Publishes events to every `Events` subscriber. Cloning shares the channel.
#[derive(Debug, Clone)]
pub struct EventBus {
    sender: broadcast::Sender<v1::Event>,
}

impl Default for EventBus {
    fn default() -> Self {
        Self {
            sender: broadcast::channel(EVENT_BUFFER).0,
        }
    }
}

impl EventBus {
    /// Publishes one event. With no subscriber it's dropped (events are never replayed).
    pub fn publish(&self, kind: Kind) {
        let _ = self.sender.send(v1::Event { kind: Some(kind) });
    }

    /// Subscribes from now on.
    #[must_use]
    pub fn subscribe(&self) -> broadcast::Receiver<v1::Event> {
        self.sender.subscribe()
    }
}

#[derive(Debug)]
struct PeerState {
    /// Only watched, never kept open: a connection its user gave up (a request that timed out) closes.
    connections: HashMap<usize, WeakConnectionHandle>,
    kind: v1::ConnectionType,
    rtt_ms: u32,
}

/// Counts connections per peer and reports changes on the [`EventBus`]. Cloning shares the state.
#[derive(Debug, Clone, Default)]
pub struct ConnectionTracker {
    peers: Arc<Mutex<HashMap<EndpointId, PeerState>>>,
    events: EventBus,
}

impl ConnectionTracker {
    /// Creates a tracker publishing on `events`.
    #[must_use]
    pub fn new(events: EventBus) -> Self {
        Self {
            peers: Arc::default(),
            events,
        }
    }

    /// Starts tracking an accepted connection until it closes. Must be called inside a Tokio runtime.
    pub fn track(&self, connection: &Connection) {
        let remote = connection.remote_id();
        let (kind, rtt_ms) = path_summary(connection);
        let id = connection.stable_id();
        let first = {
            let mut peers = self.peers.lock().unwrap_or_else(PoisonError::into_inner);
            let state = peers.entry(remote).or_insert_with(|| PeerState {
                connections: HashMap::new(),
                kind,
                rtt_ms,
            });
            state.connections.insert(id, connection.weak_handle());
            state.connections.len() == 1
        };
        if first {
            self.events.publish(Kind::PeerConnected(v1::PeerConnected {
                endpoint_id: remote.as_bytes().to_vec(),
                r#type: kind.into(),
            }));
        }
        let tracker = self.clone();
        let weak = connection.weak_handle();
        let closed = weak.closed();
        let mut paths = connection.path_events();
        tokio::spawn(async move {
            tokio::pin!(closed);
            loop {
                tokio::select! {
                    _ = &mut closed => break,
                    next = paths.next() => match (next, weak.upgrade()) {
                        (Some(_), Some(connection)) => tracker.update(remote, path_summary(&connection)),
                        _ => break,
                    },
                }
            }
            tracker.closed(remote, id);
        });
    }

    /// The peers with at least one open connection.
    #[must_use]
    pub fn connections(&self) -> Vec<v1::Connection> {
        let peers = self.peers.lock().unwrap_or_else(PoisonError::into_inner);
        let mut list: Vec<v1::Connection> = peers
            .iter()
            .map(|(id, state)| v1::Connection {
                endpoint_id: id.as_bytes().to_vec(),
                r#type: state.kind.into(),
                rtt_ms: state.rtt_ms,
            })
            .collect();
        list.sort_by(|a, b| a.endpoint_id.cmp(&b.endpoint_id));
        list
    }

    fn update(&self, remote: EndpointId, (kind, rtt_ms): (v1::ConnectionType, u32)) {
        let changed = {
            let mut peers = self.peers.lock().unwrap_or_else(PoisonError::into_inner);
            peers.get_mut(&remote).is_some_and(|state| {
                state.rtt_ms = rtt_ms;
                let changed = state.kind != kind;
                state.kind = kind;
                changed
            })
        };
        if changed {
            self.events
                .publish(Kind::ConnectionTypeChanged(v1::ConnectionTypeChanged {
                    endpoint_id: remote.as_bytes().to_vec(),
                    r#type: kind.into(),
                }));
        }
    }

    /// Closes every open connection of `remote`, for example when it's no longer a peer: the allowlist only
    /// gates new connections. Returns how many were closed.
    pub fn disconnect(&self, remote: &EndpointId, code: u32, reason: &[u8]) -> usize {
        let connections: Vec<Connection> = self
            .peers
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .get(remote)
            .map(|state| {
                state
                    .connections
                    .values()
                    .filter_map(WeakConnectionHandle::upgrade)
                    .collect()
            })
            .unwrap_or_default();
        for connection in &connections {
            connection.close(VarInt::from_u32(code), reason);
        }
        connections.len()
    }

    /// The endpoints with at least one open connection.
    #[must_use]
    pub fn connected(&self) -> Vec<EndpointId> {
        self.peers
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .keys()
            .copied()
            .collect()
    }

    fn closed(&self, remote: EndpointId, id: usize) {
        let last = {
            let mut peers = self.peers.lock().unwrap_or_else(PoisonError::into_inner);
            match peers.get_mut(&remote) {
                Some(state) => {
                    state.connections.remove(&id);
                    if state.connections.is_empty() {
                        peers.remove(&remote);
                        true
                    } else {
                        false
                    }
                }
                None => false,
            }
        };
        if last {
            self.events.publish(Kind::PeerDisconnected(v1::PeerDisconnected {
                endpoint_id: remote.as_bytes().to_vec(),
            }));
        }
    }
}

/// The selected path's type and round-trip time.
fn path_summary(connection: &Connection) -> (v1::ConnectionType, u32) {
    let paths = connection.paths();
    let mut kind = v1::ConnectionType::Unspecified;
    let mut rtt_ms = 0;
    for path in &paths {
        if path.is_selected() {
            kind = if path.is_relay() {
                v1::ConnectionType::Relay
            } else {
                v1::ConnectionType::Direct
            };
            rtt_ms = u32::try_from(path.rtt().as_millis()).unwrap_or(u32::MAX);
        }
    }
    (kind, rtt_ms)
}
