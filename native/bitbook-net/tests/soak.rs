// SPDX-License-Identifier: GPL-3.0-or-later
//! TODO V5: iroh-blobs 0.103 soak tests on real endpoints (localhost, no relays, no lookups).
//!
//! These tests are heavy and ignored by default. Run them with:
//!
//! ```text
//! BITBOOK_SOAK_MB=4096 cargo test --release --locked --test soak -- --ignored --nocapture --test-threads=1
//! ```
//!
//! - **a:** raw blob with fallback between 3 providers, where providers die mid-transfer
//! - **b:** the receiver is stopped and restarted 10 times, and must resume without starting over
//! - **c:** the receiver process is **killed with SIGKILL** mid-write (twice), and the store must survive
//! - **d:** a hash sequence of 32 MiB parts fetched in parallel from 3 providers (`Split` + `Shuffled`)

mod common;
use common::Scratch;
use std::collections::HashMap;
use std::io::{BufRead, BufReader, Read, Write};
use std::net::{Ipv4Addr, SocketAddr};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::str::FromStr;
use std::sync::Arc;
use std::time::Instant;

use bitbook_net::access::Allowlist;
use bitbook_net::blob_access::{BlobAcl, spawn_blob_access};
use bitbook_net::endpoint::{NetConfig, builder};
use futures_lite::StreamExt;
use iroh::address_lookup::memory::MemoryLookup;
use iroh::protocol::Router;
use iroh::{EndpointAddr, EndpointId, SecretKey};
use iroh_blobs::api::blobs::{AddBytesOptions, AddPathOptions, BlobStatus, ImportMode};
use iroh_blobs::api::downloader::{
    DownloadOptions, DownloadProgressItem, Downloader, Shuffled, SplitStrategy,
};
use iroh_blobs::hashseq::HashSeq;
use iroh_blobs::protocol::GetRequest;
use iroh_blobs::store::fs::FsStore;
use iroh_blobs::{BlobFormat, BlobsProtocol, Hash};

type TestResult = Result<(), Box<dyn std::error::Error + Send + Sync>>;
type AnyResult<T> = Result<T, Box<dyn std::error::Error + Send + Sync>>;

const MIB: u64 = 1024 * 1024;
const PART_SIZE: u64 = 32 * MIB;
/// I/O buffer size for generating and comparing test files.
const BUFFER: usize = 8 * 1024 * 1024;

fn soak_bytes() -> u64 {
    std::env::var("BITBOOK_SOAK_MB")
        .ok()
        .and_then(|v| v.parse().ok())
        .unwrap_or(4096)
        * MIB
}

fn scratch(name: &str) -> Scratch {
    Scratch::new(&format!("soak-{name}"))
}

/// Writes `len` pseudo-random bytes (xorshift64) in 8 MiB chunks.
fn write_random_file(path: &Path, len: u64, seed: u64) {
    let mut file = std::io::BufWriter::new(std::fs::File::create(path).expect("create"));
    let mut state = seed | 1;
    let mut written = 0u64;
    let mut chunk = vec![0u8; BUFFER];
    while written < len {
        for word in chunk.chunks_exact_mut(8) {
            state ^= state << 13;
            state ^= state >> 7;
            state ^= state << 17;
            word.copy_from_slice(&state.to_le_bytes());
        }
        let take = usize::try_from((len - written).min(chunk.len() as u64)).expect("fits");
        file.write_all(&chunk[..take]).expect("write");
        written += take as u64;
    }
    file.flush().expect("flush");
}

/// Throughput in MiB/s, for reporting only.
fn mib_per_second(bytes: u64, secs: f64) -> f64 {
    f64::from(u32::try_from(bytes / MIB).unwrap_or(u32::MAX)) / secs
}

/// Peak resident memory of this process (Linux `VmHWM`), in MiB.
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

fn localhost() -> NetConfig {
    NetConfig {
        bind_addrs: vec![SocketAddr::from((Ipv4Addr::LOCALHOST, 0))],
        ..NetConfig::default()
    }
}

