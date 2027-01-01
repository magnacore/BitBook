// SPDX-License-Identifier: GPL-3.0-or-later
//! TODO V1: friends-only access control, end to end over real iroh 1.2.0 endpoints on localhost.
//!
//! No relays and no address lookup services are used. Addresses are supplied through an in-memory
//! lookup, exactly as the daemon will supply presence hints.

use std::net::{Ipv4Addr, SocketAddr};
use std::time::Duration;

use bitbook_net::BITBOOK_ALPN;
use bitbook_net::access::Allowlist;
use bitbook_net::blob_access::{BlobAcl, spawn_blob_access};
use bitbook_net::endpoint::{NetConfig, builder};
use iroh::address_lookup::memory::MemoryLookup;
use iroh::endpoint::Connection;
use iroh::protocol::{AcceptError, ProtocolHandler, Router};
use iroh::{Endpoint, EndpointId, SecretKey};
use iroh_blobs::api::downloader::Downloader;
use iroh_blobs::hashseq::HashSeq;
use iroh_blobs::protocol::ObserveRequest;
use iroh_blobs::store::mem::MemStore;
use iroh_blobs::{BlobsProtocol, Hash, HashAndFormat};
use tokio_stream::StreamExt;

type TestResult = Result<(), Box<dyn std::error::Error + Send + Sync>>;

const TIMEOUT: Duration = Duration::from_secs(20);

fn localhost() -> NetConfig {
    NetConfig {
        bind_addrs: vec![SocketAddr::from((Ipv4Addr::LOCALHOST, 0))],
        ..NetConfig::default()
    }
}

/// Echoes one message on `bitbook/1`, standing in for the real restricted handler.
#[derive(Debug, Clone)]
struct Echo;

impl ProtocolHandler for Echo {
    async fn accept(&self, connection: Connection) -> Result<(), AcceptError> {
        let (mut send, mut recv) = connection.accept_bi().await?;
        let message = recv.read_to_end(1024).await.map_err(AcceptError::from_err)?;
        send.write_all(&message).await.map_err(AcceptError::from_err)?;
        send.finish().map_err(AcceptError::from_err)?;
        connection.closed().await;
        Ok(())
    }
}

/// A BitBook node for tests: an endpoint, a blob store, and the access-control state.
struct Node {
    router: Router,
    store: MemStore,
    allowlist: Allowlist,
    own_devices: Allowlist,
    acl: BlobAcl,
    lookup: MemoryLookup,
}

impl Node {
    async fn spawn() -> Result<Self, Box<dyn std::error::Error + Send + Sync>> {
        let allowlist = Allowlist::new();
        let own_devices = Allowlist::new();
        let acl = BlobAcl::new(own_devices.clone());
        let lookup = MemoryLookup::new();
        let endpoint: Endpoint = builder(SecretKey::generate(), &localhost(), allowlist.clone())?
            .address_lookup(lookup.clone())
            .bind()
            .await?;
        let store = MemStore::new();
        let events = spawn_blob_access(allowlist.clone(), acl.clone());
        let blobs = BlobsProtocol::new(&store, Some(events));
        let router = Router::builder(endpoint)
            .accept(iroh_blobs::ALPN, blobs)
            .accept(BITBOOK_ALPN, Echo)
            // Stand-in gossip handler, so a refusal on this ALPN can only come from the access policy.
            .accept(iroh_gossip::ALPN, Echo)
            .spawn();
        Ok(Self {
            router,
            store,
            allowlist,
            own_devices,
            acl,
            lookup,
        })
    }

    fn id(&self) -> EndpointId {
        self.router.endpoint().id()
    }

    /// Makes `other` reachable and trusted from this node (a friend, or one of our own devices).
    fn befriend(&self, other: &Node) {
        self.lookup.add_endpoint_info(other.router.endpoint().addr());
        self.allowlist.insert(other.id());
    }

    /// Makes `other` reachable, but not trusted.
    fn know_address_of(&self, other: &Node) {
        self.lookup.add_endpoint_info(other.router.endpoint().addr());
    }

    async fn add(&self, data: &'static [u8]) -> Result<Hash, Box<dyn std::error::Error + Send + Sync>> {
        Ok(self.store.add_slice(data).await?.hash)
    }

