// SPDX-License-Identifier: GPL-3.0-or-later
//! The running node: one iroh endpoint with the `bitbook/1`, blobs and gossip protocols, the blob store, and
//! everything the daemon configures through the sidecar API (TODO 2.2).
//!
//! Configuration rules (SPEC §10.1, invariant 7): the endpoint starts from `presets::Minimal` (no n0 DNS, no
//! n0 relays); relays are only the configured ones (`RelayMode::Custom`, which may be empty, so relays can be
//! added at runtime); address lookup is the daemon's hints, the Mainline DHT (relay URLs only) and mDNS in
//! the configured mode.

use std::collections::{BTreeSet, HashMap, HashSet};
use std::net::{Ipv4Addr, Ipv6Addr, SocketAddr};
use std::path::{Component, Path, PathBuf};
use std::str::FromStr;
use std::sync::{Arc, Mutex, PoisonError};
use std::time::Duration;

use bytes::Bytes;
use iroh::address_lookup::memory::MemoryLookup;
use iroh::dns::{DnsResolver, FallbackMode};
use iroh::endpoint::{BindOpts, Builder, presets};
use iroh::protocol::Router;
use iroh::{Endpoint, EndpointAddr, EndpointId, RelayConfig, RelayMode, RelayUrl, SecretKey};
use iroh_blobs::api::blobs::{
    AddBytesOptions, AddPathOptions, BlobStatus, ExportMode, ExportOptions, ImportMode,
};
use iroh_blobs::hashseq::HashSeq;
use iroh_blobs::store::GcConfig;
use iroh_blobs::store::fs::FsStore;
use iroh_blobs::store::fs::options::Options as StoreOptions;
use iroh_blobs::{BlobFormat, BlobsProtocol, Hash, HashAndFormat};
use iroh_gossip::Gossip;
use iroh_gossip::TopicId;
use iroh_gossip::{Event as GossipEvent, GossipSender};
use iroh_mainline_address_lookup::DhtAddressLookup;
use iroh_mdns_address_lookup::MdnsAddressLookup;
use tokio::io::{AsyncReadExt, AsyncWriteExt};
use tokio::sync::mpsc;
use tokio::task::JoinHandle;
use tokio_stream::StreamExt;
use tonic::Status;

use crate::BITBOOK_ALPN;
use crate::access::{ACCESS_DENIED_CODE, ACCESS_DENIED_REASON, Allowlist, FriendsOnlyHooks};
use crate::api::v1::{self, event::Kind};
use crate::blob_access::{BlobAcl, FeedId, spawn_blob_access};
use crate::bootstrap::Launch;
use crate::endpoint::alpns;
use crate::events::{ConnectionTracker, EventBus};
use crate::fetcher::{Fetcher, Report};
use crate::lan;
use crate::requests::{BitbookProtocol, RequestHub, StrangerLimiter};

/// The largest gossip message (SPEC §16).
pub const MAX_GOSSIP_BYTES: usize = 4096;

/// The largest `FetchBytes` result.
pub const MAX_FETCH_BYTES: u32 = 4 * 1024 * 1024;

/// The hash-sequence part size of format 1 (SPEC §6.8).
pub const PART_SIZE: u64 = 32 * 1024 * 1024;

/// How often the network monitor checks addresses and the network fingerprint.
pub const MONITOR_INTERVAL: Duration = Duration::from_secs(10);

/// How often the blob store collects untagged blobs.
pub const GC_INTERVAL: Duration = Duration::from_mins(5);

/// What the names of BitBook's own tags begin with.
const TAG_PREFIX: &str = "bb/";

/// The tag that keeps a blob in the store until `Drop` (`bb/<hash hex>`).
#[must_use]
pub fn tag_name(hash: &Hash) -> String {
    format!("{TAG_PREFIX}{}", hash.to_hex())
}

/// How patient a download is with one provider: one that moves less than this much in this time is left for the next
/// (threat model A7: a friend who accepts a download and then sends nothing, or a drip).
#[derive(Debug, Clone, Copy)]
pub struct Pace {
    /// The time.
    pub within: Duration,
    /// What a single blob must move in it.
    pub blob_bytes: u64,
    /// What each part of a large file must move in it (several are on their way at once).
    pub part_bytes: u64,
}

impl Default for Pace {
    /// 64 KiB in 30 seconds (2 KiB/s), and 16 KiB for a part.
    fn default() -> Self {
        Self {
            within: Duration::from_secs(30),
            blob_bytes: 64 * 1024,
            part_bytes: 16 * 1024,
        }
    }
}

/// What only tests change.
#[derive(Debug, Clone, Copy)]
pub struct Tuning {
    /// How often the blob store collects untagged blobs.
    pub gc_interval: Duration,
    /// How patient downloads are.
    pub pace: Pace,
}

impl Default for Tuning {
    fn default() -> Self {
        Self {
            gc_interval: GC_INTERVAL,
            pace: Pace::default(),
        }
    }
}

/// The parsed `StartRequest`.
#[derive(Debug, Clone, Default)]
pub struct StartConfig {
    /// Relays.
    pub relays: Vec<RelayUrl>,
    /// Mainline DHT lookup.
    pub dht: bool,
    /// Publish our DHT record (relay URL only).
    pub dht_publish: bool,
    /// Fall back to the public Mainline bootstrap servers.
    pub dht_public_bootstrap: bool,
    /// Friends' DHT nodes.
    pub dht_bootstrap: Vec<SocketAddr>,
    /// The mDNS mode.
    pub mdns: v1::MdnsMode,
    /// Trusted network fingerprints.
    pub mdns_trusted: HashSet<String>,
    /// Bind addresses (empty: iroh's defaults).
    pub bind_addrs: Vec<SocketAddr>,
    /// The port to listen on if it's free (0: any).
    pub preferred_port: u16,
}

impl StartConfig {
    /// Parses and checks a `StartRequest`.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed relay URL, socket address or fingerprint.
    pub fn parse(request: &v1::StartRequest) -> Result<Self, Status> {
        Ok(Self {
            relays: parse_relays(&request.relays)?,
            dht: request.dht,
            dht_publish: request.dht_publish,
            dht_public_bootstrap: request.dht_public_bootstrap,
            dht_bootstrap: parse_addrs(&request.dht_bootstrap)?,
            mdns: v1::MdnsMode::try_from(request.mdns).unwrap_or(v1::MdnsMode::Trusted),
            mdns_trusted: parse_fingerprints(&request.mdns_trusted)?,
            bind_addrs: parse_addrs(&request.bind_addrs)?,
            preferred_port: u16::try_from(request.preferred_port)
                .map_err(|_| Status::invalid_argument("preferred_port isn't a port"))?,
        })
    }
}

