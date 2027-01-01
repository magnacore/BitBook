// SPDX-License-Identifier: GPL-3.0-or-later
//! Downloads from providers that don't play by the rules (threat model A7, TODO 5.43), on the production node over real
//! iroh endpoints on localhost.

use std::collections::HashMap;
use std::net::{Ipv4Addr, SocketAddr};
use std::path::Path;
use std::sync::Arc;
use std::time::{Duration, Instant};

use bitbook_net::api::v1;
use bitbook_net::bootstrap::Launch;
use bitbook_net::events::EventBus;
use bitbook_net::node::{Node, PART_SIZE, Pace, StartConfig, Tuning};
use iroh::endpoint::{Connection, presets};
use iroh::protocol::{AcceptError, ProtocolHandler, Router};
use iroh::{Endpoint, EndpointId, RelayMode, SecretKey};
use iroh_blobs::hashseq::HashSeq;
use iroh_blobs::provider::events::{AbortReason, EventMask, EventSender, ProviderMessage, ThrottleMode};
use iroh_blobs::store::mem::MemStore;
use iroh_blobs::{ALPN, BlobsProtocol, Hash};
use tokio::sync::mpsc;
use tonic::Code;

mod common;
use common::Scratch;

type TestResult = Result<(), Box<dyn std::error::Error + Send + Sync>>;

/// Quick enough for a test: a provider has a second to move something.
const PACE: Pace = Pace {
    within: Duration::from_secs(1),
    blob_bytes: 16 * 1024,
    part_bytes: 16 * 1024,
};

async fn node(dir: &Path, tuning: Tuning) -> Result<Arc<Node>, Box<dyn std::error::Error + Send + Sync>> {
    let launch = Launch {
        token: [0; 32],
        secret_key: SecretKey::generate(),
        store_dir: dir.join("store"),
        staging_dir: dir.join("staging"),
        folder_root: dir.join("folder"),
    };
    std::fs::create_dir_all(&launch.staging_dir)?;
    std::fs::create_dir_all(&launch.folder_root)?;
    let config = StartConfig {
        mdns: v1::MdnsMode::Off,
        bind_addrs: vec![SocketAddr::from((Ipv4Addr::LOCALHOST, 0))],
        ..StartConfig::default()
    };
    Ok(Node::start_with(&launch, config, EventBus::default(), Arc::default(), tuning).await?)
}

/// Makes `provider` a peer of `node`, at the address it has.
fn befriend(node: &Node, providers: &[&Router]) -> TestResult {
    let peers: Vec<v1::Peer> = providers
        .iter()
        .map(|p| v1::Peer {
            endpoint_id: p.endpoint().id().as_bytes().to_vec(),
            kind: v1::PeerKind::Peer.into(),
        })
        .collect();
    node.set_peers(&peers)?;
    for provider in providers {
        let direct: Vec<String> = provider
            .endpoint()
            .addr()
            .ip_addrs()
            .map(ToString::to_string)
            .collect();
        node.add_address_hints(provider.endpoint().id().as_bytes(), &direct, "")?;
    }
    Ok(())
}

async fn endpoint() -> Result<Endpoint, Box<dyn std::error::Error + Send + Sync>> {
    Ok(Endpoint::builder(presets::Minimal)
        .relay_mode(RelayMode::Disabled)
        .clear_ip_transports()
        .bind_addr(SocketAddr::from((Ipv4Addr::LOCALHOST, 0)))?
        .bind()
        .await?)
}

/// Takes every request and never answers one.
#[derive(Debug, Clone)]
struct Silent;

impl ProtocolHandler for Silent {
    async fn accept(&self, connection: Connection) -> Result<(), AcceptError> {
        let mut open = Vec::new();
        while let Ok(stream) = connection.accept_bi().await {
            open.push(stream);
        }
        Ok(())
    }
}

async fn silent() -> Result<Router, Box<dyn std::error::Error + Send + Sync>> {
    Ok(Router::builder(endpoint().await?).accept(ALPN, Silent).spawn())
}

async fn honest(
    store: &MemStore,
    events: Option<EventSender>,
) -> Result<Router, Box<dyn std::error::Error + Send + Sync>> {
    Ok(Router::builder(endpoint().await?)
        .accept(ALPN, BlobsProtocol::new(store, events))
        .spawn())
}

