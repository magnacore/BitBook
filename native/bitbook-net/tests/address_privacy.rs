// SPDX-License-Identifier: GPL-3.0-or-later
//! Who learns this device's IP addresses: friends, and nobody else (SPEC §10.3, root invariant 8; TODO 5.43).
//!
//! Each test gives a device an address nobody else knows, a socket of the test's own: whoever sends something there was
//! told it by the device.

use std::net::{Ipv4Addr, SocketAddr};
use std::path::Path;
use std::sync::Arc;
use std::time::Duration;

use bitbook_net::BITBOOK_ALPN;
use bitbook_net::api::v1;
use bitbook_net::bootstrap::Launch;
use bitbook_net::events::EventBus;
use bitbook_net::node::{Node, StartConfig};
use iroh::address_lookup::memory::MemoryLookup;
use iroh::endpoint::presets;
use iroh::protocol::Router;
use iroh::{Endpoint, EndpointAddr, EndpointId, RelayMode, SecretKey};
use iroh_gossip::{Gossip, TopicId};
use tokio::net::UdpSocket;

mod common;
use common::Scratch;

type TestResult<T = ()> = Result<T, Box<dyn std::error::Error + Send + Sync>>;

/// Long enough for what a device is told to be used.
const LISTEN: Duration = Duration::from_secs(4);

async fn node(dir: &Path) -> TestResult<Arc<Node>> {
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
    Ok(Node::start(&launch, config, EventBus::default(), Arc::default()).await?)
}

/// Gives `node` an address of its own that only it knows.
async fn secret_address(node: &Node) -> TestResult<UdpSocket> {
    let socket = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).await?;
    node.set_external_addresses(&[socket.local_addr()?.to_string()])
        .await?;
    Ok(socket)
}

/// Another program than BitBook: no rules of its own.
async fn other_program(lookup: MemoryLookup) -> TestResult<Endpoint> {
    Ok(Endpoint::builder(presets::Minimal)
        .relay_mode(RelayMode::Disabled)
        .address_lookup(lookup)
        .clear_ip_transports()
        .bind_addr(SocketAddr::from((Ipv4Addr::LOCALHOST, 0)))?
        .bind()
        .await?)
}

/// Whether `who` sends anything to the secret address.
async fn was_told(secret: &UdpSocket, who: &Endpoint) -> TestResult<bool> {
    let from = who.bound_sockets();
    let mut buffer = [0; 2048];
    let listening = async {
        loop {
            let (_, sender) = secret.recv_from(&mut buffer).await?;
            if from.contains(&sender) {
                return Ok::<(), std::io::Error>(());
            }
        }
    };
    match tokio::time::timeout(LISTEN, listening).await {
        Ok(heard) => heard.map(|()| true).map_err(Into::into),
        Err(_) => Ok(false),
    }
}

fn address(node: &Node) -> EndpointAddr {
    EndpointAddr::new(node.id()).with_ip_addr(node.endpoint().bound_sockets()[0])
}

fn peers(ids: &[EndpointId]) -> Vec<v1::Peer> {
    ids.iter()
        .map(|id| v1::Peer {
            endpoint_id: id.as_bytes().to_vec(),
            kind: v1::PeerKind::Peer.into(),
        })
        .collect()
}

#[tokio::test]
async fn a_stranger_isnt_told_this_devices_addresses() -> TestResult {
    let dir = Scratch::new("privacy-stranger");
    let alice = node(&dir).await?;
    let secret = secret_address(&alice).await?;
    let stranger = other_program(MemoryLookup::new()).await?;
    let connection = stranger.connect(address(&alice), BITBOOK_ALPN).await?;
    assert!(!was_told(&secret, &stranger).await?, "a stranger was told");
    drop(connection);

    // Control: a friend is, which is how a direct connection comes about.
    let friend = other_program(MemoryLookup::new()).await?;
    alice.set_peers(&peers(&[friend.id()]))?;
    let _connection = friend.connect(address(&alice), BITBOOK_ALPN).await?;
    assert!(was_told(&secret, &friend).await?, "a friend wasn't told");
    alice.shutdown().await;
    Ok(())
}

/// Whoever connects can also name addresses to be contacted at, and would learn this device's from what arrives there:
/// over a relay, that's all that gives it away (iroh issue 4807).
#[tokio::test]
async fn a_strangers_request_for_contact_isnt_answered() -> TestResult {
    let dir = Scratch::new("privacy-reach-out");
    let alice = node(&dir).await?;
    for friend in [false, true] {
        let caller = other_program(MemoryLookup::new()).await?;
        let named = UdpSocket::bind((Ipv4Addr::LOCALHOST, 0)).await?;
        caller.add_external_addr(named.local_addr()?).await;
        if friend {
            // The control: this is how a friend behind a router gets a direct connection.
            alice.set_peers(&peers(&[caller.id()]))?;
        }
        let connection = caller.connect(address(&alice), BITBOOK_ALPN).await?;
        assert_eq!(
            was_told(&named, alice.endpoint()).await?,
            friend,
            "friend: {friend}"
        );
        drop(connection);
    }
    alice.shutdown().await;
    Ok(())
}

#[tokio::test]
async fn a_friends_friend_isnt_told_through_gossip() -> TestResult {
    let dir = Scratch::new("privacy-gossip");
    let (alice, bob) = (node(&dir.join("alice")).await?, node(&dir.join("bob")).await?);
    let secret = secret_address(&alice).await?;
    let lookup = MemoryLookup::new();
    lookup.add_endpoint_info(address(&bob));
    let carol = other_program(lookup).await?;
    let gossip = Gossip::builder().spawn(carol.clone());
    let _router = Router::builder(carol.clone())
        .accept(iroh_gossip::ALPN, gossip.clone())
        .spawn();

    // Alice and Carol both follow Bob's feed, and don't know one another.
    alice.set_peers(&peers(&[bob.id()]))?;
    bob.set_peers(&peers(&[alice.id(), carol.id()]))?;
    let bobs = bob.endpoint().bound_sockets()[0].to_string();
    alice.add_address_hints(bob.id().as_bytes(), &[bobs], "")?;
    let topic = [9; 32];
    bob.join_topic(&topic, &[]).await?;
    let _subscription = gossip
        .subscribe(TopicId::from_bytes(topic), vec![bob.id()])
        .await?;
    tokio::time::sleep(Duration::from_secs(1)).await;
    // Bob tells those already there that Alice joins.
    alice.join_topic(&topic, &[bob.id().as_bytes().to_vec()]).await?;
    assert!(!was_told(&secret, &carol).await?, "Carol was told where Alice is");
    alice.shutdown().await;
    bob.shutdown().await;
    Ok(())
}
