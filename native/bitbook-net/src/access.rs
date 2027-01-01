// SPDX-License-Identifier: GPL-3.0-or-later
//! Friends-only access control at the connection level (SPEC §9.3, §11.1).
//!
//! One iroh [`EndpointHooks::after_handshake`] hook decides every incoming and outgoing connection
//! once the remote's endpoint ID and ALPN are known, and [`EndpointHooks::before_connect`] stops an
//! outgoing one it would refuse before a packet leaves:
//!
//! - an endpoint on the allowlist (own devices and accepted friends) may use any BitBook ALPN;
//! - an **unknown** endpoint may only use `bitbook/1`, where the protocol handler accepts at most one
//!   of the few messages allowed from strangers (SPEC §9.3);
//! - everything else is rejected before any application data is exchanged.

use std::collections::HashSet;
use std::future::Future;
use std::sync::{Arc, PoisonError, RwLock};

use iroh::endpoint::{AfterHandshakeOutcome, BeforeConnectOutcome, Connection, EndpointHooks, VarInt};
use iroh::{EndpointAddr, EndpointId};

use crate::BITBOOK_ALPN;
use crate::events::ConnectionTracker;

/// QUIC application error code sent when the access policy rejects a connection.
pub const ACCESS_DENIED_CODE: u32 = 403;

/// Close reason sent when the access policy rejects a connection.
pub const ACCESS_DENIED_REASON: &[u8] = b"bitbook: access denied";

/// The set of endpoint IDs allowed full access: the user's own devices and accepted friends' devices.
///
/// Cloning is cheap and all clones share the same set, so the daemon can update it while the endpoint runs.
#[derive(Debug, Clone, Default)]
pub struct Allowlist {
    inner: Arc<RwLock<HashSet<EndpointId>>>,
}

impl Allowlist {
    /// Creates an empty allowlist.
    #[must_use]
    pub fn new() -> Self {
        Self::default()
    }

    /// Replaces the whole allowlist, for example after the daemon recomputed friends and devices.
    pub fn replace(&self, endpoints: impl IntoIterator<Item = EndpointId>) {
        let mut set = self.inner.write().unwrap_or_else(PoisonError::into_inner);
        *set = endpoints.into_iter().collect();
    }

    /// Adds one endpoint.
    pub fn insert(&self, endpoint: EndpointId) {
        self.inner
            .write()
            .unwrap_or_else(PoisonError::into_inner)
            .insert(endpoint);
    }

    /// Removes one endpoint, for example on unfriend or device revocation.
    pub fn remove(&self, endpoint: &EndpointId) {
        self.inner
            .write()
            .unwrap_or_else(PoisonError::into_inner)
            .remove(endpoint);
    }

    /// Returns whether the endpoint has full access.
    #[must_use]
    pub fn contains(&self, endpoint: &EndpointId) -> bool {
        self.inner
            .read()
            .unwrap_or_else(PoisonError::into_inner)
            .contains(endpoint)
    }
}

/// The access decision for one connection.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Decision {
    /// A known endpoint: every BitBook protocol is available.
    Allow,
    /// An unknown endpoint on `bitbook/1`: the handler must accept at most one stranger-allowed message.
    AllowRestricted,
    /// Rejected before any application data is exchanged.
    Deny,
}

/// Decides access for a connection from `remote` using `alpn`. Pure, so it's unit-testable.
#[must_use]
pub fn decide(allowlist: &Allowlist, remote: &EndpointId, alpn: &[u8]) -> Decision {
    if allowlist.contains(remote) {
        Decision::Allow
    } else if alpn == BITBOOK_ALPN {
        Decision::AllowRestricted
    } else {
        Decision::Deny
    }
}

/// The iroh endpoint hook that enforces [`decide`] on every connection, and reports allowed peers'
/// connections to an optional [`ConnectionTracker`].
#[derive(Debug, Clone)]
pub struct FriendsOnlyHooks {
    allowlist: Allowlist,
    tracker: Option<ConnectionTracker>,
}