    async fn fetch(&self, hash: Hash, from: EndpointId) -> bool {
        let downloader = Downloader::new(&self.store, self.router.endpoint());
        let attempt = tokio::time::timeout(TIMEOUT, downloader.download(hash, [from])).await;
        matches!(attempt, Ok(Ok(()))) && self.store.has(hash).await.unwrap_or(false)
    }

    async fn fetch_all(&self, content: HashAndFormat, from: EndpointId) -> bool {
        let downloader = Downloader::new(&self.store, self.router.endpoint());
        let attempt = tokio::time::timeout(TIMEOUT, downloader.download(content, [from])).await;
        matches!(attempt, Ok(Ok(())))
    }

    /// Whether `of` answers how much of a blob it has.
    async fn sees(
        &self,
        hash: Hash,
        of: EndpointId,
    ) -> Result<bool, Box<dyn std::error::Error + Send + Sync>> {
        let connection = self.router.endpoint().connect(of, iroh_blobs::ALPN).await?;
        let mut answers = Box::pin(self.store.remote().observe(connection, ObserveRequest::new(hash)));
        Ok(tokio::time::timeout(TIMEOUT, answers.next())
            .await?
            .is_some_and(|answer| answer.is_ok()))
    }

    async fn echo(&self, to: EndpointId, alpn: &[u8]) -> Option<Vec<u8>> {
        let exchange = async {
            let connection = self.router.endpoint().connect(to, alpn).await.ok()?;
            let (mut send, mut recv) = connection.open_bi().await.ok()?;
            send.write_all(b"hello").await.ok()?;
            send.finish().ok()?;
            recv.read_to_end(1024).await.ok()
        };
        tokio::time::timeout(TIMEOUT, exchange).await.ok().flatten()
    }
}

#[tokio::test]
async fn friend_downloads_granted_blob() -> TestResult {
    let alice = Node::spawn().await?;
    let bob = Node::spawn().await?;
    alice.befriend(&bob);
    bob.befriend(&alice);

    let hash = alice.add(b"a post only bob may read").await?;
    grant(&alice.acl, hash, [bob.id()]);

    assert!(
        bob.fetch(hash, alice.id()).await,
        "a friend must get a granted blob"
    );
    Ok(())
}

#[tokio::test]
async fn friend_is_denied_ungranted_blob() -> TestResult {
    let alice = Node::spawn().await?;
    let bob = Node::spawn().await?;
    alice.befriend(&bob);
    bob.befriend(&alice);

    let secret = alice
        .add(b"close friends only; bob isn't in this audience")
        .await?;

    assert!(
        !bob.fetch(secret, alice.id()).await,
        "per-hash ACL (level 3) must deny"
    );

    // Control: the same fetch succeeds once the hash is granted, so the denial came from the ACL.
    grant(&alice.acl, secret, [bob.id()]);
    assert!(
        bob.fetch(secret, alice.id()).await,
        "control: a granted fetch must succeed"
    );
    Ok(())
}

#[tokio::test]
async fn stranger_cannot_download_anything() -> TestResult {
    let alice = Node::spawn().await?;
    let mallory = Node::spawn().await?;
    // Mallory knows Alice's address and trusts her, but Alice doesn't know Mallory.
    mallory.befriend(&alice);

    let hash = alice.add(b"public to friends, not to strangers").await?;
    // Even a grant can't help an endpoint that isn't allowed to connect (levels 1 and 2).
    grant(&alice.acl, hash, [mallory.id()]);

    assert!(
        !mallory.fetch(hash, alice.id()).await,
        "a stranger must not reach the blob protocol"
    );

    // Control: once Alice approves Mallory, the same fetch succeeds, so the denial came from the allowlist.
    alice.befriend(&mallory);
    assert!(
        mallory.fetch(hash, alice.id()).await,
        "control: an approved endpoint must succeed"
    );
    Ok(())
}

