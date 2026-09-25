// SPDX-License-Identifier: GPL-3.0-or-later
//! The fixed test users, their keys, and small encoding helpers shared by all vector files.

use base64::Engine as _;
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use curve25519_dalek::montgomery::MontgomeryPoint;
use ed25519_dalek::{Signer as _, SigningKey};

use crate::bech32m;

/// A deterministic 32-byte test seed: `BLAKE3("BitBook TEST VECTOR ONLY: " || label)`.
pub fn seed(label: &str) -> [u8; 32] {
    *blake3::hash(format!("BitBook TEST VECTOR ONLY: {label}").as_bytes()).as_bytes()
}

/// The first `N` bytes of [`seed`].
pub fn seed_n<const N: usize>(label: &str) -> [u8; N] {
    seed(label)[..N].try_into().expect("N <= 32")
}

/// base64url without padding (SPEC §2.2).
pub fn b64(bytes: &[u8]) -> String {
    URL_SAFE_NO_PAD.encode(bytes)
}

/// `blake3:` + lowercase hex of the BLAKE3 hash of `bytes` (SPEC §2.2).
pub fn hash_str(bytes: &[u8]) -> String {
    format!("blake3:{}", blake3::hash(bytes).to_hex())
}

/// The domain-separated signing input: `UTF-8(tag) || 0x00 || payload` (SPEC §2.3).
pub fn signing_input(tag: &str, payload: &[u8]) -> Vec<u8> {
    let mut v = tag.as_bytes().to_vec();
    v.push(0);
    v.extend_from_slice(payload);
    v
}

/// An Ed25519 key pair from a 32-byte seed.
pub struct Key {
    /// The RFC 8032 seed (private key)
    pub seed: [u8; 32],
    sk: SigningKey,
}

impl Key {
    /// The key for [`seed`]`(label)`.
    pub fn new(label: &str) -> Self {
        Self::from_seed(seed(label))
    }

    /// The key for an explicit seed.
    pub fn from_seed(seed: [u8; 32]) -> Self {
        Key {
            seed,
            sk: SigningKey::from_bytes(&seed),
        }
    }

    /// The 32-byte public key.
    pub fn public(&self) -> [u8; 32] {
        self.sk.verifying_key().to_bytes()
    }

    /// `ed25519:` + base64url of the signature over the domain-separated input.
    pub fn sign(&self, tag: &str, payload: &[u8]) -> String {
        format!(
            "ed25519:{}",
            b64(&self.sk.sign(&signing_input(tag, payload)).to_bytes())
        )
    }
}

/// One device of a test user (SPEC §3.3).
pub struct Device {
    /// Stable label used in seed derivation and file names
    pub label: &'static str,
    /// Display name in `devices.json`
    pub name: &'static str,
    /// `full`, `node` or `storage`
    pub role: &'static str,
    /// `added` timestamp
    pub added: &'static str,
    /// Iroh endpoint key (Ed25519)
    pub endpoint: Key,
    /// Content signing key (Ed25519)
    pub signing: Key,
    /// X25519 secret for HPKE
    pub kem_secret: [u8; 32],
}

impl Device {
    /// The X25519 public key (clamped base-point multiplication, as libsodium does).
    pub fn kem_public(&self) -> [u8; 32] {
        MontgomeryPoint::mul_base_clamped(self.kem_secret).to_bytes()
    }

    /// `bbe1…`
    pub fn bbe(&self) -> String {
        bech32m::encode("bbe", &self.endpoint.public())
    }

    /// `bbs1…`
    pub fn bbs(&self) -> String {
        bech32m::encode("bbs", &self.signing.public())
    }

    /// `bbk1…`
    pub fn bbk(&self) -> String {
        bech32m::encode("bbk", &self.kem_public())
    }
}

/// A test user: an identity key and some devices.
pub struct User {
    /// `A` or `B`
    pub label: &'static str,
    /// Display name
    pub name: &'static str,
    /// Identity key; its seed is also the BIP39 entropy (SPEC §3.1)
    pub identity: Key,
    /// Devices, in `devices.json` order
    pub devices: Vec<Device>,
}

impl User {
    /// Builds a user; device seeds come from `"<user>/<device>/{endpoint,signing,kem}"`.
    pub fn new(
        label: &'static str,
        name: &'static str,
        devices: &[(&'static str, &'static str, &'static str, &'static str)],
    ) -> Self {
        let devices = devices
            .iter()
            .map(|&(dl, dn, role, added)| Device {
                label: dl,
                name: dn,
                role,
                added,
                endpoint: Key::new(&format!("{label}/{dl}/endpoint")),
                signing: Key::new(&format!("{label}/{dl}/signing")),
                kem_secret: seed(&format!("{label}/{dl}/kem")),
            })
            .collect();
        User {
            label,
            name,
            identity: Key::new(&format!("{label}/identity")),
            devices,
        }
    }

    /// `bb1…`
    pub fn bb(&self) -> String {
        bech32m::encode("bb", &self.identity.public())
    }

    /// The device with this label.
    pub fn device(&self, label: &str) -> &Device {
        self.devices
            .iter()
            .find(|d| d.label == label)
            .expect("known device")
    }
}

/// `feed_id = BLAKE3.derive_key("bitbook/v1/feed-id", identity_pubkey || UTF-8(feed_name))` (SPEC §5.1).
pub fn feed_id(owner: &User, feed_name: &str) -> [u8; 32] {
    let mut input = owner.identity.public().to_vec();
    input.extend_from_slice(feed_name.as_bytes());
    blake3::derive_key("bitbook/v1/feed-id", &input)
}

/// `topic_id = BLAKE3.derive_key("bitbook/v1/gossip-topic", feed_id || topic_key)` (SPEC §9.4).
pub fn topic_id(feed_id: &[u8; 32], topic_key: &[u8; 32]) -> [u8; 32] {
    blake3::derive_key(
        "bitbook/v1/gossip-topic",
        &[feed_id.as_slice(), topic_key].concat(),
    )
}

/// `self_ref`: the first 16 bytes of `derive_key("bitbook/v1/self-ref", self topic_key || UTF-8(upto))` (SPEC §7.3).
pub fn self_ref(owner: &User, upto: &str) -> [u8; 16] {
    let input = [topic_key(owner, "self").as_slice(), upto.as_bytes()].concat();
    blake3::derive_key("bitbook/v1/self-ref", &input)[..16]
        .try_into()
        .expect("16 bytes")
}

/// The `topic_key` of a feed's first `audience.json` (SPEC §7.3).
pub fn topic_key(owner: &User, feed_name: &str) -> [u8; 32] {
    seed(&format!("{}/{feed_name}/topic-key-1", owner.label))
}

/// The 6-digit code of a `derive_key` output (SPEC §2.3): `uint32_be(first 4 bytes) mod 1 000 000`.
pub fn six_digits(derived: &[u8; 32]) -> String {
    let n = u32::from_be_bytes(derived[..4].try_into().expect("4 bytes")) % 1_000_000;
    format!("{n:06}")
}

/// Alice (A) and Bob (B), the users of every vector.
pub fn users() -> (User, User) {
    let a = User::new(
        "A",
        "Alice",
        &[
            ("laptop", "Laptop", "full", "2026-09-25T10:00:00Z"),
            ("pi", "Pi node", "node", "2026-09-25T10:25:00Z"),
            ("phone", "Old phone", "full", "2026-01-01T00:00:00Z"),
        ],
    );
    let b = User::new(
        "B",
        "Bob",
        &[("laptop", "Laptop", "full", "2026-09-25T09:00:00Z")],
    );
    (a, b)
}
