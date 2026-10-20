// SPDX-License-Identifier: GPL-3.0-or-later
//! TODO V2 helper: runs the **production** node (`bitbook_net::node::Node`, TODO 2.2) idle for a fixed time,
//! so `tests/v2_trace.sh` can record every network destination it contacts (SPEC §10.1).
//!
//! The configuration matches a default install: no n0 services, the DHT (`relay_only`) with the public
//! bootstrap fallback, and mDNS in the default `trusted` mode with **no trusted network**, so it may browse
//! but must never announce. Environment:
//! - `BITBOOK_V2_SECS`: duration (default 600)
//! - `BITBOOK_V2_RELAYS`: comma-separated friend relay URLs (default none)
//! - `BITBOOK_V2_MDNS`: `trusted` (default), `always` (the control: announcing must be seen) or `off`

use std::sync::Arc;
use std::time::Duration;

use bitbook_net::api::v1;
use bitbook_net::bootstrap::Launch;
use bitbook_net::events::EventBus;
use bitbook_net::node::{Node, StartConfig};
use bitbook_net::requests::RequestHub;
use iroh::SecretKey;

#[tokio::main]
async fn main() -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let secs: u64 = std::env::var("BITBOOK_V2_SECS")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(600);
    let relays: Vec<String> = std::env::var("BITBOOK_V2_RELAYS")
        .map(|list| {
            list.split(',')
                .filter(|s| !s.is_empty())
                .map(str::to_owned)
                .collect()
        })
        .unwrap_or_default();
    let mdns = match std::env::var("BITBOOK_V2_MDNS").as_deref() {
        Ok("always") => v1::MdnsMode::Always,
        Ok("off") => v1::MdnsMode::Off,
        _ => v1::MdnsMode::Trusted,
    };
    let request = v1::StartRequest {
        relays,
        dht: true,
        dht_publish: true,
        dht_public_bootstrap: true,
        mdns: mdns.into(),
        ..Default::default()
    };
    let dir = std::env::temp_dir().join(format!("bitbook-v2-{}", std::process::id()));
    let launch = Launch {
        token: [1; 32],
        secret_key: SecretKey::generate(),
        store_dir: dir.join("blobs"),
        staging_dir: dir.join("staging"),
        folder_root: dir.join("BitBook"),
    };
    let node = Node::start(
        &launch,
        StartConfig::parse(&request)?,
        EventBus::default(),
        Arc::new(RequestHub::default()),
    )
    .await?;
    println!("V2 idle node {} (mDNS {mdns:?}) running for {secs} s", node.id());
    tokio::select! {
        () = tokio::time::sleep(Duration::from_secs(secs)) => {}
        _ = tokio::signal::ctrl_c() => {}
    }
    node.shutdown().await;
    let _ = std::fs::remove_dir_all(&dir);
    println!("V2 idle node stopped");
    Ok(())
}