#[tokio::test]
async fn stranger_reaches_only_the_bitbook_protocol() -> TestResult {
    let alice = Node::spawn().await?;
    let stranger = Node::spawn().await?;
    stranger.befriend(&alice);

    assert_eq!(
        stranger.echo(alice.id(), BITBOOK_ALPN).await.as_deref(),
        Some(&b"hello"[..]),
        "a stranger may send the few allowed bitbook/1 messages (SPEC §9.3)"
    );
    assert_eq!(
        stranger.echo(alice.id(), iroh_gossip::ALPN).await,
        None,
        "gossip must be refused"
    );

    // Control: a friend gets through on the same ALPN, so the refusal came from the access policy.
    alice.befriend(&stranger);
    assert_eq!(
        stranger.echo(alice.id(), iroh_gossip::ALPN).await.as_deref(),
        Some(&b"hello"[..]),
        "control: a friend must reach gossip"
    );
    Ok(())
}

#[tokio::test]
async fn own_device_downloads_everything() -> TestResult {
    let laptop = Node::spawn().await?;
    let desktop = Node::spawn().await?;
    laptop.befriend(&desktop);
    desktop.befriend(&laptop);
    laptop.own_devices.insert(desktop.id());

    let private = laptop.add(b"self feed: only my devices").await?;

    assert!(
        desktop.fetch(private, laptop.id()).await,
        "own devices may fetch every blob"
    );
    Ok(())
}

#[tokio::test]
async fn we_never_connect_to_strangers_ourselves() -> TestResult {
    let alice = Node::spawn().await?;
    let unknown = Node::spawn().await?;
    // Alice knows the address but hasn't approved the endpoint: her own hook refuses the outgoing
    // blob connection too.
    alice.know_address_of(&unknown);
    unknown.befriend(&alice);

    let hash = unknown.add(b"bait").await?;
    grant(&unknown.acl, hash, [alice.id()]);

    assert!(
        !alice.fetch(hash, unknown.id()).await,
        "outgoing blob connections go only to friends"
    );

    // Control: after approving the endpoint, Alice's own hook lets the connection through.
    alice.befriend(&unknown);
    assert!(
        alice.fetch(hash, unknown.id()).await,
        "control: outgoing to a friend must succeed"
    );
    Ok(())
}

/// Grants `endpoints` one blob through a feed of its own (the ACL is feed-grouped, SPEC §11.2).
fn grant(acl: &BlobAcl, hash: Hash, endpoints: impl IntoIterator<Item = iroh::EndpointId>) {
    let feed = *hash.as_bytes();
    acl.set_feed_access(feed, endpoints);
    acl.add_blobs(feed, [hash]);
}

/// A file is served as a file, whatever it holds: one that lists other blobs' hashes doesn't open those, unless it is
/// the list of parts of a large file imported here (TODO 5.43).
#[tokio::test]
async fn a_file_that_lists_other_blobs_does_not_open_them() -> TestResult {
    let (alice, mallory) = (Node::spawn().await?, Node::spawn().await?);
    alice.befriend(&mallory);
    mallory.befriend(&alice);
    let private = alice.add(b"for somebody else").await?;
    let list: HashSeq = [private].into_iter().collect();
    let list = alice.store.add_bytes(list.into_inner()).await?.hash;
    alice.acl.set_feed_access([1; 32], [mallory.id()]);
    alice.acl.add_blobs([1; 32], [list]);
    assert!(mallory.fetch(list, alice.id()).await, "the file itself is theirs");

    let everything = HashAndFormat::hash_seq(list);
    assert!(!mallory.fetch_all(everything, alice.id()).await);
    assert!(!mallory.store.has(private).await?, "it isn't a way in");

    // Control: the same list, as a large file's parts.
    alice.acl.add_sequence(list);
    assert!(mallory.fetch_all(everything, alice.id()).await);
    assert!(mallory.store.has(private).await?);
    Ok(())
}

/// Whether a blob is here is nobody's business who may not read it.
#[tokio::test]
async fn a_friend_cannot_ask_whether_a_blob_is_here() -> TestResult {
    let (alice, mallory) = (Node::spawn().await?, Node::spawn().await?);
    alice.befriend(&mallory);
    mallory.befriend(&alice);
    let private = alice.add(b"seen only by others").await?;
    assert!(!mallory.sees(private, alice.id()).await?);

    // Control: a reader of the feed is told.
    alice.acl.set_feed_access([1; 32], [mallory.id()]);
    alice.acl.add_blobs([1; 32], [private]);
    assert!(mallory.sees(private, alice.id()).await?);
    Ok(())
}
