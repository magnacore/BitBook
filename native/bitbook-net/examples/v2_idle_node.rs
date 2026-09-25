// SPDX-License-Identifier: GPL-3.0-or-later
//! TODO V2 helper: runs one BitBook endpoint, configured exactly like the sidecar (SPEC §10.1), for a
//! fixed time, so `tests/v2_trace.sh` can record every network destination it contacts.
//!
//! It uses `presets::Minimal` with no n0 services, the DHT (`relay_only`) with public bootstrap, and
//! mDNS. Optional relays come from `BITBOOK_V2_RELAYS` (comma-separated URLs). The duration comes
//! from `BITBOOK_V2_SECS` (default 600). It stops early on Ctrl+C.

use std::time::Duration;

use bitbook_net::access::Allowlist;
use bitbook_net::endpoint::{NetConfig, bind};
use iroh::{RelayUrl, SecretKey};

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let secs: u64 = std::env::var("BITBOOK_V2_SECS")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(600);
    let relays: Vec<RelayUrl> = std::env::var("BITBOOK_V2_RELAYS")
        .ok()
        .map(|list| {
            list.split(',')
                .filter(|s| !s.is_empty())
                .map(str::parse)
                .collect::<Result<_, _>>()
        })
        .transpose()?
        .unwrap_or_default();
    let config = NetConfig {
        relays,
        dht: true,
        dht_publish: true,
        mdns: true,
        bind_addrs: Vec::new(),
    };

    let endpoint = bind(SecretKey::generate(), &config, Allowlist::new()).await?;
    println!("V2 idle node {} running for {secs} s", endpoint.id().fmt_short());
    tokio::select! {
        () = tokio::time::sleep(Duration::from_secs(secs)) => {}
        _ = tokio::signal::ctrl_c() => {}
    }
    endpoint.close().await;
    println!("V2 idle node stopped");
    Ok(())
}