struct Node {
    router: Router,
    store: FsStore,
    allowlist: Allowlist,
    acl: BlobAcl,
    lookup: MemoryLookup,
}

impl Node {
    async fn spawn(store_dir: &Path, key: SecretKey) -> AnyResult<Self> {
        let allowlist = Allowlist::new();
        let acl = BlobAcl::new(Allowlist::new());
        let lookup = MemoryLookup::new();
        let endpoint = builder(key, &localhost(), allowlist.clone())?
            .address_lookup(lookup.clone())
            .bind()
            .await?;
        let store = FsStore::load(store_dir).await?;
        let events = spawn_blob_access(allowlist.clone(), acl.clone());
        let router = Router::builder(endpoint)
            .accept(iroh_blobs::ALPN, BlobsProtocol::new(&store, Some(events)))
            .spawn();
        Ok(Self {
            router,
            store,
            allowlist,
            acl,
            lookup,
        })
    }

    fn id(&self) -> EndpointId {
        self.router.endpoint().id()
    }

    fn addr(&self) -> EndpointAddr {
        self.router.endpoint().addr()
    }

    fn befriend(&self, other: &Node) {
        self.lookup.add_endpoint_info(other.addr());
        self.allowlist.insert(other.id());
    }

    async fn import_reference(&self, path: &Path) -> AnyResult<Hash> {
        let options = AddPathOptions {
            path: path.to_path_buf(),
            format: BlobFormat::Raw,
            mode: ImportMode::TryReference,
        };
        Ok(self.store.add_path_with_opts(options).await?.hash)
    }

    /// Stops the node. `Router::shutdown` also shuts down the store, because `BlobsProtocol::shutdown`
    /// calls `store.shutdown()`. A second `store.shutdown()` would fail with "Sender closed".
    async fn stop(self) -> AnyResult<()> {
        self.router.shutdown().await?;
        Ok(())
    }
}

async fn is_complete(store: &FsStore, hash: Hash) -> AnyResult<bool> {
    Ok(matches!(store.status(hash).await?, BlobStatus::Complete { .. }))
}

/// Providers that all hold `file` (referenced in place) and allow `receiver_id` to fetch `hash`.
async fn providers(dir: &Path, file: &Path, count: usize) -> AnyResult<(Vec<Node>, Hash)> {
    let mut nodes = Vec::new();
    let mut hash = None;
    for i in 0..count {
        let node = Node::spawn(&dir.join(format!("provider-{i}")), SecretKey::generate()).await?;
        hash = Some(node.import_reference(file).await?);
        nodes.push(node);
    }
    Ok((nodes, hash.expect("at least one provider")))
}

fn connect(receiver: &Node, providers: &[Node], hash: Hash) {
    for provider in providers {
        receiver.befriend(provider);
        provider.befriend(receiver);
        grant(&provider.acl, hash, [receiver.id()]);
    }
}

// ---------------------------------------------------------------------------------------------------------
// a: fallback between providers that die mid-transfer
// ---------------------------------------------------------------------------------------------------------

