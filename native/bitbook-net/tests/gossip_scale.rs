// SPDX-License-Identifier: GPL-3.0-or-later
//! TODO V8: iroh-gossip 0.101 with about 150 peers on one topic (an audience of 150 friends).
//!
//! Heavy and ignored by default. Run it with:
//!
//! ```text
//! BITBOOK_GOSSIP_PEERS=150 cargo test --release --locked --test gossip_scale -- --ignored --nocapture
//! ```
//!
//! Every peer runs a real endpoint on localhost with the friends-only hook. Each one bootstraps from
//! the author plus two other peers, like friends who know only part of the circle. It measures join
//! time, delivery ratio and latency of `HEAD_ANNOUNCE`-sized messages, and memory.

use std::collections::HashMap;
use std::net::{Ipv4Addr, SocketAddr};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use bitbook_net::access::Allowlist;
use bitbook_net::endpoint::{NetConfig, builder};
use futures_lite::StreamExt;
use iroh::address_lookup::memory::MemoryLookup;
use iroh::protocol::Router;
use iroh::{EndpointId, SecretKey};
use iroh_gossip::api::{Event, GossipSender};
use iroh_gossip::net::Gossip;
use iroh_gossip::proto::TopicId;

type AnyResult<T> = Result<T, Box<dyn std::error::Error + Send + Sync>>;

const ANNOUNCE_BYTES: usize = 320; // about a signed head (SPEC §8.2)

fn peers() -> usize {
    std::env::var("BITBOOK_GOSSIP_PEERS")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(150)
}

fn peak_rss_mib() -> u64 {
    std::fs::read_to_string("/proc/self/status")
        .ok()
        .and_then(|s| {
            s.lines()
                .find(|l| l.starts_with("VmHWM:"))
                .and_then(|l| l.split_whitespace().nth(1).and_then(|kb| kb.parse::<u64>().ok()))
        })
        .map_or(0, |kb| kb / 1024)
}

fn percentile(sorted: &[Duration], p: usize) -> Duration {
    if sorted.is_empty() {
        return Duration::ZERO;
    }
    sorted[(sorted.len() - 1) * p / 100]
}

struct Peer {
    _router: Router,
    sender: GossipSender,
}