#[derive(Debug)]
struct MdnsState {
    mode: v1::MdnsMode,
    trusted: HashSet<String>,
    fingerprint: Option<String>,
    /// `None` while no mDNS service runs, else whether it announces.
    running: Option<bool>,
}

impl MdnsState {
    /// The wanted mDNS service: `None` for none, else whether it announces (SPEC §10.1).
    fn wanted(&self) -> Option<bool> {
        match self.mode {
            v1::MdnsMode::Off => None,
            v1::MdnsMode::Always => Some(true),
            v1::MdnsMode::Trusted | v1::MdnsMode::Unspecified => Some(
                self.fingerprint
                    .as_ref()
                    .is_some_and(|f| self.trusted.contains(f)),
            ),
        }
    }
}

#[derive(Debug)]
struct Topic {
    sender: GossipSender,
    task: JoinHandle<()>,
}

/// Where downloads may go.
#[derive(Debug, Clone)]
struct Places {
    staging_dir: PathBuf,
    folder_root: PathBuf,
}

/// The running node.
#[derive(Debug)]
pub struct Node {
    endpoint: Endpoint,
    router: Router,
    store: FsStore,
    gossip: Gossip,
    fetcher: Fetcher,
    peers: Allowlist,
    own: Allowlist,
    acl: BlobAcl,
    hints: MemoryLookup,
    dht: Option<DhtAddressLookup>,
    /// The DHT node's UDP port (IPv4, all interfaces), if the DHT runs: friends bootstrap from it (SPEC §10.3 `dht`, E10).
    dht_port: Option<u16>,
    mdns: Mutex<MdnsState>,
    relays: tokio::sync::Mutex<BTreeSet<RelayUrl>>,
    external: tokio::sync::Mutex<BTreeSet<SocketAddr>>,
    topics: Mutex<HashMap<[u8; 32], Topic>>,
    hub: Arc<RequestHub>,
    events: EventBus,
    tracker: ConnectionTracker,
    places: Places,
    monitor: Mutex<Option<JoinHandle<()>>>,
}

/// Binds the endpoint: at the preferred port if it's free, so friends find this device where it was before it restarted
/// (TODO 5.34), else at any. A port can be taken for an instant (every name lookup borrows one, and the program that ran
/// before may still be closing), so it's tried again within a second before friends' memory of it is given up.
async fn bind(builder: impl Fn() -> Builder, config: &StartConfig) -> Result<Endpoint, Status> {
    let mut last = None;
    let mut tries = vec![(0, Duration::ZERO)];
    if config.preferred_port != 0 {
        tries.splice(
            0..0,
            [0, 250, 500].map(|wait| (config.preferred_port, Duration::from_millis(wait))),
        );
    }
    for (port, wait) in tries {
        tokio::time::sleep(wait).await;
        let mut builder = builder().clear_ip_transports();
        for (addr, required) in listen_on(&config.bind_addrs, port) {
            builder = builder
                .bind_addr_with_opts(addr, BindOpts::default().set_is_required(required))
                .map_err(|e| Status::invalid_argument(format!("bind address: {e}")))?;
        }
        match builder.bind().await {
            Ok(endpoint) => return Ok(endpoint),
            Err(e) => last = Some(e),
        }
    }
    Err(Status::internal(format!(
        "binding the endpoint failed: {}",
        last.map(|e| e.to_string()).unwrap_or_default()
    )))
}

/// The addresses to listen on and whether each one must work: those configured, else every interface as iroh does by
/// itself (IPv6 only where the system has it). `port` goes to those without a port of their own.
fn listen_on(configured: &[SocketAddr], port: u16) -> Vec<(SocketAddr, bool)> {
    let addrs = if configured.is_empty() {
        vec![
            (SocketAddr::from((Ipv4Addr::UNSPECIFIED, 0)), true),
            (SocketAddr::from((Ipv6Addr::UNSPECIFIED, 0)), false),
        ]
    } else {
        configured.iter().map(|addr| (*addr, true)).collect()
    };
    addrs
        .into_iter()
        .map(|(mut addr, required)| {
            if addr.port() == 0 {
                addr.set_port(port);
            }
            (addr, required)
        })
        .collect()
}

impl Node {
    /// Binds the endpoint and starts every protocol.
    ///
    /// # Errors
    ///
    /// `INTERNAL` if the store can't be opened or the endpoint can't bind.
    pub async fn start(
        launch: &Launch,
        config: StartConfig,
        events: EventBus,
        hub: Arc<RequestHub>,
    ) -> Result<Arc<Self>, Status> {
        Self::start_with(launch, config, events, hub, Tuning::default()).await
    }