#[tokio::test]
#[ignore = "soak test: run explicitly with --ignored"]
async fn v5a_raw_blob_falls_back_between_dying_providers() -> TestResult {
    let size = soak_bytes();
    let dir = scratch("a");
    let file = dir.join("video.bin");
    write_random_file(&file, size, 11);

    let (mut providers, hash) = providers(&dir, &file, 3).await?;
    let receiver = Node::spawn(&dir.join("receiver"), SecretKey::generate()).await?;
    connect(&receiver, &providers, hash);
    let order: Vec<EndpointId> = providers.iter().map(Node::id).collect();

    let started = Instant::now();
    let downloader = Downloader::new(&receiver.store, receiver.router.endpoint());
    let mut progress = downloader.download(hash, order.clone()).stream().await?;
    let mut tried: Vec<EndpointId> = Vec::new();
    let mut failed = 0usize;
    let mut resume_offsets: Vec<u64> = Vec::new();
    let mut killed = 0usize;
    while let Some(item) = progress.next().await {
        match item {
            DownloadProgressItem::TryProvider { id, .. } => tried.push(id),
            DownloadProgressItem::ProviderFailed { .. } => failed += 1,
            DownloadProgressItem::Progress(offset) => {
                if tried.len() > resume_offsets.len() {
                    resume_offsets.push(offset);
                }
                // Kill the serving provider at 25% and at 60%.
                let threshold = [size / 4, size * 3 / 5];
                if killed < 2 && offset >= threshold[killed] {
                    let dying = providers.remove(0);
                    println!(
                        "V5a: killing provider {} at {} MiB",
                        dying.id().fmt_short(),
                        offset / MIB
                    );
                    dying.stop().await?;
                    killed += 1;
                }
            }
            DownloadProgressItem::Error(e) => return Err(format!("download error: {e}").into()),
            DownloadProgressItem::DownloadError => return Err("download failed".into()),
            DownloadProgressItem::PartComplete { .. } => {}
        }
    }
    let secs = started.elapsed().as_secs_f64();
    let complete = is_complete(&receiver.store, hash).await?;
    println!(
        "V5a: {} MiB in {secs:.1} s ({:.0} MiB/s), providers tried {}, failed {failed}, first offsets per provider {:?} MiB, complete={complete}, peak RSS {} MiB",
        size / MIB,
        mib_per_second(size, secs),
        tried.len(),
        resume_offsets.iter().map(|o| o / MIB).collect::<Vec<_>>(),
        peak_rss_mib()
    );
    assert!(complete, "the blob must be complete and verified");
    assert_eq!(
        tried, order,
        "providers must be tried in order: first, then fallback, then fallback"
    );
    assert_eq!(failed, 2, "exactly the two killed providers must fail");
    Ok(())
}

// ---------------------------------------------------------------------------------------------------------
// b: stop and restart the receiver 10 times
// ---------------------------------------------------------------------------------------------------------

#[tokio::test]
#[ignore = "soak test: run explicitly with --ignored"]
async fn v5b_receiver_stopped_and_resumed_ten_times() -> TestResult {
    let size = soak_bytes();
    let dir = scratch("b");
    let file = dir.join("video.bin");
    write_random_file(&file, size, 22);
    let (providers, hash) = providers(&dir, &file, 1).await?;
    let receiver_key = SecretKey::generate();
    let store_dir = dir.join("receiver");

    let mut stop_offsets: Vec<u64> = Vec::new();
    let mut start_offsets: Vec<u64> = Vec::new();
    let started = Instant::now();
    for round in 0..=10u64 {
        let receiver = Node::spawn(&store_dir, receiver_key.clone()).await?;
        connect(&receiver, &providers, hash);
        let downloader = Downloader::new(&receiver.store, receiver.router.endpoint());
        let mut progress = downloader
            .download(hash, vec![providers[0].id()])
            .stream()
            .await?;
        let stop_at = if round < 10 {
            size * (round + 1) / 11
        } else {
            u64::MAX
        };
        let mut first = None;
        while let Some(item) = progress.next().await {
            match item {
                DownloadProgressItem::Progress(offset) => {
                    first.get_or_insert(offset);
                    if offset >= stop_at {
                        stop_offsets.push(offset);
                        break;
                    }
                }
                DownloadProgressItem::Error(e) => return Err(format!("round {round}: {e}").into()),
                DownloadProgressItem::DownloadError => return Err(format!("round {round}: failed").into()),
                _ => {}
            }
        }
        start_offsets.push(first.unwrap_or(0));
        drop(progress);
        drop(downloader);
        if round == 10 {
            assert!(
                is_complete(&receiver.store, hash).await?,
                "the blob must be complete after the final round"
            );
        }
        receiver.stop().await?;
    }
    println!(
        "V5b: {} MiB, 10 interruptions, start offsets {:?} MiB, stop offsets {:?} MiB, total {:.1} s",
        size / MIB,
        start_offsets.iter().map(|o| o / MIB).collect::<Vec<_>>(),
        stop_offsets.iter().map(|o| o / MIB).collect::<Vec<_>>(),
        started.elapsed().as_secs_f64()
    );
    // Each restart must resume near where the previous round stopped (up to one 16 KiB chunk group lost),
    // not from zero.
    for round in 1..=10 {
        let previous_stop = stop_offsets[round - 1];
        assert!(
            start_offsets[round] + 64 * 1024 >= previous_stop.saturating_sub(4 * MIB),
            "round {round} restarted at {} MiB, but the previous round reached {} MiB",
            start_offsets[round] / MIB,
            previous_stop / MIB
        );
    }
    Ok(())
}

