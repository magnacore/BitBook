// SPDX-License-Identifier: GPL-3.0-or-later
//! Friends-only access at the blob-protocol level (SPEC §11.2, analysis §5.4 levels 2 and 3).
//!
//! - **Level 2, on connect:** a blob connection is accepted only from an allowlisted endpoint, and a
//!   missing endpoint ID fails closed.
//! - **Level 3, per request:** each `get` and `get_many` is checked against the per-hash access list.
//!   Own devices may fetch everything, and other endpoints only hashes explicitly granted to them.
//!   Push (writing into our store) is disabled.
//!
//! Requests carry only a `connection_id`, so this module keeps a `connection_id → endpoint` map
//! filled from `ClientConnected` and cleared on `ConnectionClosed`.

use std::collections::{HashMap, HashSet};
use std::sync::{Arc, PoisonError, RwLock};

use iroh::EndpointId;
use iroh_blobs::Hash;
use iroh_blobs::protocol::GetRequest;
use iroh_blobs::provider::events::{
    AbortReason, ConnectMode, EventMask, EventSender, ObserveMode, ProviderMessage, RequestMode,
};

use crate::access::Allowlist;

/// A feed ID (32 bytes, SPEC §5.1). Blob access is granted per feed.
pub type FeedId = [u8; 32];

/// Which endpoints may download which blobs, grouped by feed (SPEC §11.2, §11.3). The daemon sets who may
/// read each feed and which blobs belong to it; a blob is allowed if **any** feed it belongs to grants the
/// requester. Own `full` and `node` devices may fetch everything. It's in memory only, so after a restart
/// everything is denied until the daemon replays it (fail closed).
///
/// Cloning is cheap and all clones share the same state.
#[derive(Debug, Clone, Default)]
pub struct BlobAcl {
    state: Arc<RwLock<AclState>>,
    own_devices: Allowlist,
}

#[derive(Debug, Default)]
struct AclState {
    readers: HashMap<FeedId, HashSet<EndpointId>>,
    blob_feeds: HashMap<Hash, HashSet<FeedId>>,
    /// Large files imported in parts: the list of parts also opens the parts. Of any other blob only its own bytes are
    /// served, whatever it looks like: a file made up of other blobs' hashes would otherwise open those (TODO 5.43).
    sequences: HashSet<Hash>,
}

impl BlobAcl {
    /// Creates an ACL where `own_devices` may fetch every blob.
    #[must_use]
    pub fn new(own_devices: Allowlist) -> Self {
        Self {
            state: Arc::default(),
            own_devices,
        }
    }

    /// Replaces who may read `feed`'s blobs. An empty list removes the feed's grant.
    pub fn set_feed_access(&self, feed: FeedId, endpoints: impl IntoIterator<Item = EndpointId>) {
        let readers: HashSet<EndpointId> = endpoints.into_iter().collect();
        let mut state = self.state.write().unwrap_or_else(PoisonError::into_inner);
        if readers.is_empty() {
            state.readers.remove(&feed);
        } else {
            state.readers.insert(feed, readers);
        }
    }

    /// Records that `hashes` belong to `feed`.
    pub fn add_blobs(&self, feed: FeedId, hashes: impl IntoIterator<Item = Hash>) {
        let mut state = self.state.write().unwrap_or_else(PoisonError::into_inner);
        for hash in hashes {
            state.blob_feeds.entry(hash).or_default().insert(feed);
        }
    }

    /// Records that `root` is the list of parts of a large file imported here, so who may have it may have the parts.
    pub fn add_sequence(&self, root: Hash) {
        self.state
            .write()
            .unwrap_or_else(PoisonError::into_inner)
            .sequences
            .insert(root);
    }

    /// Records that `hashes` no longer belong to `feed`.
    pub fn remove_blobs(&self, feed: FeedId, hashes: impl IntoIterator<Item = Hash>) {
        let mut state = self.state.write().unwrap_or_else(PoisonError::into_inner);
        for hash in hashes {
            if let Some(feeds) = state.blob_feeds.get_mut(&hash) {
                feeds.remove(&feed);
                if feeds.is_empty() {
                    state.blob_feeds.remove(&hash);
                }
            }
        }
    }

    /// Forgets `hashes` in every feed, for example when they're dropped by retention.
    pub fn forget_blobs(&self, hashes: impl IntoIterator<Item = Hash>) {
        let mut state = self.state.write().unwrap_or_else(PoisonError::into_inner);
        for hash in hashes {
            state.blob_feeds.remove(&hash);
            state.sequences.remove(&hash);
        }
    }

    /// Returns whether `endpoint` may have this request answered: the blob itself and, if the request reaches into the
    /// blobs it lists, those.
    #[must_use]
    pub fn answers(&self, request: &GetRequest, endpoint: &EndpointId) -> bool {
        self.is_allowed(&request.hash, endpoint)
            && (request.ranges.is_blob()
                || self.own_devices.contains(endpoint)
                || self
                    .state
                    .read()
                    .unwrap_or_else(PoisonError::into_inner)
                    .sequences
                    .contains(&request.hash))
    }