    /// As [`Self::start`], with other timings (for tests).
    ///
    /// # Errors
    ///
    /// As [`Self::start`].
    pub async fn start_with(
        launch: &Launch,
        config: StartConfig,
        events: EventBus,
        hub: Arc<RequestHub>,
        tuning: Tuning,
    ) -> Result<Arc<Self>, Status> {
        let peers = Allowlist::new();
        let own = Allowlist::new();
        let acl = BlobAcl::new(own.clone());
        let tracker = ConnectionTracker::new(events.clone());

        let builder = || {
            Endpoint::builder(presets::Minimal)
                .secret_key(launch.secret_key.clone())
                .alpns(alpns())
                .relay_mode(RelayMode::custom(config.relays.iter().cloned()))
                .dns_resolver(system_dns())
                .hooks(FriendsOnlyHooks::new(peers.clone()).with_tracker(tracker.clone()))
                .tell_addresses_to({
                    // Before the hook could refuse anyone: only friends and own devices learn where this one is.
                    let peers = peers.clone();
                    move |remote| peers.contains(remote)
                })
        };
        let endpoint = bind(builder, &config).await?;

        let (dht, dht_port) = if config.dht {
            let (lookup, port) = build_dht(&launch.secret_key, &config)
                .map_err(|e| Status::internal(format!("DHT lookup: {e}")))?;
            (Some(lookup), Some(port))
        } else {
            (None, None)
        };
        let hints = MemoryLookup::new();

        tokio::fs::create_dir_all(&launch.store_dir)
            .await
            .map_err(|e| Status::internal(format!("store directory: {e}")))?;
        let mut options = StoreOptions::new(&launch.store_dir);
        options.gc = Some(GcConfig {
            interval: tuning.gc_interval,
            add_protected: None,
        });
        let store = FsStore::load_with_opts(launch.store_dir.join("blobs.db"), options)
            .await
            .map_err(|e| Status::internal(format!("opening the blob store failed: {e}")))?;
        let blobs = BlobsProtocol::new(&store, Some(spawn_blob_access(peers.clone(), acl.clone())));
        let gossip = Gossip::builder().spawn(endpoint.clone());
        let requests = BitbookProtocol::new(
            Arc::clone(&hub),
            peers.clone(),
            Arc::new(StrangerLimiter::default()),
        );
        let router = Router::builder(endpoint.clone())
            .accept(BITBOOK_ALPN, requests)
            .accept(iroh_blobs::ALPN, blobs)
            .accept(iroh_gossip::ALPN, gossip.clone())
            .spawn();
        let fetcher = Fetcher::new(&store, &endpoint, tuning.pace);

        let node = Arc::new(Self {
            endpoint,
            router,
            store,
            gossip,
            fetcher,
            peers,
            own,
            acl,
            hints,
            dht,
            dht_port,
            mdns: Mutex::new(MdnsState {
                mode: config.mdns,
                trusted: config.mdns_trusted,
                fingerprint: lan::current(),
                running: None,
            }),
            relays: tokio::sync::Mutex::new(config.relays.into_iter().collect()),
            external: tokio::sync::Mutex::default(),
            topics: Mutex::default(),
            hub,
            events,
            tracker,
            places: Places {
                staging_dir: launch.staging_dir.clone(),
                folder_root: launch.folder_root.clone(),
            },
            monitor: Mutex::default(),
        });
        node.apply_lookups(true)?;
        let monitor = tokio::spawn(monitor(Arc::downgrade(&node)));
        *node.monitor.lock().unwrap_or_else(PoisonError::into_inner) = Some(monitor);
        Ok(node)
    }

    /// The endpoint ID.
    #[must_use]
    pub fn id(&self) -> EndpointId {
        self.endpoint.id()
    }

    /// The endpoint, for tests.
    #[must_use]
    pub fn endpoint(&self) -> &Endpoint {
        &self.endpoint
    }

    /// The `bitbook/1` hub.
    #[must_use]
    pub fn hub(&self) -> &Arc<RequestHub> {
        &self.hub
    }

    /// Current addresses.
    #[must_use]
    pub fn addresses(&self) -> v1::Addresses {
        let mut addresses = addresses_of(&self.endpoint.addr(), self.dht_port);
        let sockets = self.endpoint.bound_sockets();
        addresses.port = sockets
            .iter()
            .find(|s| s.is_ipv4())
            .or_else(|| sockets.first())
            .map(|s| u32::from(s.port()))
            .unwrap_or_default();
        addresses
    }

    /// Stops everything: topics, the monitor, then the router (which also shuts the store down, V5).
    pub async fn shutdown(&self) {
        if let Some(monitor) = self.monitor.lock().unwrap_or_else(PoisonError::into_inner).take() {
            monitor.abort();
        }
        for (_, topic) in self.topics.lock().unwrap_or_else(PoisonError::into_inner).drain() {
            topic.task.abort();
        }
        let _ = self.router.shutdown().await;
    }

    // ---- Peers and access ----

    /// Replaces the peer list, and closes open connections of endpoints that are no longer peers.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed endpoint ID or kind.
    pub fn set_peers(&self, peers: &[v1::Peer]) -> Result<(), Status> {
        let mut all = HashSet::new();
        let mut own = HashSet::new();
        for peer in peers {
            let id = endpoint_id(&peer.endpoint_id)?;
            match v1::PeerKind::try_from(peer.kind) {
                Ok(v1::PeerKind::OwnDevice) => {
                    own.insert(id);
                }
                Ok(v1::PeerKind::Peer) => {}
                _ => return Err(Status::invalid_argument("a peer needs a kind")),
            }
            all.insert(id);
        }
        self.own.replace(own);
        self.peers.replace(all.iter().copied());
        for connected in self.tracker.connected() {
            if !all.contains(&connected) {
                self.tracker
                    .disconnect(&connected, ACCESS_DENIED_CODE, ACCESS_DENIED_REASON);
            }
        }
        Ok(())
    }

    /// Replaces who may read a feed's blobs.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed ID.
    pub fn set_feed_access(&self, feed: &[u8], endpoints: &[Vec<u8>]) -> Result<(), Status> {
        let feed = key32(feed, "feed_id")?;
        let readers = endpoints
            .iter()
            .map(|e| endpoint_id(e))
            .collect::<Result<Vec<_>, _>>()?;
        self.acl.set_feed_access(feed, readers);
        Ok(())
    }

    /// Adds and removes a feed's blobs.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed ID or hash.
    pub fn update_feed_blobs(&self, feed: &[u8], add: &[Vec<u8>], remove: &[Vec<u8>]) -> Result<(), Status> {
        let feed: FeedId = key32(feed, "feed_id")?;
        let add = add.iter().map(|h| hash(h)).collect::<Result<Vec<_>, _>>()?;
        let remove = remove.iter().map(|h| hash(h)).collect::<Result<Vec<_>, _>>()?;
        self.acl.add_blobs(feed, add);
        self.acl.remove_blobs(feed, remove);
        Ok(())
    }

    /// Records where a peer may be reached. Addresses and a relay that can't be used are left out: they're what the
    /// friend wrote, and the rest still counts.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed ID.
    pub fn add_address_hints(&self, id: &[u8], direct: &[String], relay: &str) -> Result<(), Status> {
        let addr = endpoint_addr(endpoint_id(id)?, direct, relay);
        self.hints.add_endpoint_info(addr);
        Ok(())
    }

    /// Replaces the relay set. Relays that can't be used are left out: most of the list is what friends named, and one
    /// of them mustn't take everyone's relays away.
    pub async fn set_relays(&self, relays: &[String]) {
        let wanted: BTreeSet<RelayUrl> = relays.iter().filter_map(|r| parse_relay(r).ok()).collect();
        let mut current = self.relays.lock().await;
        for removed in current.difference(&wanted) {
            self.endpoint.remove_relay(removed).await;
        }
        for added in wanted.difference(&current) {
            self.endpoint
                .insert_relay(added.clone(), Arc::new(RelayConfig::from(added.clone())))
                .await;
        }
        *current = wanted;
    }