// ---------------------------------------------------------------------------------------------------------
// c: SIGKILL the receiver process mid-write
// ---------------------------------------------------------------------------------------------------------

/// Child role for test c. It does nothing unless started by the parent with `BITBOOK_SOAK_CHILD=1`.
#[tokio::test]
#[ignore = "helper process for v5c"]
async fn v5c_child_receiver() -> TestResult {
    if std::env::var("BITBOOK_SOAK_CHILD").is_err() {
        return Ok(());
    }
    let env = |k: &str| std::env::var(k).expect(k);
    let key_bytes: [u8; 32] = hex_to_32(&env("CHILD_KEY"));
    let provider_id = EndpointId::from_str(&env("PROVIDER_ID"))?;
    let provider_addr: SocketAddr = env("PROVIDER_ADDR").parse()?;
    let hash = Hash::from_str(&env("HASH"))?;

    let receiver = Node::spawn(Path::new(&env("STORE")), SecretKey::from_bytes(&key_bytes)).await?;
    receiver
        .lookup
        .add_endpoint_info(EndpointAddr::new(provider_id).with_ip_addr(provider_addr));
    receiver.allowlist.insert(provider_id);
    let downloader = Downloader::new(&receiver.store, receiver.router.endpoint());
    let mut progress = downloader.download(hash, vec![provider_id]).stream().await?;
    let mut out = std::io::stdout();
    while let Some(item) = progress.next().await {
        if let DownloadProgressItem::Progress(offset) = item {
            writeln!(out, "PROGRESS {offset}")?;
            out.flush()?;
        }
    }
    writeln!(out, "DONE")?;
    out.flush()?;
    receiver.stop().await?;
    Ok(())
}

fn hex_to_32(s: &str) -> [u8; 32] {
    let mut out = [0u8; 32];
    for (i, byte) in out.iter_mut().enumerate() {
        *byte = u8::from_str_radix(&s[2 * i..2 * i + 2], 16).expect("hex");
    }
    out
}

fn to_hex(bytes: &[u8]) -> String {
    use std::fmt::Write as _;
    bytes
        .iter()
        .fold(String::with_capacity(bytes.len() * 2), |mut out, b| {
            let _ = write!(out, "{b:02x}");
            out
        })
}

/// Runs the child receiver and kills it with SIGKILL once it passes `kill_at` bytes (or never).
/// Returns the last reported offset and whether the child finished.
fn run_child(env: &[(&str, String)], kill_at: Option<u64>) -> (u64, bool) {
    let mut child = Command::new(std::env::current_exe().expect("test binary"))
        .args([
            "--exact",
            "v5c_child_receiver",
            "--ignored",
            "--nocapture",
            "--test-threads=1",
        ])
        .env("BITBOOK_SOAK_CHILD", "1")
        .envs(env.iter().map(|(k, v)| (*k, v.as_str())))
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .spawn()
        .expect("spawn child");
    let stdout = child.stdout.take().expect("stdout");
    let mut last = 0;
    let mut done = false;
    for line in BufReader::new(stdout).lines().map_while(Result::ok) {
        if let Some(offset) = line.strip_prefix("PROGRESS ").and_then(|v| v.parse::<u64>().ok()) {
            last = offset;
            if kill_at.is_some_and(|k| offset >= k) {
                child.kill().expect("SIGKILL child");
                break;
            }
        } else if line == "DONE" {
            done = true;
        }
    }
    let _ = child.wait();
    (last, done)
}

