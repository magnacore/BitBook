// SPDX-License-Identifier: GPL-3.0-or-later
//! Builds the sidecar's Iroh endpoint with **no n0 services** (SPEC §10.1, ADR-0004).
//!
//! It starts from [`presets::Minimal`]: iroh's empty builder plus the mandatory TLS crypto provider
//! (`ring`). `Builder::empty()` alone can't bind, because the crypto provider is mandatory. There's no
//! n0 DNS address lookup and no n0 relay. BitBook then adds only what the user configured: friend-run
//! relays, the Mainline DHT (relay URL only, never IP addresses) and mDNS, plus the friends-only hook.

use std::net::SocketAddr;

use iroh::endpoint::{BindError, Builder, InvalidSocketAddr, presets};
use iroh::{Endpoint, RelayMode, RelayUrl, SecretKey};
use iroh_mainline_address_lookup::DhtAddressLookup;
use iroh_mdns_address_lookup::MdnsAddressLookup;

use crate::BITBOOK_ALPN;
use crate::access::{Allowlist, FriendsOnlyHooks};

/// The user's network configuration (`bitbook.toml` `[network]`, SPEC §15).
#[derive(Debug, Clone, Default)]
pub struct NetConfig {
    /// Friend-run relays. An empty list disables relays (`RelayMode::Disabled`).
    pub relays: Vec<RelayUrl>,
    /// Look up peers on the Mainline DHT.
    pub dht: bool,
    /// Publish our own record (relay URL only) on the DHT. It's ignored when `dht` is false.
    pub dht_publish: bool,
    /// Discover and announce peers on the local network.
    pub mdns: bool,
    /// Bind only to these addresses, for tests and restricted setups. An empty list uses iroh's defaults.
    pub bind_addrs: Vec<SocketAddr>,
}

/// Errors while building or binding the endpoint.
#[derive(Debug)]
pub enum EndpointError {
    /// A configured bind address was invalid.
    InvalidBindAddr(InvalidSocketAddr),
    /// Binding the endpoint failed.
    Bind(BindError),
}

impl std::fmt::Display for EndpointError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::InvalidBindAddr(e) => write!(f, "invalid bind address: {e}"),
            Self::Bind(e) => write!(f, "binding the endpoint failed: {e}"),
        }
    }
}

impl std::error::Error for EndpointError {}

/// The ALPNs this endpoint accepts: BitBook requests, blob transfer and gossip.
#[must_use]
pub fn alpns() -> Vec<Vec<u8>> {
    vec![
        BITBOOK_ALPN.to_vec(),
        iroh_blobs::ALPN.to_vec(),
        iroh_gossip::ALPN.to_vec(),
    ]
}

/// Returns the relay mode for a relay list: only friend-run relays, never n0's.
#[must_use]
pub fn relay_mode(relays: &[RelayUrl]) -> RelayMode {
    if relays.is_empty() {
        RelayMode::Disabled
    } else {
        RelayMode::custom(relays.iter().cloned())
    }
}

/// Creates the endpoint builder for `secret_key` (the device's endpoint key) and `config`.
///
/// # Errors
///
/// Returns [`EndpointError::InvalidBindAddr`] if a configured bind address is invalid.
pub fn builder(
    secret_key: SecretKey,
    config: &NetConfig,
    allowlist: Allowlist,
) -> Result<Builder, EndpointError> {
    let mut builder = Endpoint::builder(presets::Minimal)
        .secret_key(secret_key)
        .alpns(alpns())
        .relay_mode(relay_mode(&config.relays))
        .hooks(FriendsOnlyHooks::new(allowlist));

    if !config.bind_addrs.is_empty() {
        builder = builder.clear_ip_transports();
        for addr in &config.bind_addrs {
            builder = builder.bind_addr(*addr).map_err(EndpointError::InvalidBindAddr)?;
        }
    }

    if config.dht {
        // The default address filter is relay_only: the DHT never sees our IP addresses (SPEC §10.1).
        let mut dht = DhtAddressLookup::builder();
        if !config.dht_publish {
            dht = dht.no_publish();
        }
        builder = builder.address_lookup(dht);
    }

    if config.mdns {
        builder = builder.address_lookup(MdnsAddressLookup::builder());
    }

    Ok(builder)
}

/// Builds and binds the endpoint.
///
/// # Errors
///
/// Returns an [`EndpointError`] if the configuration is invalid or binding fails.
pub async fn bind(
    secret_key: SecretKey,
    config: &NetConfig,
    allowlist: Allowlist,
) -> Result<Endpoint, EndpointError> {
    builder(secret_key, config, allowlist)?
        .bind()
        .await
        .map_err(EndpointError::Bind)
}

#[cfg(test)]
mod tests {
    use iroh::{RelayMode, RelayUrl};

    use super::{alpns, relay_mode};
    use crate::BITBOOK_ALPN;

    #[test]
    fn no_relays_means_relays_disabled() {
        assert!(matches!(relay_mode(&[]), RelayMode::Disabled));
    }

    #[test]
    fn configured_relays_are_the_only_relays() {
        let friend_relay: RelayUrl = "https://relay.example.org".parse().expect("valid URL");
        let mode = relay_mode(std::slice::from_ref(&friend_relay));
        let map = mode.relay_map();
        let urls: Vec<RelayUrl> = map.urls::<Vec<_>>();
        assert_eq!(urls, vec![friend_relay]);
    }

    #[test]
    fn endpoint_speaks_bitbook_blobs_and_gossip() {
        let alpns = alpns();
        assert!(alpns.contains(&BITBOOK_ALPN.to_vec()));
        assert!(alpns.contains(&iroh_blobs::ALPN.to_vec()));
        assert!(alpns.contains(&iroh_gossip::ALPN.to_vec()));
    }
}