    /// Replaces the external addresses this endpoint advertises besides its own (SPEC 1.3 §9.5: where friends see it).
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for more than 16 addresses or one that isn't `ip:port`.
    pub async fn set_external_addresses(&self, addresses: &[String]) -> Result<(), Status> {
        if addresses.len() > 16 {
            return Err(Status::invalid_argument("at most 16 external addresses"));
        }
        let wanted = addresses
            .iter()
            .map(|a| {
                a.parse::<SocketAddr>()
                    .map_err(|e| Status::invalid_argument(format!("external address {a}: {e}")))
            })
            .collect::<Result<BTreeSet<_>, _>>()?;
        let mut current = self.external.lock().await;
        for removed in current.difference(&wanted) {
            self.endpoint.remove_external_addr(removed).await;
        }
        for added in wanted.difference(&current) {
            self.endpoint.add_external_addr(*added).await;
        }
        *current = wanted;
        Ok(())
    }

    /// Changes the mDNS mode and trusted networks, effective at once.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed fingerprint.
    pub fn set_mdns(&self, mode: i32, trusted: &[String]) -> Result<(), Status> {
        let trusted = parse_fingerprints(trusted)?;
        {
            let mut mdns = self.mdns.lock().unwrap_or_else(PoisonError::into_inner);
            mdns.mode = v1::MdnsMode::try_from(mode).unwrap_or(v1::MdnsMode::Trusted);
            mdns.trusted = trusted;
        }
        self.apply_lookups(false)
    }

    /// The open connections.
    #[must_use]
    pub fn connections(&self) -> Vec<v1::Connection> {
        self.tracker.connections()
    }

    /// Rebuilds the address-lookup services when the wanted mDNS service changed (or always with `force`).
    /// iroh 1.2 can only clear them all, so the hints and DHT lookups are re-added; they keep their state.
    fn apply_lookups(&self, force: bool) -> Result<(), Status> {
        let mut mdns = self.mdns.lock().unwrap_or_else(PoisonError::into_inner);
        let wanted = mdns.wanted();
        if !force && wanted == mdns.running {
            return Ok(());
        }
        let services = self
            .endpoint
            .address_lookup()
            .map_err(|e| Status::internal(e.to_string()))?;
        services.clear();
        services.add(self.hints.clone());
        if let Some(dht) = &self.dht {
            services.add(dht.clone());
        }
        if let Some(advertise) = wanted {
            let lookup = MdnsAddressLookup::builder()
                .advertise(advertise)
                .build(self.endpoint.id())
                .map_err(|e| Status::internal(format!("mDNS: {e}")))?;
            services.add(lookup);
        }
        mdns.running = wanted;
        Ok(())
    }

    /// The network monitor's step: reports address and network changes, and switches mDNS announcing.
    fn check_network(&self, last_addresses: &mut v1::Addresses) {
        let addresses = self.addresses();
        if &addresses != last_addresses {
            *last_addresses = addresses.clone();
            self.events.publish(Kind::AddressesChanged(v1::AddressesChanged {
                addresses: Some(addresses),
            }));
        }
        let fingerprint = lan::current();
        let changed = {
            let mut mdns = self.mdns.lock().unwrap_or_else(PoisonError::into_inner);
            let changed = mdns.fingerprint != fingerprint;
            mdns.fingerprint.clone_from(&fingerprint);
            changed
        };
        if changed {
            let _ = self.apply_lookups(false);
            let announcing = self.mdns.lock().unwrap_or_else(PoisonError::into_inner).running == Some(true);
            self.events.publish(Kind::NetworkChanged(v1::NetworkChanged {
                fingerprint: fingerprint.unwrap_or_default(),
                mdns_announcing: announcing,
            }));
        }
    }

    // ---- Blobs ----

    /// Imports a file from the folder by reference.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a path outside the folder or not a regular file, `INTERNAL` for store errors.
    pub async fn add_file(&self, path: &str, feed: &[u8]) -> Result<v1::AddedBlob, Status> {
        let path = self.file_in_folder(path).await?;
        let size = tokio::fs::metadata(&path)
            .await
            .map_err(|e| Status::invalid_argument(e.to_string()))?
            .len();
        let options = AddPathOptions {
            path,
            format: BlobFormat::Raw,
            mode: ImportMode::TryReference,
        };
        let temp = self
            .store
            .add_path_with_opts(options)
            .temp_tag()
            .await
            .map_err(internal)?;
        let hash = temp.hash();
        self.keep(HashAndFormat::raw(hash)).await?;
        drop(temp);
        self.grant_to_feed(feed, hash)?;
        Ok(v1::AddedBlob {
            hash: hash.as_bytes().to_vec(),
            format: v1::BlobFormat::Raw.into(),
            size,
            file_hash: hash.as_bytes().to_vec(),
        })
    }

    /// Imports a large file as a hash sequence of copied parts (V7: parts can't reference byte ranges).
    ///
    /// # Errors
    ///
    /// As [`Self::add_file`], and `INVALID_ARGUMENT` for a part size other than 32 MiB.
    pub async fn add_chunked(
        &self,
        path: &str,
        feed: &[u8],
        part_size: u64,
    ) -> Result<v1::AddedBlob, Status> {
        if part_size != PART_SIZE {
            return Err(Status::invalid_argument("format 1 uses 32 MiB parts (SPEC §6.8)"));
        }
        let path = self.file_in_folder(path).await?;
        let mut file = tokio::fs::File::open(&path)
            .await
            .map_err(|e| Status::invalid_argument(e.to_string()))?;
        let mut whole = blake3::Hasher::new();
        let mut parts = Vec::new();
        let mut temps = Vec::new();
        let mut size = 0u64;
        let mut buffer = vec![0u8; usize::try_from(PART_SIZE).unwrap_or(usize::MAX)];
        loop {
            let filled = read_full(&mut file, &mut buffer).await?;
            if filled == 0 {
                break;
            }
            whole.update(&buffer[..filled]);
            size += filled as u64;
            let options = AddBytesOptions {
                data: Bytes::copy_from_slice(&buffer[..filled]),
                format: BlobFormat::Raw,
            };
            let temp = self
                .store
                .add_bytes_with_opts(options)
                .temp_tag()
                .await
                .map_err(internal)?;
            parts.push(temp.hash());
            temps.push(temp);
        }
        let sequence: HashSeq = parts.into_iter().collect();
        let options = AddBytesOptions {
            data: sequence.into_inner(),
            format: BlobFormat::HashSeq,
        };
        let root_temp = self
            .store
            .add_bytes_with_opts(options)
            .temp_tag()
            .await
            .map_err(internal)?;
        let root = root_temp.hash();
        // A hash-sequence tag protects the root and every part.
        self.keep(HashAndFormat::hash_seq(root)).await?;
        drop(temps);
        drop(root_temp);
        self.acl.add_sequence(root);
        self.grant_to_feed(feed, root)?;
        Ok(v1::AddedBlob {
            hash: root.as_bytes().to_vec(),
            format: v1::BlobFormat::HashSeq.into(),
            size,
            file_hash: whole.finalize().as_bytes().to_vec(),
        })
    }