#[tokio::test]
#[ignore = "soak test: run explicitly with --ignored"]
async fn v5c_receiver_killed_mid_write_recovers() -> TestResult {
    let size = soak_bytes();
    let dir = scratch("c");
    let file = dir.join("video.bin");
    write_random_file(&file, size, 33);
    let (providers, hash) = providers(&dir, &file, 1).await?;
    let provider = &providers[0];

    let child_key = SecretKey::generate();
    let child_id = child_key.public();
    provider.allowlist.insert(child_id);
    grant(&provider.acl, hash, [child_id]);
    let provider_addr = provider
        .addr()
        .ip_addrs()
        .next()
        .copied()
        .ok_or("provider has no address")?;
    let store_dir = dir.join("receiver");
    let env = vec![
        ("CHILD_KEY", to_hex(&child_key.to_bytes())),
        ("PROVIDER_ID", provider.id().to_string()),
        ("PROVIDER_ADDR", provider_addr.to_string()),
        ("HASH", hash.to_string()),
        ("STORE", store_dir.display().to_string()),
    ];

    let (first, _) = tokio::task::spawn_blocking({
        let env = env.clone();
        move || run_child(&env, Some(size * 3 / 10))
    })
    .await?;
    let (second, _) = tokio::task::spawn_blocking({
        let env = env.clone();
        move || run_child(&env, Some(size * 6 / 10))
    })
    .await?;
    let (last, done) = tokio::task::spawn_blocking(move || run_child(&env, None)).await?;

    // The parent reopens the store the killed children wrote to, and checks integrity.
    let store = FsStore::load(&store_dir).await?;
    let complete = is_complete(&store, hash).await?;
    let mut original = std::fs::File::open(&file)?;
    let mut matches = true;
    let mut reader = store.reader(hash);
    let mut expected = vec![0u8; BUFFER];
    let mut actual = vec![0u8; BUFFER];
    loop {
        let n = original.read(&mut expected)?;
        if n == 0 {
            break;
        }
        tokio::io::AsyncReadExt::read_exact(&mut reader, &mut actual[..n]).await?;
        if expected[..n] != actual[..n] {
            matches = false;
            break;
        }
    }
    println!(
        "V5c: {} MiB, SIGKILL at {} MiB and {} MiB, final run reached {} MiB, done={done}, complete={complete}, bytes match={matches}",
        size / MIB,
        first / MIB,
        second / MIB,
        last / MIB
    );
    store.shutdown().await?;
    assert!(
        done && complete && matches,
        "after two SIGKILLs the store must recover and hold the exact file"
    );
    Ok(())
}

/// Splits `file` into `PART_SIZE` part files in `parts_dir`, returning their paths in order.
fn split_into_parts(file: &Path, parts_dir: &Path) -> AnyResult<Vec<PathBuf>> {
    std::fs::create_dir_all(parts_dir)?;
    let mut part_paths = Vec::new();
    let mut source = std::fs::File::open(file)?;
    let mut buf = vec![0u8; usize::try_from(PART_SIZE)?];
    let mut index = 0;
    loop {
        let mut filled = 0;
        while filled < buf.len() {
            let n = source.read(&mut buf[filled..])?;
            if n == 0 {
                break;
            }
            filled += n;
        }
        if filled == 0 {
            break;
        }
        let path = parts_dir.join(format!("part-{index:05}"));
        std::fs::write(&path, &buf[..filled])?;
        part_paths.push(path);
        index += 1;
    }
    Ok(part_paths)
}

// ---------------------------------------------------------------------------------------------------------
// d: hash sequence of 32 MiB parts, fetched in parallel from 3 providers
// ---------------------------------------------------------------------------------------------------------