    /// Returns whether `endpoint` may download `hash`.
    #[must_use]
    pub fn is_allowed(&self, hash: &Hash, endpoint: &EndpointId) -> bool {
        if self.own_devices.contains(endpoint) {
            return true;
        }
        let state = self.state.read().unwrap_or_else(PoisonError::into_inner);
        state.blob_feeds.get(hash).is_some_and(|feeds| {
            feeds.iter().any(|feed| {
                state
                    .readers
                    .get(feed)
                    .is_some_and(|readers| readers.contains(endpoint))
            })
        })
    }
}

/// The event mask BitBook uses for the blob provider: intercept connects, reads and observing, and disable push.
#[must_use]
pub fn event_mask() -> EventMask {
    EventMask {
        connected: ConnectMode::Intercept,
        get: RequestMode::Intercept,
        get_many: RequestMode::Intercept,
        observe: ObserveMode::Intercept,
        push: RequestMode::Disabled,
        ..EventMask::DEFAULT
    }
}

/// Starts the access-control task and returns the [`EventSender`] to pass to `BlobsProtocol::new`.
///
/// `connections` decides who may open a blob connection (level 2), and `acl` decides per hash (level 3).
/// It must be called inside a Tokio runtime. The task ends when the blob protocol is dropped.
#[must_use]
pub fn spawn_blob_access(connections: Allowlist, acl: BlobAcl) -> EventSender {
    let (sender, mut receiver) = EventSender::channel(64, event_mask());
    tokio::spawn(async move {
        let mut peers: HashMap<u64, EndpointId> = HashMap::new();
        while let Some(message) = receiver.recv().await {
            match message {
                ProviderMessage::ClientConnected(msg) => {
                    let result = match msg.inner.endpoint_id {
                        Some(endpoint) if connections.contains(&endpoint) => {
                            peers.insert(msg.inner.connection_id, endpoint);
                            Ok(())
                        }
                        // Unknown endpoints and a missing endpoint ID fail closed.
                        _ => Err(AbortReason::Permission),
                    };
                    msg.tx.send(result).await.ok();
                }
                ProviderMessage::ConnectionClosed(msg) => {
                    peers.remove(&msg.inner.connection_id);
                }
                ProviderMessage::GetRequestReceived(msg) => {
                    let allowed = peers
                        .get(&msg.inner.connection_id)
                        .is_some_and(|endpoint| acl.answers(&msg.inner.request, endpoint));
                    msg.tx.send(permission(allowed)).await.ok();
                }
                ProviderMessage::GetManyRequestReceived(msg) => {
                    let allowed = peers.get(&msg.inner.connection_id).is_some_and(|endpoint| {
                        msg.inner
                            .request
                            .hashes
                            .iter()
                            .all(|hash| acl.is_allowed(hash, endpoint))
                    });
                    msg.tx.send(permission(allowed)).await.ok();
                }
                ProviderMessage::ObserveRequestReceived(msg) => {
                    // Asking how much of a blob is here tells whether it's here at all.
                    let allowed = peers
                        .get(&msg.inner.connection_id)
                        .is_some_and(|endpoint| acl.is_allowed(&msg.inner.request.hash, endpoint));
                    msg.tx.send(permission(allowed)).await.ok();
                }
                // Other events aren't requested by the mask, and push is disabled.
                _ => {}
            }
        }
    });
    sender
}

fn permission(allowed: bool) -> Result<(), AbortReason> {
    if allowed {
        Ok(())
    } else {
        Err(AbortReason::Permission)
    }
}

#[cfg(test)]
mod tests {
    use iroh::SecretKey;
    use iroh_blobs::Hash;

    use super::BlobAcl;
    use crate::access::Allowlist;

    #[test]
    fn own_devices_may_fetch_everything() {
        let own = SecretKey::generate().public();
        let devices = Allowlist::new();
        devices.insert(own);
        let acl = BlobAcl::new(devices);
        assert!(acl.is_allowed(&Hash::new(b"any"), &own));
    }

    #[test]
    fn others_may_fetch_only_blobs_of_feeds_they_read() {
        let friend = SecretKey::generate().public();
        let stranger = SecretKey::generate().public();
        let acl = BlobAcl::new(Allowlist::new());
        let (main, close) = ([1; 32], [2; 32]);
        let (post, private, shared) = (Hash::new(b"post"), Hash::new(b"private"), Hash::new(b"shared"));
        acl.set_feed_access(main, [friend]);
        acl.add_blobs(main, [post, shared]);
        acl.add_blobs(close, [private, shared]);

        assert!(acl.is_allowed(&post, &friend));
        assert!(
            acl.is_allowed(&shared, &friend),
            "a blob in any readable feed is allowed"
        );
        assert!(
            !acl.is_allowed(&private, &friend),
            "a feed without a grant is closed"
        );
        assert!(!acl.is_allowed(&post, &stranger));

        // Control: granting the other feed opens its blob.
        acl.set_feed_access(close, [friend]);
        assert!(acl.is_allowed(&private, &friend));

        acl.remove_blobs(main, [post]);
        assert!(!acl.is_allowed(&post, &friend), "a removed blob is closed");
        acl.set_feed_access(close, []);
        assert!(
            !acl.is_allowed(&private, &friend),
            "an empty reader list removes the grant"
        );
        assert!(acl.is_allowed(&shared, &friend), "still readable through main");
        acl.forget_blobs([shared]);
        assert!(
            !acl.is_allowed(&shared, &friend),
            "a dropped blob is closed in every feed"
        );
    }
}