fn bytes_request(hash: Hash, providers: &[EndpointId]) -> v1::FetchBytesRequest {
    v1::FetchBytesRequest {
        hash: hash.as_bytes().to_vec(),
        providers: providers.iter().map(|p| p.as_bytes().to_vec()).collect(),
        limit: 1024 * 1024,
    }
}

fn sequence_request(hash: Hash, providers: &[EndpointId], size: u64, name: &str) -> v1::FetchRequest {
    v1::FetchRequest {
        hash: hash.as_bytes().to_vec(),
        format: v1::BlobFormat::HashSeq.into(),
        providers: providers.iter().map(|p| p.as_bytes().to_vec()).collect(),
        split: true,
        destination: Some(v1::fetch_request::Destination::StagingName(name.into())),
        expected_size: size,
    }
}

/// Fetches, and returns the bytes each report said were done.
async fn reported(
    node: &Node,
    request: v1::FetchRequest,
) -> (Vec<u64>, Result<v1::FetchDone, tonic::Status>) {
    let (sender, mut receiver) = mpsc::channel(16);
    let reports = tokio::spawn(async move {
        let mut done = Vec::new();
        while let Some(item) = receiver.recv().await {
            if let Ok(v1::FetchProgress {
                kind: Some(v1::fetch_progress::Kind::Status(status)),
            }) = item
            {
                done.push(status.bytes_done);
            }
        }
        done
    });
    let result = node.fetch(request, &sender).await;
    drop(sender);
    (reports.await.unwrap_or_default(), result)
}

/// Fetches with its progress read and thrown away.
async fn fetch(node: &Node, request: v1::FetchRequest) -> Result<v1::FetchDone, tonic::Status> {
    let (sender, mut receiver) = mpsc::channel(16);
    let drain = tokio::spawn(async move { while receiver.recv().await.is_some() {} });
    let result = node.fetch(request, &sender).await;
    drain.abort();
    result
}

#[tokio::test]
async fn a_silent_provider_is_left_for_the_next() -> TestResult {
    let dir = Scratch::new("fetch-silent");
    let node = node(
        &dir,
        Tuning {
            pace: PACE,
            ..Tuning::default()
        },
    )
    .await?;
    let store = MemStore::new();
    let post = store.add_slice(b"a post").await?.hash;
    let other = store.add_slice(b"another").await?.hash;
    let (silent, honest) = (silent().await?, honest(&store, None).await?);
    befriend(&node, &[&silent, &honest])?;
    let (mute, good) = (silent.endpoint().id(), honest.endpoint().id());

    let bytes = tokio::time::timeout(
        Duration::from_secs(8),
        node.fetch_bytes(&bytes_request(post, &[mute, good])),
    )
    .await??;
    assert_eq!(bytes, b"a post");

    // It's remembered: the next download asks the other one first.
    let start = Instant::now();
    assert_eq!(
        node.fetch_bytes(&bytes_request(other, &[mute, good])).await?,
        b"another"
    );
    assert!(start.elapsed() < PACE.within, "took {:?}", start.elapsed());

    // With nobody else, it ends with an error instead of waiting for ever.
    let refused = tokio::time::timeout(
        Duration::from_secs(8),
        node.fetch_bytes(&bytes_request(Hash::new(b"nobody's"), &[mute])),
    )
    .await?
    .expect_err("nobody sent it");
    assert_eq!(refused.code(), Code::NotFound, "{refused}");
    node.shutdown().await;
    Ok(())
}