#[tokio::test]
#[ignore = "soak test: run explicitly with --ignored"]
async fn v5d_parts_download_in_parallel_from_three_providers() -> TestResult {
    let size = soak_bytes();
    let dir = scratch("d");
    let file = dir.join("video.bin");
    write_random_file(&file, size, 44);

    // Split the file into 32 MiB part files, referenced in place by every provider.
    let part_paths = split_into_parts(&file, &dir.join("parts"))?;

    let mut providers = Vec::new();
    let mut root = None;
    for i in 0..3 {
        let node = Node::spawn(&dir.join(format!("provider-{i}")), SecretKey::generate()).await?;
        let mut hashes = Vec::new();
        for path in &part_paths {
            hashes.push(node.import_reference(path).await?);
        }
        let seq: HashSeq = hashes.into_iter().collect();
        let options = AddBytesOptions {
            data: seq.into_inner(),
            format: BlobFormat::HashSeq,
        };
        root = Some(node.store.add_bytes_with_opts(options).await?.hash);
        providers.push(node);
    }
    let root = root.expect("root");
    let receiver = Node::spawn(&dir.join("receiver"), SecretKey::generate()).await?;
    connect(&receiver, &providers, root);
    for provider in &providers {
        // As the sidecar does when it adds a large file: the list opens its parts (TODO 5.43).
        provider.acl.add_sequence(root);
    }
    let ids: Vec<EndpointId> = providers.iter().map(Node::id).collect();

    let started = Instant::now();
    let downloader = Downloader::new(&receiver.store, receiver.router.endpoint());
    let options = DownloadOptions::new(
        GetRequest::all(root),
        Shuffled::new(ids.clone()),
        SplitStrategy::Split,
    );
    let mut progress = downloader.download_with_opts(options).stream().await?;
    let mut serving: HashMap<*const GetRequest, EndpointId> = HashMap::new();
    let mut parts_per_provider: HashMap<EndpointId, usize> = HashMap::new();
    while let Some(item) = progress.next().await {
        match item {
            DownloadProgressItem::TryProvider { id, request } => {
                serving.insert(Arc::as_ptr(&request), id);
            }
            DownloadProgressItem::PartComplete { request } => {
                if let Some(id) = serving.get(&Arc::as_ptr(&request)) {
                    *parts_per_provider.entry(*id).or_default() += 1;
                }
            }
            DownloadProgressItem::Error(e) => return Err(format!("download error: {e}").into()),
            DownloadProgressItem::DownloadError => return Err("download failed".into()),
            _ => {}
        }
    }
    let secs = started.elapsed().as_secs_f64();

    // Verify reassembly: every part, in order, matches the original file.
    let seq = HashSeq::try_from(receiver.store.get_bytes(root).await?)?;
    let mut original = std::fs::File::open(&file)?;
    let mut all_match = seq.len() == part_paths.len();
    for part in seq.iter() {
        let bytes = receiver.store.get_bytes(part).await?;
        let mut expected = vec![0u8; bytes.len()];
        original.read_exact(&mut expected)?;
        all_match &= expected == bytes.as_ref();
    }
    let distribution: Vec<usize> = ids
        .iter()
        .map(|id| parts_per_provider.get(id).copied().unwrap_or(0))
        .collect();
    println!(
        "V5d: {} MiB as {} parts of 32 MiB in {secs:.1} s ({:.0} MiB/s), parts per provider {distribution:?}, reassembly matches={all_match}, peak RSS {} MiB",
        size / MIB,
        part_paths.len(),
        mib_per_second(size, secs),
        peak_rss_mib()
    );
    assert!(
        all_match,
        "all parts must reassemble into the exact original file"
    );
    assert!(
        distribution.iter().filter(|&&n| n > 0).count() >= 2,
        "parts must come from more than one provider"
    );
    Ok(())
}

/// Grants `endpoints` one blob through a feed of its own (the ACL is feed-grouped, SPEC §11.2).
fn grant(acl: &BlobAcl, hash: Hash, endpoints: impl IntoIterator<Item = iroh::EndpointId>) {
    let feed = *hash.as_bytes();
    acl.set_feed_access(feed, endpoints);
    acl.add_blobs(feed, [hash]);
}
