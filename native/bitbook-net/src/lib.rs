// SPDX-License-Identifier: GPL-3.0-or-later
//! `bitbook-net`: the BitBook networking sidecar.
//!
//! It hosts Iroh (connections and hole punching), `iroh-blobs` (verified transfer), `iroh-gossip`
//! (announcements), DHT and mDNS address lookup, and friends-only access control. It exposes a narrow
//! gRPC API to the BitBook daemon. All social and sync logic lives in the C# daemon, not here
//! (analysis §5.3).
//!

pub mod access;
pub mod api;
pub mod blob_access;
pub mod bootstrap;
pub mod endpoint;
pub mod events;
pub mod fetcher;
pub mod framing;
pub mod lan;
pub mod node;
pub mod requests;
pub mod server;
pub mod service;

/// The ALPN of the BitBook request/response protocol (SPEC §9.1).
/// It must match `BitBook.Core.ProtocolConstants.Alpn` in C#.
pub const BITBOOK_ALPN: &[u8] = b"bitbook/1";

/// The value of the `format` field in every BitBook file and document (SPEC §17.1).
pub const FORMAT_VERSION: u32 = 1;

/// Returns this sidecar's version, for the version handshake with the daemon (TODO 2.3).
#[must_use]
pub fn version() -> &'static str {
    env!("CARGO_PKG_VERSION")
}

#[cfg(test)]
mod tests {
    use super::{BITBOOK_ALPN, FORMAT_VERSION, version};

    #[test]
    fn alpn_matches_spec() {
        assert_eq!(BITBOOK_ALPN, b"bitbook/1");
    }

    #[test]
    fn format_version_matches_spec() {
        assert_eq!(FORMAT_VERSION, 1);
    }

    #[test]
    fn version_is_the_crate_version() {
        assert_eq!(version(), "0.1.0");
    }

    /// Checks at compile time that the pinned iroh exposes the endpoint builder that SPEC §10.1 requires:
    /// `Builder::empty()`, with no n0 DNS and no relays. Runtime behaviour is validated in Stage 0 (V1, V2).
    #[test]
    fn iroh_empty_builder_is_available() {
        let _builder: iroh::endpoint::Builder = iroh::endpoint::Builder::empty();
    }
}