/// Parts already here stay while the others are on their way, and for a while after a download failed: the store's
/// collector runs every five minutes, and a large file often takes longer.
#[tokio::test]
async fn parts_already_here_outlive_the_collector() -> TestResult {
    let dir = Scratch::new("fetch-collector");
    let gc_interval = Duration::from_millis(200);
    let node = node(
        &dir,
        Tuning {
            gc_interval,
            pace: Pace {
                within: Duration::from_secs(20),
                ..PACE
            },
        },
    )
    .await?;
    let content: Vec<u8> = (0..PART_SIZE + 1024 * 1024)
        .map(|i| u8::try_from(i % 249).unwrap_or(0))
        .collect();
    let store = MemStore::new();
    let (first, second) = content.split_at(usize::try_from(PART_SIZE)?);
    let sequence: HashSeq = [
        store.add_slice(first).await?.hash,
        store.add_slice(second).await?.hash,
    ]
    .into_iter()
    .collect();
    let late = sequence.get(1).ok_or("no second part")?;
    let root = store.add_bytes(sequence.into_inner()).await?.hash;

    // The second part comes only after the collector ran many times.
    let (events, mut asked) = EventSender::channel(
        64,
        EventMask {
            throttle: ThrottleMode::Intercept,
            get: iroh_blobs::provider::events::RequestMode::Notify,
            ..EventMask::DEFAULT
        },
    );
    tokio::spawn(async move {
        let mut slow = std::collections::HashSet::new();
        while let Some(message) = asked.recv().await {
            match message {
                ProviderMessage::GetRequestReceivedNotify(msg) => {
                    let (connection, request) = (msg.inner.connection_id, msg.inner.request_id);
                    if !msg.inner.request.ranges.is_blob()
                        && msg
                            .inner
                            .request
                            .ranges
                            .iter_non_empty_infinite()
                            .next()
                            .is_some_and(|(child, _)| child == 2)
                    {
                        slow.insert((connection, request));
                    }
                }
                ProviderMessage::Throttle(msg) => {
                    let wait = slow.remove(&(msg.inner.connection_id, msg.inner.request_id));
                    tokio::spawn(async move {
                        if wait {
                            tokio::time::sleep(gc_interval * 15).await;
                        }
                        msg.tx.send(Ok(())).await.ok();
                    });
                }
                _ => {}
            }
        }
    });
    let provider = honest(&store, Some(events)).await?;
    befriend(&node, &[&provider])?;
    let start = Instant::now();
    let done = fetch(
        &node,
        sequence_request(
            root,
            &[provider.endpoint().id()],
            content.len() as u64,
            "late.part",
        ),
    )
    .await?;
    assert!(
        start.elapsed() > gc_interval * 10,
        "the second part ({late}) was late: {:?}",
        start.elapsed()
    );
    assert!(std::fs::read(&done.path)? == content, "the file came whole");
    node.shutdown().await;
    Ok(())
}

/// Progress counts what an earlier try or another provider brought, so it goes on where it was and ends at the whole.
#[tokio::test]
async fn progress_goes_on_from_what_is_here() -> TestResult {
    let dir = Scratch::new("fetch-progress");
    let node = node(&dir, Tuning::default()).await?;
    let content: Vec<u8> = (0..3 * 1024 * 1024u32)
        .map(|i| u8::try_from(i % 241).unwrap_or(0))
        .collect();
    let whole = content.len() as u64;
    let store = MemStore::new();
    let video = store.add_slice(&content).await?.hash;

    // One that breaks off every time after a good part of it, and one that doesn't.
    let (events, mut asked) = EventSender::channel(
        64,
        EventMask {
            throttle: ThrottleMode::Intercept,
            ..EventMask::DEFAULT
        },
    );
    tokio::spawn(async move {
        let mut sent = HashMap::new();
        while let Some(message) = asked.recv().await {
            if let ProviderMessage::Throttle(msg) = message {
                let sent = sent
                    .entry((msg.inner.connection_id, msg.inner.request_id))
                    .or_insert(0);
                *sent += msg.inner.size;
                let answer = if *sent > 1024 * 1024 {
                    // Breaking off throws away what's still on its way, so that arrives first.
                    tokio::time::sleep(Duration::from_millis(500)).await;
                    Err(AbortReason::RateLimited)
                } else {
                    Ok(())
                };
                msg.tx.send(answer).await.ok();
            }
        }
    });
    let (flaky, good) = (honest(&store, Some(events)).await?, honest(&store, None).await?);
    befriend(&node, &[&flaky, &good])?;
    let target = dir.join("folder").join("video.mp4");
    let request = |providers: &[&Router]| v1::FetchRequest {
        hash: video.as_bytes().to_vec(),
        format: v1::BlobFormat::Raw.into(),
        providers: providers
            .iter()
            .map(|p| p.endpoint().id().as_bytes().to_vec())
            .collect(),
        destination: Some(v1::fetch_request::Destination::FolderPath(
            target.to_string_lossy().into_owned(),
        )),
        expected_size: whole,
        split: false,
    };

    let (first, broken) = reported(&node, request(&[&flaky])).await;
    broken.expect_err("it broke off");
    let held = *first.last().ok_or("no progress")?;
    assert!(held > 0 && held < whole, "held {held}");

    // Again with both: the flaky one goes on, then the other finishes.
    let (second, done) = reported(&node, request(&[&flaky, &good])).await;
    done?;
    assert!(std::fs::read(&target)? == content, "the file came whole");
    let start = *second.first().ok_or("no progress")?;
    assert!(start >= held / 2, "started again at {start} after {held}");
    assert!(second.is_sorted(), "never back: {second:?}");
    assert_eq!(second.last(), Some(&whole));
    node.shutdown().await;
    Ok(())
}

