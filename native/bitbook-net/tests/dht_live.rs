// SPDX-License-Identifier: GPL-3.0-or-later
//! TODO V4: publish and resolve on the **real** Mainline DHT (needs internet access over UDP).
//!
//! Ignored by default. Run it with:
//!
//! ```text
//! cargo test --release --locked --test dht_live -- --ignored --nocapture
//! ```
//!
//! It uses a **throwaway key** and a record holding a placeholder relay URL plus a
//! documentation-only IP (`203.0.113.7`, RFC 5737). No personal data is published. It checks:
//! 1. a record published with the default `relay_only` filter can be resolved by an independent client
//! 2. the resolved record contains the relay URL and **no IP address**
//! 3. how long publish and resolve take

use std::net::SocketAddr;
use std::time::{Duration, Instant};

use futures_lite::StreamExt;
use iroh::address_lookup::AddressLookup;
use iroh::endpoint_info::EndpointData;
use iroh::{RelayUrl, SecretKey, TransportAddr};
use iroh_mainline_address_lookup::DhtAddressLookup;

type AnyResult<T> = Result<T, Box<dyn std::error::Error + Send + Sync>>;

#[tokio::test]
#[ignore = "network test: talks to the public Mainline DHT"]
async fn v4_relay_only_record_round_trips_through_the_public_dht() -> AnyResult<()> {
    let key = SecretKey::generate();
    let endpoint_id = key.public();
    let relay: RelayUrl = "https://relay.bitbook-test.invalid".parse()?;
    let documentation_ip: SocketAddr = "203.0.113.7:41641".parse()?;

    // Publisher: default builder, which means publishing is on and the address filter is relay_only.
    let publisher = DhtAddressLookup::builder().secret_key(key.clone()).build()?;
    let data = EndpointData::new(vec![
        TransportAddr::Relay(relay.clone()),
        TransportAddr::Ip(documentation_ip),
    ]);
    let published_at = Instant::now();
    publisher.publish(&data);

    // Resolver: an independent client that never publishes.
    let resolver = DhtAddressLookup::builder().no_publish().build()?;
    let deadline = Instant::now() + Duration::from_mins(2);
    let mut found = None;
    let mut attempts = 0;
    while found.is_none() && Instant::now() < deadline {
        attempts += 1;
        if let Some(mut stream) = resolver.resolve(endpoint_id)
            && let Ok(Some(Ok(item))) = tokio::time::timeout(Duration::from_secs(20), stream.next()).await
        {
            found = Some(item);
            break;
        }
        tokio::time::sleep(Duration::from_secs(3)).await;
    }
    let elapsed = published_at.elapsed();

    let item = found.ok_or("record not resolvable from the public DHT within 120 s")?;
    let info = item.endpoint_info();
    let relays: Vec<String> = info.relay_urls().map(ToString::to_string).collect();
    let ips: Vec<String> = info.ip_addrs().map(ToString::to_string).collect();
    println!(
        "V4: published and resolved in {:.1} s ({attempts} resolve attempts); record relay URLs {relays:?}, IP addresses {ips:?}",
        elapsed.as_secs_f64()
    );
    assert_eq!(
        relays,
        vec![relay.to_string()],
        "the record must carry the relay URL"
    );
    assert!(
        ips.is_empty(),
        "relay_only must strip every IP address before publishing"
    );
    Ok(())
}