    /// Downloads and places a blob, reporting progress on `progress`.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for bad arguments or destinations, `ALREADY_EXISTS` if the destination exists,
    /// `RESOURCE_EXHAUSTED` when more than the expected size arrives, `NOT_FOUND` when no provider had it.
    pub async fn fetch(
        &self,
        request: v1::FetchRequest,
        progress: &mpsc::Sender<Result<v1::FetchProgress, Status>>,
    ) -> Result<v1::FetchDone, Status> {
        let root = hash(&request.hash)?;
        let providers = request
            .providers
            .iter()
            .map(|p| endpoint_id(p))
            .collect::<Result<Vec<_>, _>>()?;
        if providers.is_empty() {
            return Err(Status::invalid_argument("a fetch needs at least one provider"));
        }
        let format = v1::BlobFormat::try_from(request.format).unwrap_or(v1::BlobFormat::Unspecified);
        let destination = match (format, &request.destination) {
            (v1::BlobFormat::Raw, Some(v1::fetch_request::Destination::FolderPath(path))) => {
                self.new_file_in_folder(path).await?
            }
            (v1::BlobFormat::HashSeq, Some(v1::fetch_request::Destination::StagingName(name))) => {
                self.new_file_in_staging(name).await?
            }
            _ => {
                return Err(Status::invalid_argument(
                    "a raw blob goes to folder_path, a hash sequence to staging_name",
                ));
            }
        };
        let limit = request.expected_size;
        let report = Report::new(progress.clone(), limit);
        let size = if format == v1::BlobFormat::Raw {
            let held = self.fetcher.blob(root, &providers, limit, Some(&report)).await?;
            self.keep(HashAndFormat::raw(root)).await?;
            held.tagged();
            let size = complete_size(&self.store, root).await?;
            check_limit(size, limit)?;
            let options = ExportOptions {
                hash: root,
                mode: ExportMode::TryReference,
                target: destination.clone(),
            };
            self.store.export_with_opts(options).await.map_err(internal)?;
            size
        } else {
            let (held, sequence) = self
                .fetcher
                .sequence(root, &providers, limit, request.split, &report)
                .await?;
            self.keep(HashAndFormat::hash_seq(root)).await?;
            held.tagged();
            self.reassemble(&sequence, &destination, limit).await?
        };
        Ok(v1::FetchDone {
            path: destination.to_string_lossy().into_owned(),
            size,
        })
    }

    /// Downloads a small blob and returns its bytes; it stays in the store, tagged.
    ///
    /// # Errors
    ///
    /// As [`Self::fetch`].
    pub async fn fetch_bytes(&self, request: &v1::FetchBytesRequest) -> Result<Vec<u8>, Status> {
        let root = hash(&request.hash)?;
        if request.limit == 0 || request.limit > MAX_FETCH_BYTES {
            return Err(Status::invalid_argument("limit is 1 to 4194304 bytes"));
        }
        let providers = request
            .providers
            .iter()
            .map(|p| endpoint_id(p))
            .collect::<Result<Vec<_>, _>>()?;
        if providers.is_empty() {
            return Err(Status::invalid_argument("a fetch needs at least one provider"));
        }
        let limit = u64::from(request.limit);
        let held = self.fetcher.blob(root, &providers, limit, None).await?;
        let size = complete_size(&self.store, root).await?;
        check_limit(size, limit)?;
        self.keep(HashAndFormat::raw(root)).await?;
        held.tagged();
        Ok(self.store.get_bytes(root).await.map_err(internal)?.to_vec())
    }

    /// Stops keeping and serving blobs.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed hash, `INTERNAL` for store errors.
    pub async fn drop_blobs(&self, hashes: &[Vec<u8>]) -> Result<(), Status> {
        let hashes = hashes.iter().map(|h| hash(h)).collect::<Result<Vec<_>, _>>()?;
        self.acl.forget_blobs(hashes.iter().copied());
        for hash in hashes {
            self.store
                .tags()
                .delete(tag_name(&hash))
                .await
                .map_err(internal)?;
        }
        Ok(())
    }

    /// The blobs kept until `Drop`: every one added or fetched, a hash sequence by its root.
    ///
    /// # Errors
    ///
    /// `INTERNAL` for store errors.
    pub async fn list_blobs(&self) -> Result<Vec<Hash>, Status> {
        let mut tags = self
            .store
            .tags()
            .list_prefix(TAG_PREFIX)
            .await
            .map_err(internal)?;
        let mut kept = Vec::new();
        while let Some(tag) = tags.next().await {
            kept.push(tag.map_err(internal)?.hash);
        }
        Ok(kept)
    }

    /// Tags a blob so it stays until `Drop`, and commits the store before returning: the store batches its
    /// database writes, so without the sync a crash right after a reported success would lose the blob's record
    /// (found by the daemon's kill-and-restart test, TODO 2.3).
    async fn keep(&self, value: HashAndFormat) -> Result<(), Status> {
        self.store
            .tags()
            .set(tag_name(&value.hash), value)
            .await
            .map_err(internal)?;
        self.store.sync_db().await.map_err(internal)
    }

    fn grant_to_feed(&self, feed: &[u8], hash: Hash) -> Result<(), Status> {
        if !feed.is_empty() {
            self.acl.add_blobs(key32(feed, "feed_id")?, [hash]);
        }
        Ok(())
    }

