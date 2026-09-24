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
use iroh_blobs::provider::events::{
    AbortReason, ConnectMode, EventMask, EventSender, ProviderMessage, RequestMode,
};

use crate::access::Allowlist;

/// Which endpoints may download which blobs. It's set by the daemon from the feeds' audiences.
///
/// Cloning is cheap and all clones share the same state.
#[derive(Debug, Clone, Default)]
pub struct BlobAcl {
    grants: Arc<RwLock<HashMap<Hash, HashSet<EndpointId>>>>,
    own_devices: Allowlist,
}

impl BlobAcl {
    /// Creates an ACL where `own_devices` may fetch every blob.
    #[must_use]
    pub fn new(own_devices: Allowlist) -> Self {
        Self {
            grants: Arc::default(),
            own_devices,
        }
    }

    /// Grants `endpoints` access to `hash`, replacing any earlier grant for that hash.
    pub fn grant(&self, hash: Hash, endpoints: impl IntoIterator<Item = EndpointId>) {
        self.grants
            .write()
            .unwrap_or_else(PoisonError::into_inner)
            .insert(hash, endpoints.into_iter().collect());
    }

    /// Removes every grant for `hash`, for example when the blob is dropped by retention.
    pub fn revoke(&self, hash: &Hash) {
        self.grants
            .write()
            .unwrap_or_else(PoisonError::into_inner)
            .remove(hash);
    }

    /// Returns whether `endpoint` may download `hash`.
    #[must_use]
    pub fn is_allowed(&self, hash: &Hash, endpoint: &EndpointId) -> bool {
        if self.own_devices.contains(endpoint) {
            return true;
        }
        self.grants
            .read()
            .unwrap_or_else(PoisonError::into_inner)
            .get(hash)
            .is_some_and(|allowed| allowed.contains(endpoint))
    }
}

/// The event mask BitBook uses for the blob provider: intercept connects and reads, and disable push.
#[must_use]
pub fn event_mask() -> EventMask {
    EventMask {
        connected: ConnectMode::Intercept,
        get: RequestMode::Intercept,
        get_many: RequestMode::Intercept,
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
                        .is_some_and(|endpoint| acl.is_allowed(&msg.inner.request.hash, endpoint));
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
    fn others_may_fetch_only_granted_hashes() {
        let friend = SecretKey::generate().public();
        let acl = BlobAcl::new(Allowlist::new());
        let granted = Hash::new(b"granted");
        let other = Hash::new(b"other");
        acl.grant(granted, [friend]);
        assert!(acl.is_allowed(&granted, &friend));
        assert!(!acl.is_allowed(&other, &friend));
        acl.revoke(&granted);
        assert!(!acl.is_allowed(&granted, &friend));
    }
}