/// The size the feed says is always the limit: a file said to be empty is empty.
#[tokio::test]
async fn nothing_larger_than_said_is_taken() -> TestResult {
    let dir = Scratch::new("fetch-size");
    let node = node(&dir, Tuning::default()).await?;
    let store = MemStore::new();
    let photo = store.add_bytes(vec![3u8; 100_000]).await?.hash;
    let provider = honest(&store, None).await?;
    befriend(&node, &[&provider])?;
    let target = dir.join("folder").join("photo.jpg");
    let request = |size| v1::FetchRequest {
        hash: photo.as_bytes().to_vec(),
        format: v1::BlobFormat::Raw.into(),
        providers: vec![provider.endpoint().id().as_bytes().to_vec()],
        destination: Some(v1::fetch_request::Destination::FolderPath(
            target.to_string_lossy().into_owned(),
        )),
        expected_size: size,
        split: false,
    };
    for size in [0, 99_999] {
        let refused = fetch(&node, request(size)).await.expect_err("larger than said");
        assert_eq!(refused.code(), Code::ResourceExhausted, "{refused}");
        assert!(!target.exists());
    }
    assert_eq!(fetch(&node, request(100_000)).await?.size, 100_000);
    node.shutdown().await;
    Ok(())
}

/// What a feed calls a large file's list of parts is fetched only as far as such a list can be.
#[tokio::test]
async fn a_list_of_parts_longer_than_the_file_is_refused() -> TestResult {
    let dir = Scratch::new("fetch-long-list");
    let node = node(
        &dir,
        Tuning {
            pace: PACE,
            ..Tuning::default()
        },
    )
    .await?;
    let store = MemStore::new();
    let huge = store.add_bytes(vec![7u8; 8 * 1024 * 1024]).await?.hash;
    let provider = honest(&store, None).await?;
    befriend(&node, &[&provider])?;
    let refused = fetch(
        &node,
        sequence_request(huge, &[provider.endpoint().id()], 40 * 1024 * 1024, "huge.part"),
    )
    .await
    .expect_err("not a list of two parts");
    assert_eq!(refused.code(), Code::ResourceExhausted, "{refused}");

    // Nor is a list of the right length with parts larger than parts are.
    let list: HashSeq = [huge, huge].into_iter().collect();
    let list = store.add_bytes(list.into_inner()).await?.hash;
    let refused = fetch(
        &node,
        sequence_request(list, &[provider.endpoint().id()], PART_SIZE + 1024, "parts.part"),
    )
    .await
    .expect_err("the last part is larger than the file says");
    assert_eq!(refused.code(), Code::ResourceExhausted, "{refused}");
    node.shutdown().await;
    Ok(())
}

/// An exchange that took too long leaves no connection open.
#[tokio::test]
async fn a_request_that_timed_out_leaves_nothing_open() -> TestResult {
    let dir = Scratch::new("fetch-timeout");
    let node = node(&dir, Tuning::default()).await?;
    let silent = Router::builder(endpoint().await?)
        .accept(bitbook_net::BITBOOK_ALPN, Silent)
        .spawn();
    befriend(&node, &[&silent])?;
    let request = v1::OutgoingRequest {
        endpoint_id: silent.endpoint().id().as_bytes().to_vec(),
        message: b"{}".to_vec(),
        timeout_ms: 300,
        ..Default::default()
    };
    let refused = node.request(&request).await.expect_err("no reply");
    assert_eq!(refused.code(), Code::DeadlineExceeded, "{refused}");
    let start = Instant::now();
    while !node.connections().is_empty() {
        assert!(start.elapsed() < Duration::from_secs(5), "still connected");
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    node.shutdown().await;
    Ok(())
}