    /// Puts a downloaded hash sequence together as one new file, once every part is there.
    async fn reassemble(&self, sequence: &HashSeq, target: &Path, limit: u64) -> Result<u64, Status> {
        let mut size = 0u64;
        for part in sequence.iter() {
            size += complete_size(&self.store, part).await?;
            check_limit(size, limit)?;
        }

        let mut file = tokio::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(target)
            .await
            .map_err(|e| Status::already_exists(e.to_string()))?;
        for part in sequence.iter() {
            let bytes = self.store.get_bytes(part).await.map_err(internal)?;
            file.write_all(&bytes).await.map_err(internal)?;
        }
        file.sync_all().await.map_err(internal)?;
        Ok(size)
    }

    // ---- Paths: the sidecar reads only inside the folder, and writes only new files ----

    async fn file_in_folder(&self, path: &str) -> Result<PathBuf, Status> {
        let path = PathBuf::from(path);
        if !path.is_absolute() {
            return Err(Status::invalid_argument("the path must be absolute"));
        }
        let metadata = tokio::fs::symlink_metadata(&path)
            .await
            .map_err(|e| Status::invalid_argument(e.to_string()))?;
        if !metadata.is_file() {
            return Err(Status::invalid_argument(
                "not a regular file (symbolic links are never followed)",
            ));
        }
        let canonical = tokio::fs::canonicalize(&path).await.map_err(internal)?;
        let root = tokio::fs::canonicalize(&self.places.folder_root)
            .await
            .map_err(internal)?;
        if canonical.starts_with(&root) {
            Ok(canonical)
        } else {
            Err(Status::invalid_argument("the path is outside the BitBook folder"))
        }
    }

    async fn new_file_in_folder(&self, path: &str) -> Result<PathBuf, Status> {
        let path = PathBuf::from(path);
        let (Some(parent), Some(name)) = (path.parent(), path.file_name()) else {
            return Err(Status::invalid_argument(
                "folder_path needs a directory and a file name",
            ));
        };
        if !path.is_absolute()
            || path
                .components()
                .any(|c| matches!(c, Component::ParentDir | Component::CurDir))
        {
            return Err(Status::invalid_argument(
                "folder_path must be absolute and normalized",
            ));
        }
        let parent = tokio::fs::canonicalize(parent)
            .await
            .map_err(|e| Status::invalid_argument(format!("folder_path's directory: {e}")))?;
        let root = tokio::fs::canonicalize(&self.places.folder_root)
            .await
            .map_err(internal)?;
        if !parent.starts_with(&root) {
            return Err(Status::invalid_argument(
                "folder_path is outside the BitBook folder",
            ));
        }
        let target = parent.join(name);
        must_not_exist(&target).await?;
        Ok(target)
    }

    async fn new_file_in_staging(&self, name: &str) -> Result<PathBuf, Status> {
        let relative = Path::new(name);
        if name.is_empty() || !relative.components().all(|c| matches!(c, Component::Normal(_))) {
            return Err(Status::invalid_argument(
                "staging_name must be a plain relative path",
            ));
        }
        let target = self.places.staging_dir.join(relative);
        if let Some(parent) = target.parent() {
            tokio::fs::create_dir_all(parent).await.map_err(internal)?;
        }
        must_not_exist(&target).await?;
        Ok(target)
    }

    // ---- bitbook/1 ----

    /// Sends one `bitbook/1` message and returns the reply.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for bad arguments, `UNAVAILABLE` if connecting fails, `DEADLINE_EXCEEDED` on timeout.
    pub async fn request(&self, request: &v1::OutgoingRequest) -> Result<(Vec<u8>, String), Status> {
        let id = endpoint_id(&request.endpoint_id)?;
        let addr = endpoint_addr(id, &request.direct, &request.relay);
        let timeout = if request.timeout_ms == 0 {
            Duration::from_secs(30)
        } else {
            Duration::from_millis(u64::from(request.timeout_ms))
        };
        crate::requests::request(&self.endpoint, addr, &request.message, timeout)
            .await
            .map_err(|e| match e {
                crate::requests::RequestError::Connect(e) | crate::requests::RequestError::Stream(e) => {
                    Status::unavailable(e)
                }
                crate::requests::RequestError::Timeout => Status::deadline_exceeded("the exchange timed out"),
            })
    }

    // ---- Gossip ----

    /// Joins a topic (or adds bootstrap peers to a joined one).
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for malformed IDs, `INTERNAL` for gossip errors.
    pub async fn join_topic(&self, topic: &[u8], bootstrap: &[Vec<u8>]) -> Result<(), Status> {
        let topic = key32(topic, "topic_id")?;
        let peers = bootstrap
            .iter()
            .map(|p| endpoint_id(p))
            .collect::<Result<Vec<_>, _>>()?;
        let existing = self
            .topics
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .get(&topic)
            .map(|t| t.sender.clone());
        if let Some(sender) = existing {
            return sender.join_peers(peers).await.map_err(internal);
        }
        let subscription = self
            .gossip
            .subscribe(TopicId::from_bytes(topic), peers)
            .await
            .map_err(internal)?;
        let (sender, mut receiver) = subscription.split();
        let events = self.events.clone();
        let task = tokio::spawn(async move {
            while let Some(event) = receiver.next().await {
                let kind = match event {
                    Ok(GossipEvent::Received(message)) => Kind::GossipReceived(v1::GossipReceived {
                        topic_id: topic.to_vec(),
                        delivered_by: message.delivered_from.as_bytes().to_vec(),
                        message: message.content.to_vec(),
                    }),
                    Ok(GossipEvent::NeighborUp(id)) => Kind::GossipNeighbor(v1::GossipNeighbor {
                        topic_id: topic.to_vec(),
                        endpoint_id: id.as_bytes().to_vec(),
                        up: true,
                    }),
                    Ok(GossipEvent::NeighborDown(id)) => Kind::GossipNeighbor(v1::GossipNeighbor {
                        topic_id: topic.to_vec(),
                        endpoint_id: id.as_bytes().to_vec(),
                        up: false,
                    }),
                    // A lagging receiver missed messages; anti-entropy catches up (SPEC §9.4). Later versions may add events.
                    Ok(_) => continue,
                    Err(_) => break,
                };
                events.publish(kind);
            }
        });
        let previous = self
            .topics
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .insert(topic, Topic { sender, task });
        if let Some(previous) = previous {
            previous.task.abort();
        }
        Ok(())
    }