#[tokio::test(flavor = "multi_thread", worker_threads = 8)]
#[ignore = "scale test: run explicitly with --ignored"]
async fn v8_gossip_reaches_an_audience_of_150() -> AnyResult<()> {
    let count = peers();
    let lookup = MemoryLookup::new();
    let allowlist = Allowlist::new();
    let config = NetConfig {
        bind_addrs: vec![SocketAddr::from((Ipv4Addr::LOCALHOST, 0))],
        ..NetConfig::default()
    };
    let topic = TopicId::from_bytes([7u8; 32]);

    // Bind every endpoint first, so all addresses and IDs are known (a friend circle).
    let mut endpoints = Vec::with_capacity(count);
    for _ in 0..count {
        let endpoint = builder(SecretKey::generate(), &config, allowlist.clone())?
            .address_lookup(lookup.clone())
            .bind()
            .await?;
        lookup.add_endpoint_info(endpoint.addr());
        allowlist.insert(endpoint.id());
        endpoints.push(endpoint);
    }
    let ids: Vec<EndpointId> = endpoints.iter().map(iroh::Endpoint::id).collect();

    // Delivery log: message id -> receive times.
    let deliveries: Arc<Mutex<HashMap<u64, Vec<Instant>>>> = Arc::default();
    let join_started = Instant::now();
    let mut peers_list = Vec::with_capacity(count);
    let mut state = 0x9E37_79B9_7F4A_7C15_u64;
    for (i, endpoint) in endpoints.into_iter().enumerate() {
        let gossip = Gossip::builder().spawn(endpoint.clone());
        let router = Router::builder(endpoint)
            .accept(iroh_gossip::ALPN, gossip.clone())
            .spawn();
        // Bootstrap: the author (peer 0) plus two pseudo-random earlier peers.
        let mut bootstrap = Vec::new();
        if i > 0 {
            bootstrap.push(ids[0]);
            for _ in 0..2 {
                state ^= state << 13;
                state ^= state >> 7;
                state ^= state << 17;
                let j = usize::try_from(state % u64::try_from(i)?)?;
                bootstrap.push(ids[j]);
            }
        }
        let topic_handle = gossip.subscribe(topic, bootstrap).await?;
        let (sender, mut receiver) = topic_handle.split();
        let log = deliveries.clone();
        tokio::spawn(async move {
            while let Some(Ok(event)) = receiver.next().await {
                if let Event::Received(message) = event {
                    let id = u64::from_le_bytes(message.content[..8].try_into().unwrap_or([0; 8]));
                    log.lock()
                        .expect("lock")
                        .entry(id)
                        .or_default()
                        .push(Instant::now());
                }
            }
        });
        peers_list.push(Peer {
            _router: router,
            sender,
        });
    }
    // Give the membership layer time to settle (HyParView joins and shuffles).
    tokio::time::sleep(Duration::from_secs(5)).await;
    let join_secs = join_started.elapsed().as_secs_f64();

    // Ten announcements: five from the author and five from other members.
    let mut sent: Vec<(u64, Instant)> = Vec::new();
    for message_id in 1..=10u64 {
        let from = if message_id <= 5 {
            0
        } else {
            usize::try_from(message_id * 13)? % count
        };
        let mut content = vec![0u8; ANNOUNCE_BYTES];
        content[..8].copy_from_slice(&message_id.to_le_bytes());
        let at = Instant::now();
        peers_list[from].sender.broadcast(content.into()).await?;
        sent.push((message_id, at));
        tokio::time::sleep(Duration::from_millis(200)).await;
    }
    tokio::time::sleep(Duration::from_secs(10)).await;

    report(count, join_secs, &sent, &deliveries.lock().expect("lock"))
}

/// Prints the V8 measurements and checks delivery and latency targets.
fn report(
    count: usize,
    join_secs: f64,
    sent: &[(u64, Instant)],
    log: &HashMap<u64, Vec<Instant>>,
) -> AnyResult<()> {
    let mut latencies: Vec<Duration> = Vec::new();
    let mut delivered_total = 0usize;
    let mut per_message: Vec<(u64, usize)> = Vec::new();
    for (message_id, at) in sent {
        let times = log.get(message_id).cloned().unwrap_or_default();
        delivered_total += times.len();
        per_message.push((*message_id, times.len()));
        latencies.extend(times.iter().map(|t| t.duration_since(*at)));
    }
    latencies.sort();
    let expected = sent.len() * (count - 1);
    let ratio = f64::from(u32::try_from(delivered_total)?) / f64::from(u32::try_from(expected)?);
    println!("V8 per-message deliveries (id, receivers): {per_message:?}");
    println!(
        "V8: {count} peers, join+settle {join_secs:.1} s, delivered {delivered_total}/{expected} ({:.1}%), latency p50 {:?} p95 {:?} max {:?}, peak RSS {} MiB",
        ratio * 100.0,
        percentile(&latencies, 50),
        percentile(&latencies, 95),
        latencies.last().copied().unwrap_or_default(),
        peak_rss_mib()
    );
    // Gossip is best effort: across 15 runs, 12 delivered 100%, 2 delivered 99.7% and one 78.5%, when a
    // peer briefly dropped out of the overlay. BitBook therefore never relies on gossip alone. Missed
    // heads are recovered by the HEADS_QUERY pull on reconnect and periodically (SPEC §9.4,
    // docs/validation/V8.md). This test measures gossip, and fails only if it is broadly broken.
    assert!(
        ratio >= 0.75,
        "gossip must reach most of the audience; anti-entropy covers the rest"
    );
    assert!(
        percentile(&latencies, 50) < Duration::from_millis(500),
        "median delivery must be fast"
    );
    Ok(())
}