impl FriendsOnlyHooks {
    /// Creates the hook over a shared allowlist.
    #[must_use]
    pub fn new(allowlist: Allowlist) -> Self {
        Self {
            allowlist,
            tracker: None,
        }
    }

    /// Also reports connections of allowlisted peers to `tracker` (strangers' aren't reported).
    #[must_use]
    pub fn with_tracker(mut self, tracker: ConnectionTracker) -> Self {
        self.tracker = Some(tracker);
        self
    }
}

impl EndpointHooks for FriendsOnlyHooks {
    fn before_connect<'a>(
        &'a self,
        remote_addr: &'a EndpointAddr,
        alpn: &'a [u8],
    ) -> impl Future<Output = BeforeConnectOutcome> + Send + 'a {
        let decision = decide(&self.allowlist, &remote_addr.id, alpn);
        async move {
            match decision {
                Decision::Allow | Decision::AllowRestricted => BeforeConnectOutcome::Accept,
                Decision::Deny => BeforeConnectOutcome::Reject,
            }
        }
    }

    fn after_handshake<'a>(
        &'a self,
        conn: &'a Connection,
    ) -> impl Future<Output = AfterHandshakeOutcome> + Send + 'a {
        let mut decision = decide(&self.allowlist, &conn.remote_id(), conn.alpn());
        if let (Decision::Allow, Some(tracker)) = (decision, &self.tracker) {
            tracker.track(conn);
            // Decided again once it's tracked: an endpoint removed in between was either closed with the others it had,
            // or is refused here.
            decision = decide(&self.allowlist, &conn.remote_id(), conn.alpn());
        }
        async move {
            match decision {
                Decision::Allow | Decision::AllowRestricted => AfterHandshakeOutcome::Accept,
                Decision::Deny => AfterHandshakeOutcome::Reject {
                    error_code: VarInt::from_u32(ACCESS_DENIED_CODE),
                    reason: ACCESS_DENIED_REASON.to_vec(),
                },
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use iroh::SecretKey;

    use super::{Allowlist, Decision, decide};
    use crate::BITBOOK_ALPN;

    fn endpoint() -> iroh::EndpointId {
        SecretKey::generate().public()
    }

    #[test]
    fn known_endpoint_is_allowed_on_every_protocol() {
        let friend = endpoint();
        let allowlist = Allowlist::new();
        allowlist.insert(friend);
        assert_eq!(decide(&allowlist, &friend, iroh_blobs::ALPN), Decision::Allow);
        assert_eq!(decide(&allowlist, &friend, iroh_gossip::ALPN), Decision::Allow);
        assert_eq!(decide(&allowlist, &friend, BITBOOK_ALPN), Decision::Allow);
    }

    #[test]
    fn stranger_is_restricted_to_bitbook_protocol() {
        let allowlist = Allowlist::new();
        let stranger = endpoint();
        assert_eq!(
            decide(&allowlist, &stranger, BITBOOK_ALPN),
            Decision::AllowRestricted
        );
        assert_eq!(decide(&allowlist, &stranger, iroh_blobs::ALPN), Decision::Deny);
        assert_eq!(decide(&allowlist, &stranger, iroh_gossip::ALPN), Decision::Deny);
        assert_eq!(decide(&allowlist, &stranger, b"something/else"), Decision::Deny);
    }

    #[test]
    fn removal_and_replacement_take_effect_immediately() {
        let friend = endpoint();
        let allowlist = Allowlist::new();
        allowlist.insert(friend);
        allowlist.remove(&friend);
        assert_eq!(decide(&allowlist, &friend, iroh_blobs::ALPN), Decision::Deny);

        let other = endpoint();
        allowlist.replace([other]);
        assert_eq!(decide(&allowlist, &other, iroh_blobs::ALPN), Decision::Allow);
        assert_eq!(decide(&allowlist, &friend, iroh_blobs::ALPN), Decision::Deny);
    }
}