    /// Leaves a topic.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed ID.
    pub fn leave_topic(&self, topic: &[u8]) -> Result<(), Status> {
        let topic = key32(topic, "topic_id")?;
        if let Some(topic) = self
            .topics
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .remove(&topic)
        {
            topic.task.abort();
        }
        Ok(())
    }

    /// Broadcasts to a joined topic.
    ///
    /// # Errors
    ///
    /// `INVALID_ARGUMENT` for a malformed ID or a message over 4 KiB, `FAILED_PRECONDITION` if not joined.
    pub async fn broadcast(&self, topic: &[u8], message: &[u8]) -> Result<(), Status> {
        let topic = key32(topic, "topic_id")?;
        if message.len() > MAX_GOSSIP_BYTES {
            return Err(Status::invalid_argument(
                "a gossip message is at most 4 KiB (SPEC §16)",
            ));
        }
        let sender = self
            .topics
            .lock()
            .unwrap_or_else(PoisonError::into_inner)
            .get(&topic)
            .map(|t| t.sender.clone())
            .ok_or_else(|| Status::failed_precondition("the topic isn't joined"))?;
        sender
            .broadcast(Bytes::copy_from_slice(message))
            .await
            .map_err(internal)
    }
}

/// Reports address and network changes until the node is dropped.
async fn monitor(node: std::sync::Weak<Node>) {
    let mut last = node.upgrade().map(|n| n.addresses()).unwrap_or_default();
    loop {
        tokio::time::sleep(MONITOR_INTERVAL).await;
        let Some(node) = node.upgrade() else { return };
        node.check_network(&mut last);
    }
}

/// Looks relay names up with this computer's own name servers only: iroh's default asks public ones as well when those
/// are slow, and they'd learn which relay a circle uses (root invariant 7).
fn system_dns() -> DnsResolver {
    DnsResolver::builder()
        .with_system_defaults()
        .with_fallback_mode(FallbackMode::Never)
        .build()
}

/// Builds the DHT lookup on a port chosen here, so it can be told to friends (SPEC §10.3 `dht`, E10).
fn build_dht(secret_key: &SecretKey, config: &StartConfig) -> Result<(DhtAddressLookup, u16), String> {
    let port = free_udp_port().map_err(|e| format!("no UDP port for the DHT: {e}"))?;
    let mut dht = n0_mainline::Dht::builder();
    dht.port(port);
    let friends: Vec<String> = config.dht_bootstrap.iter().map(ToString::to_string).collect();
    if config.dht_public_bootstrap {
        // The public servers stay as the fallback (they learn our IP address: THREAT_MODEL A5, TODO D6).
        if !friends.is_empty() {
            dht.extra_bootstrap(&friends);
        }
    } else if friends.is_empty() {
        dht.no_bootstrap();
    } else {
        dht.bootstrap(&friends);
    }
    let mut builder = DhtAddressLookup::builder()
        .secret_key(secret_key.clone())
        .dht_builder(dht);
    if !config.dht_publish {
        builder = builder.no_publish();
    }
    // The default address filter is relay_only: the DHT never sees an IP address (SPEC §10.1).
    builder
        .build()
        .map(|lookup| (lookup, port))
        .map_err(|e| e.to_string())
}

/// A UDP port free right now (the operating system picks it; the socket is closed again for the DHT to bind).
fn free_udp_port() -> std::io::Result<u16> {
    let socket = std::net::UdpSocket::bind((std::net::Ipv4Addr::UNSPECIFIED, 0))?;
    Ok(socket.local_addr()?.port())
}

fn addresses_of(addr: &EndpointAddr, dht_port: Option<u16>) -> v1::Addresses {
    let mut direct: Vec<String> = addr.ip_addrs().map(ToString::to_string).collect();
    direct.sort();
    v1::Addresses {
        direct,
        relay: addr
            .relay_urls()
            .next()
            .map(ToString::to_string)
            .unwrap_or_default(),
        dht_port: dht_port.map(u32::from).unwrap_or_default(),
        ..Default::default()
    }
}

async fn complete_size(store: &FsStore, hash: Hash) -> Result<u64, Status> {
    match store.status(hash).await.map_err(internal)? {
        BlobStatus::Complete { size } => Ok(size),
        _ => Err(Status::not_found("the download didn't complete")),
    }
}

fn check_limit(size: u64, limit: u64) -> Result<(), Status> {
    if size > limit {
        Err(Status::resource_exhausted("the blob is larger than expected"))
    } else {
        Ok(())
    }
}

async fn must_not_exist(target: &Path) -> Result<(), Status> {
    match tokio::fs::symlink_metadata(target).await {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(()),
        Ok(_) => Err(Status::already_exists(
            "the destination exists: the sidecar never overwrites",
        )),
        Err(e) => Err(internal(e)),
    }
}

async fn read_full(file: &mut tokio::fs::File, buffer: &mut [u8]) -> Result<usize, Status> {
    let mut filled = 0;
    while filled < buffer.len() {
        let n = file.read(&mut buffer[filled..]).await.map_err(internal)?;
        if n == 0 {
            break;
        }
        filled += n;
    }
    Ok(filled)
}

fn internal(error: impl std::fmt::Display) -> Status {
    Status::internal(error.to_string())
}

/// A 32-byte field.
///
/// # Errors
///
/// `INVALID_ARGUMENT` for another length.
pub fn key32(bytes: &[u8], name: &str) -> Result<[u8; 32], Status> {
    bytes
        .try_into()
        .map_err(|_| Status::invalid_argument(format!("{name} must be 32 bytes")))
}

/// An endpoint ID field (a valid Ed25519 public key).
///
/// # Errors
///
/// `INVALID_ARGUMENT` for a wrong length or an invalid key.
pub fn endpoint_id(bytes: &[u8]) -> Result<EndpointId, Status> {
    EndpointId::from_bytes(&key32(bytes, "endpoint_id")?)
        .map_err(|e| Status::invalid_argument(format!("endpoint_id: {e}")))
}

fn hash(bytes: &[u8]) -> Result<Hash, Status> {
    Ok(Hash::from_bytes(key32(bytes, "hash")?))
}

/// Where a friend says they are. What can't be used is left out, and the rest still counts. Nor is one of n0's relays
/// ever contacted (root invariant 7).
fn endpoint_addr(id: EndpointId, direct: &[String], relay: &str) -> EndpointAddr {
    let mut addr = EndpointAddr::new(id);
    for socket in direct.iter().filter_map(|a| SocketAddr::from_str(a).ok()) {
        addr = addr.with_ip_addr(socket);
    }
    if let Ok(url) = parse_relay(relay) {
        addr = addr.with_relay_url(url);
    }
    addr
}

fn parse_relays(relays: &[String]) -> Result<Vec<RelayUrl>, Status> {
    relays.iter().map(|r| parse_relay(r)).collect()
}

fn parse_relay(relay: &str) -> Result<RelayUrl, Status> {
    if !relay.starts_with("https://") {
        return Err(Status::invalid_argument(format!(
            "relay {relay}: only https:// relays"
        )));
    }
    let url =
        RelayUrl::from_str(relay).map_err(|e| Status::invalid_argument(format!("relay {relay}: {e}")))?;
    if url.host_str().is_some_and(is_n0) {
        return Err(Status::invalid_argument(format!(
            "relay {relay}: BitBook uses none of n0's services"
        )));
    }
    Ok(url)
}

/// Whether a host belongs to n0, who run iroh's public relays (root invariant 7).
fn is_n0(host: &str) -> bool {
    let host = host.trim_end_matches('.').to_ascii_lowercase();
    ["iroh.link", "iroh.network", "n0.computer", "iroh.computer"]
        .iter()
        .any(|n0| host == *n0 || host.ends_with(&format!(".{n0}")))
}

fn parse_addrs(addrs: &[String]) -> Result<Vec<SocketAddr>, Status> {
    addrs
        .iter()
        .map(|a| SocketAddr::from_str(a).map_err(|e| Status::invalid_argument(format!("address {a}: {e}"))))
        .collect()
}

fn parse_fingerprints(values: &[String]) -> Result<HashSet<String>, Status> {
    values
        .iter()
        .map(|f| {
            if f.len() == 32
                && f.bytes()
                    .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
            {
                Ok(f.clone())
            } else {
                Err(Status::invalid_argument(format!(
                    "fingerprint {f}: 32 lowercase hex characters"
                )))
            }
        })
        .collect()
}

#[cfg(test)]
mod tests {
    use std::collections::HashSet;

    use super::{MdnsState, StartConfig, endpoint_addr, listen_on, parse_fingerprints, parse_relays};
    use crate::api::v1;

    fn mdns(mode: v1::MdnsMode, fingerprint: Option<&str>) -> MdnsState {
        MdnsState {
            mode,
            trusted: HashSet::from(["fe81c669cb0dd2c756069980a9b8343e".to_owned()]),
            fingerprint: fingerprint.map(str::to_owned),
            running: None,
        }
    }

    #[test]
    fn mdns_announces_only_where_the_mode_allows() {
        let trusted = Some("fe81c669cb0dd2c756069980a9b8343e");
        let other = Some("00000000000000000000000000000000");
        assert_eq!(mdns(v1::MdnsMode::Trusted, trusted).wanted(), Some(true));
        assert_eq!(
            mdns(v1::MdnsMode::Trusted, other).wanted(),
            Some(false),
            "browse, don't announce"
        );
        assert_eq!(
            mdns(v1::MdnsMode::Trusted, None).wanted(),
            Some(false),
            "an unknown network is untrusted"
        );
        assert_eq!(
            mdns(v1::MdnsMode::Unspecified, trusted).wanted(),
            Some(true),
            "the default is trusted"
        );
        assert_eq!(mdns(v1::MdnsMode::Always, other).wanted(), Some(true));
        assert_eq!(mdns(v1::MdnsMode::Off, trusted).wanted(), None);
    }

    #[test]
    fn start_requests_are_checked() {
        let good = v1::StartRequest {
            relays: vec!["https://relay.example.org".into()],
            dht_bootstrap: vec!["192.0.2.1:6881".into()],
            mdns_trusted: vec!["fe81c669cb0dd2c756069980a9b8343e".into()],
            ..Default::default()
        };
        assert!(StartConfig::parse(&good).is_ok());
        assert!(
            parse_relays(&["http://relay.example.org".into()]).is_err(),
            "only https relays"
        );
        assert!(parse_relays(&["https://euw1-1.relay.iroh.network".into()]).is_err());
        assert!(parse_relays(&["https://USE1-1.Relay.N0.iroh.link./".into()]).is_err());
        assert!(
            parse_relays(&["https://notiroh.link".into()]).is_ok(),
            "another domain"
        );
        // A friend who names one of n0's is reached at their other addresses.
        let friend = iroh::SecretKey::from_bytes(&[7; 32]).public();
        let addr = endpoint_addr(
            friend,
            &["192.0.2.7:4433".into()],
            "https://euw1-1.relay.iroh.network",
        );
        assert_eq!((addr.ip_addrs().count(), addr.relay_urls().count()), (1, 0));
        let addr = endpoint_addr(friend, &[], "https://relay.example.org");
        assert_eq!(addr.relay_urls().count(), 1, "any other");
        // Nor does anything unusable they name take the rest away.
        for relay in [
            "https://xn--a.example",
            "https://[::1",
            "http://relay.example.org",
            "",
        ] {
            let addr = endpoint_addr(friend, &["nowhere".into(), "192.0.2.7:4433".into()], relay);
            assert_eq!(
                (addr.ip_addrs().count(), addr.relay_urls().count()),
                (1, 0),
                "{relay}"
            );
        }
        assert!(parse_fingerprints(&["FE81C669CB0DD2C756069980A9B8343E".into()]).is_err());
        let bad = v1::StartRequest {
            bind_addrs: vec!["not an address".into()],
            ..Default::default()
        };
        assert!(StartConfig::parse(&bad).is_err());
        let bad = v1::StartRequest {
            preferred_port: 65_536,
            ..Default::default()
        };
        assert!(StartConfig::parse(&bad).is_err());
    }

    #[test]
    fn the_preferred_port_goes_to_every_address_without_one() {
        let everywhere = listen_on(&[], 41_641);
        assert_eq!(
            everywhere,
            vec![
                ("0.0.0.0:41641".parse().expect("valid"), true),
                ("[::]:41641".parse().expect("valid"), false),
            ],
            "IPv6 only where there is any"
        );
        let configured = [
            "127.0.0.1:0".parse().expect("valid"),
            "192.0.2.1:7000".parse().expect("valid"),
        ];
        assert_eq!(
            listen_on(&configured, 41_641),
            vec![
                ("127.0.0.1:41641".parse().expect("valid"), true),
                ("192.0.2.1:7000".parse().expect("valid"), true),
            ]
        );
    }
}
