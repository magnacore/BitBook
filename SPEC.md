# BitBook Specification

**Version:** **1.6** (2027-01-01), for `format: 1` and protocol `bitbook/1`. 1.0 (2026-10-31) was final: later changes follow §17.1, and each version's changes are listed at the end of §17 (1.1: §17.5, 1.2: §17.6, 1.2.1: §17.7, 1.3: §17.8, 1.3.1: §17.9, 1.4: §17.10, 1.5: §17.11, 1.5.1: §17.12, 1.5.2: §17.13, 1.5.3: §17.14, 1.6: §17.15).
- 1.0 is 1.0-rc1 plus errata E1–E18 (§17.4). E12–E18 come from the review of this text against the implementation (TODO 2.18, `docs/validation/spec-1.0-review.md`), which also lists the parts not implemented yet.
- 1.0-rc1 was draft 0.5, frozen after five review rounds.
- Draft 0.5 (the content of 1.0-rc1) fixes the pre-freeze reviews (TODO S0.12, S0.13):
  - role signing rights and a presence-only chain for `node` and `storage` devices (§3.2)
  - storage devices get mirror feeds only (§11.2)
  - presence binding and key uniqueness (§10.3, §3.2)
  - strict Ed25519 and base64url (§2.1, §2.2)
  - feed binding of heads and batches (§8.4)
  - gossip topics keyed by a per-audience `topic_key` (§7.3, §9.4)
  - tombstones and an order-independent merge (§8.3)
  - fail-closed revocation (§3.2)
  - an exact YAML subset (§2.5)
  - comment verification (§6.4)
  - **a primary device** writes all shared state (`audience.json`, epoch keys, `state.json`), and other devices request changes through self events (§3.2.1, owner decision)
  - revocation checked by each item's chain `origin`, not by clocks (§3.2)
  - device claims, so nobody can list another identity's device keys (§3.2, §3.5)
  - monotonic self-event ULIDs (§7.5)
  - snapshot manifests (§8.1)
  - message shapes and feed discovery (§9.1, §9.3)
  - `state.json` and progress documents with version vectors (§7.5)
  - format constants (§6.8)
  - kinds and paths, and case-insensitive path rules (§4.1)
  - key-file variants (§3.4)
  - the §12.3 chunking edge cases and the mirror index
- Draft 0.4 folds in the Stage 0 results (docs/validation V1–V14):
  - final storage-node encryption (§12)
  - device KEM keys (§3.3)
  - fixed pairing code and a new friend confirmation code (§3.5, §9.3)
  - `presets::Minimal` and the `after_handshake` hook (§10.1)
  - mandatory anti-entropy (§9.4)
  - DHT bootstrap through friends (§10.1)
  - machine binding with an installation ID (§3.4)
  - local API access control (§11.5)
  - deterministic tie-breaks (§7.1) and self-feed compaction (§7.5)
  - later in 0.4: the `generator` field for plugin-created records (§6.1), and mDNS that announces only on trusted networks (§10.1, from V2)
  - from the test vectors (S0.9): the exact bech32m rule (§2.2), raw-byte inputs (§2.3), canonical storage of signed JSON and the integer range (§2.4), `last_snapshot: null` (§8.2), and the normative vectors (§17.3)
- Draft 0.2 added multi-device pairing, the self feed, recovery and duplicate-device detection.
- Draft 0.3 fixes the friend-acceptance path for invitees (§9.3), binds connections to the device lists in messages, and adds the plugin scope note.
**Status:** RELEASE CANDIDATE (owner decision, 2026-09-25). Formats and messages are fixed. Until the final **1.0** freeze after the Stage 2 integration tests (TODO 2.18), a change is allowed **only to fix a defect that implementing it exposes**, as an erratum under §17.4, together with its test vectors. Nothing is released before 1.0.
**Companion documents:**
- [feasability_analysis.md](feasability_analysis.md): the reasons behind these decisions
- [TODO.md](TODO.md): the execution plan
- [AGENTS.md](AGENTS.md): working rules for the repository (`CLAUDE.md` imports it)

This document defines what two BitBook nodes must agree on to interoperate: keys, encodings, file formats, the folder layout, the sync protocol and access rules. Internal APIs (daemon gRPC, sidecar gRPC, plugin API) are defined in `.proto` files under `src/BitBook.Contracts/` and aren't part of this spec.

**Plugins** (analysis §9.1) act only through the daemon. In `format: 1` they can create only the record kinds defined here, and they never change the wire format. Content a plugin creates is signed by the user's device like any other content.

The key words **MUST**, **MUST NOT**, **SHOULD**, **SHOULD NOT** and **MAY** are used as in RFC 2119.

Open items, with their resolution status, are listed in §17.2. All are resolved. Errata since 1.0-rc1 are listed in §17.4.

---

## 1. Terminology

| Term | Meaning |
|---|---|
| **User** | A person, identified by an identity key |
| **Identity key** | The user's long-term Ed25519 key pair. It signs only the device list (§3.2). |
| **Device** | One installation of BitBook (laptop, desktop, headless node). It has its own keys. |
| **Endpoint key** | A device's Ed25519 key for Iroh transport (QUIC/TLS). Its public key is the Iroh `EndpointId`. |
| **Signing key** | A device's Ed25519 key for signing content, batches and heads |
| **Friend** | A user with a mutually accepted friendship |
| **Feed** | A single-writer, append-only collection of files owned by one user (§7) |
| **Audience** | The set of identities allowed to read a feed |
| **Record** | A content file (post, comment, reaction, edit, delete, chat message, profile): Markdown with YAML front-matter, signed |
| **State document** | A replaceable signed JSON document (devices, presence, audience) |
| **Batch** | A signed manifest entry listing file operations in a feed (§8) |
| **Chain** | The hash-linked sequence of batches written by one device for one feed |
| **Head** | A signed pointer to the latest batch of a chain |
| **Blob** | Content-addressed bytes, identified by BLAKE3 hash (iroh-blobs) |
| **Hash sequence** | A blob whose content is a list of 32-byte BLAKE3 hashes of *parts* (used for large files) |
| **Node** | Any running BitBook daemon plus sidecar |
| **Mesh** | Serving a friend's feed data to other members of that feed's audience (§11.3) |
| **Self feed** | A feed whose only audience is the user's own devices. It carries private state: friends, audiences, read markers, settings (§7.5). |
| **Pairing** | Adding a new device to an identity, using a QR code shown by the new device (§3.5) |
| **Moving vs adding** | *Moving* keeps the same device keys on a new machine, and only one copy may run. *Adding* creates new device keys (§3.7). |

---

## 2. Cryptography and encodings

### 2.1 Primitives

| Purpose | Primitive |
|---|---|
| Signatures | Ed25519 (RFC 8032, pure) |
| Hashing, content addressing, key derivation | BLAKE3 (`hash` and `derive_key` modes) |
| Passphrase key derivation | Argon2id (libsodium `crypto_pwhash`) |
| Symmetric encryption | XChaCha20-Poly1305 (IETF AEAD) |
| Key wrapping (epoch keys) | HPKE (RFC 9180) base mode: DHKEM(X25519, HKDF-SHA256), HKDF-SHA256, ChaCha20-Poly1305 (§12.2) |
| Streaming encryption (storage-node blobs) | libsodium `secretstream` XChaCha20-Poly1305 (§12.3) |
| Recovery phrase | BIP39 English word list, 24 words (256-bit entropy) |
| IDs | ULID (26 characters, Crockford base32) |

Implementations MUST use NSec/libsodium (C#) or the Rust crates used by iroh. Hand-written cryptographic primitives MUST NOT be used.

**Ed25519 verification MUST be strict:** reject a non-canonical `S` (S ≥ L), and a non-canonical or small-order public key or `R`. That's libsodium's `crypto_sign_verify_detached`, or ed25519-dalek's `verify_strict`. With strict verification, nobody but the signer can make a second valid signature for the same payload.

### 2.2 Text encodings

| Value | Encoding | Example |
|---|---|---|
| Identity public key | bech32m (BIP-350), HRP `bb` | `bb1q…` |
| Device signing public key | bech32m, HRP `bbs` | `bbs1q…` |
| Device endpoint public key | bech32m, HRP `bbe`. Converted to Iroh `EndpointId` bytes internally. | `bbe1q…` |
| Device KEM public key (X25519, §3.3) | bech32m, HRP `bbk` | `bbk1q…` |
| Hash | `blake3:` + 64 lowercase hex characters | `blake3:9f86d0…` |
| Signature | `ed25519:` + base64url without padding | `ed25519:MEUC…` |
| Binary values (salts, nonces, tokens, ciphertext) | base64url without padding. Decoders MUST reject `=`, characters outside the URL-safe alphabet, and non-zero trailing bits, so every value has exactly one encoding. | |
| Timestamp | RFC 3339, UTC, `Z` suffix, second precision | `2026-09-24T14:32:00Z` |
| Record ID | ULID in **canonical form**: 26 uppercase Crockford base32 characters (`0-9A-HJKMNP-TV-Z`), first character `0`–`7`. Decoders MUST reject lowercase, the aliases `I`, `L`, `O` and `U`, and any other length. | `01J8Z3X9QKXW7N5TQ4V8R2M6PA` |

**bech32m keys (normative):**
- The data part is the 32 key bytes regrouped into 5-bit values, most significant bit first, with the last group zero-padded (52 characters). There's **no version prefix**, so the character after `1` depends on the key, and the `bb1q…` style of the examples is only a placeholder.
- Encoders MUST emit lowercase. Decoders MUST reject:
  - uppercase or mixed case
  - a different HRP
  - an invalid bech32m checksum (including a bech32 checksum)
  - non-zero padding bits
  - any length other than 32 bytes
- `docs/test-vectors/v1/encodings.json` has valid and invalid cases.

### 2.3 Domain separation

Every signature is computed over:

```
signing_input = UTF-8(tag) || 0x00 || payload
```

| Tag | Used for |
|---|---|
| `bitbook/v1/record` | Markdown records (§6) |
| `bitbook/v1/devices` | `devices.json` (§3.2) |
| `bitbook/v1/audience` | `audience.json` (§7.3) |
| `bitbook/v1/presence` | presence documents (§10.3) |
| `bitbook/v1/batch` | batches (§8.1) |
| `bitbook/v1/head` | heads (§8.2) |
| `bitbook/v1/self` | self-feed events, `state.json` and progress documents (§7.5) |
| `bitbook/v1/epoch-keys` | epoch-key documents (§12.2) |
| `bitbook/v1/plugin` | plugin package signatures (docs/design/plugin-api.md §2.1) |
| `bitbook/v1/device-claim` | a device's claim to belong to an identity (§3.2) |
| `bitbook/v1/readers` | mirror feeds' `readers.json` (§12.4, erratum E1) |

`derive_key` contexts:

| Context | Used for |
|---|---|
| `bitbook/v1/feed-id` | feed IDs (§7.1) |
| `bitbook/v1/gossip-topic` | gossip topic IDs (§9.4) |
| `bitbook/v1/device-key-wrap` | encrypting device keys (§3.4) |
| `bitbook/v1/machine-binding` | the machine binding (§3.4) |
| `bitbook/v1/pair-code` | the pairing confirmation code (§3.5) |
| `bitbook/v1/friend-code` | the friend confirmation code (§9.3) |
| `bitbook/v1/blob-key` | per-blob keys for storage-node encryption (§12.3) |
| `bitbook/v1/mirror-index` | the mirror index key (§12.4) |
| `bitbook/v1/lan-fingerprint` | trusted-network fingerprints (§10.1) |

Other fixed labels (not signing tags or `derive_key` contexts, listed so none is reused):

| Label | Used as |
|---|---|
| `bitbook/v1/identity-key` | AEAD associated data of `identity.key.enc` (§3.4) |
| `bitbook/v1/device-key` | AEAD associated data of `device-key.enc` (§3.4) |
| `bitbook/v1/epoch-key` | prefix of the HPKE `info` (§12.2). Don't confuse it with the tag `bitbook/v1/epoch-keys`. |

**Inputs are raw bytes.** Wherever a `derive_key` input or a signed payload concatenates values, public keys enter as their **32 raw bytes** (not bech32m), tokens and installation IDs as their **16 raw bytes** (not base64url), hashes as their **32 raw bytes**, and text as UTF-8. `docs/test-vectors/v1/derive.json` covers every context.

**6-digit codes** (§3.5, §9.3) are computed as `uint32_be(first 4 bytes of the derive_key output) mod 1 000 000`, shown zero-padded to 6 digits (about 19.9 bits).

### 2.4 Signed JSON

- The payload is the **RFC 8785 (JCS) canonical form** of the object with the `sig` member removed.
- Signed JSON MUST NOT contain floating-point numbers. Only integers, strings, booleans, `null`, arrays and objects are allowed. Integers MUST be within ±(2^53 − 1), the range JCS represents exactly. Duplicate member names MUST be rejected, and so is nesting deeper than 64 arrays and objects (E15).
- **Storage (normative):** a signed JSON document is stored and transmitted as the **JCS canonical form of the complete object, including `sig`**: UTF-8, with no BOM, no whitespace and no trailing newline. Its hash (a batch's `prev`, a head's `batch` and `audience`, a blob hash) is the BLAKE3 of exactly those bytes. Receivers MUST reject a document whose bytes differ from its canonical form. That keeps every hash reproducible by any implementation.
- Receivers MUST verify against the canonical form they compute, not against the bytes received.

### 2.5 Signed Markdown records

A record is UTF-8 text with LF line endings:

```
---\n
<YAML front-matter lines>\n
sig: ed25519:<base64url>\n
---\n
<Markdown body>
```

Rules:
1. The file MUST start with `---\n`.
2. The **last** front-matter line MUST be the `sig:` line, followed immediately by the closing `---\n`.
3. The payload is the **exact file bytes with the `sig:` line (including its `\n`) removed**.
4. The front-matter MUST use this YAML subset only, read with the **YAML 1.2 JSON schema**:
   - block mappings and block sequences only (no flow `{}` or `[]`), indented by 2 spaces per level
   - keys matching `[a-z_]+`, and **no duplicate keys** at any level
   - single-line scalars only: an integer (`-?(0|[1-9][0-9]*)`, within ±(2^53 − 1)), `true` or `false`, a plain string, or a double-quoted string with only the escapes `\"`, `\\` and `\uXXXX`
   - anything else is a string: timestamps, ULIDs and keys are plain strings, never YAML timestamps. A string MUST be double-quoted if it's empty, has leading or trailing spaces, would read as a number (anything matching `-?(0|[1-9][0-9]*)(\.[0-9]*)?([eE][-+]?[0-9]+)?`), a boolean, `null` or `~`, starts with a YAML indicator character, ends with `:`, contains a control character, or contains `: ` or ` #` (E15). A `\uXXXX` escape MUST NOT encode a lone surrogate.
   - a sequence's items are scalars or mappings, never sequences (no `- - a`) (E15)
   - no anchors, aliases, tags, comments, multi-line scalars or multi-document streams
   - the `sig` line is exactly `sig: ed25519:` followed by the 86-character signature. The front-matter ends at the first line that is exactly `---`.

   Receivers MUST reject anything outside this subset.
5. The daemon writes records. If the user edits a record by hand, the daemon treats it as a new edit (§6.6) and never re-signs the original in place.

---

## 3. Identity, devices and keys

### 3.1 Identity key

- It's generated from 32 bytes of CSPRNG entropy, which is **also the BIP39 entropy**. The 24-word recovery phrase therefore encodes the identity key seed directly.
- The identity private key signs **only `devices.json`**. It isn't needed for everyday posting.
- It's stored at `identity/identity.key.enc` (§3.4). A device MAY choose not to store it and to rely on the recovery phrase instead ("identity offline").

### 3.2 `devices.json`

This is a state document at `feeds/main/devices.json`, signed by the **identity key**.

```json
{
  "format": 1,
  "type": "devices",
  "identity": "bb1q…",
  "seq": 7,
  "primary": "bbe1q…",
  "former_primaries": ["bbe1q…"],
  "devices": [
    {
      "name": "Laptop",
      "endpoint": "bbe1q…",
      "signing": "bbs1q…",
      "kem": "bbk1q…",
      "role": "full",
      "added": "2026-09-24T14:00:00Z",
      "claim": { "signing": "ed25519:…", "endpoint": "ed25519:…" }
    },
    {
      "name": "Pi node",
      "endpoint": "bbe1q…",
      "signing": "bbs1q…",
      "kem": "bbk1q…",
      "role": "node",
      "added": "2026-10-01T09:00:00Z"
    },
    {
      "name": "Old phone",
      "endpoint": "bbe1q…",
      "signing": "bbs1q…",
      "kem": "bbk1q…",
      "role": "full",
      "added": "2026-01-01T00:00:00Z",
      "revoked": { "at": "2026-09-01T00:00:00Z", "last_seq": { "<feed-id>": 88 } }
    }
  ],
  "sig": "ed25519:…"
}
```

- **Roles and what each may sign (normative).** Receivers MUST reject anything signed by a device outside its role's rights.

  | Role | Purpose | May sign |
  |---|---|---|
  | `full` | the user's normal devices | records, batches and heads of any of the owner's feeds except mirror feeds, self events (§7.5), its own presence and progress documents, and, **only while it's the primary**, the shared state documents and the mirror feeds (§3.2.1) |
  | `node` | an always-on node that stores and serves the owner's feeds, and never authors content | while it's the primary, the shared state documents and the mirror feeds (§3.2.1). Its batches MAY carry shared-state and `devices.json` ops **whether or not it's primary**: the documents themselves are accepted only per §3.2.1 and §3.2. Besides that, only its **own presence document** (§10.3), carried in its own chain in `main` whose ops only add or replace `presence/<its endpoint>.json`, and its **own progress document** (§7.5), in its own chain in `self` whose ops only add or replace `progress/<its endpoint>.json`. Plus the heads of those two chains. |
  | `storage` | a semi-trusted node that holds ciphertext only (§12) | only its own presence document, in its own `main` chain as for `node`, and that chain's head |

  **Mirror feeds** (§12.4) are accepted only from a device that is the current primary or listed in `former_primaries`, so a mirror feed written before a primary change stays valid. **Snapshots** are held to the same rights: every `files` entry of a snapshot manifest (§8.1) MUST be an op its signer's role may carry in that chain, so a `node` or `storage` chain's snapshot lists only its own presence, progress, shared-state and `devices.json` files (E4).
- **`seq`** MUST increase with every change. Receivers keep the highest valid `seq`.
- **Tie-break:** if two different valid versions have the same `seq`, the one whose payload (§2.4) has the **higher BLAKE3 hash** (compared byte-wise) wins.
- **Entries are never dropped or un-revoked.** A version MUST contain every entry of the previous version with the same `endpoint`, `signing`, `kem` and `role`. A revocation may only tighten: `at` may only move earlier, `last_seq` values may only decrease, and no feed may be added to an existing revocation. Receivers check this against the **previous version**: the tie-break winner at the highest `seq` they hold below the new one. They re-check versions they rejected when a version with a lower `seq` arrives.
- **Writers:** only identity-key holders sign `devices.json` (pairing, revocation, promotion), which is a deliberate user action. Before signing, a device MUST fetch the latest version from its reachable own devices and merge every version it knows at the previous `seq` (union of entries, tightest revocation). **Convergence:** an identity-key holder that learns of a version with entries, revocations or `former_primaries` missing from its own latest version MUST sign a merged version at a higher `seq`. That covers losing a same-`seq` race, and signing on top of a version that later lost one.
- **`primary`** is the endpoint of the owner's **primary device** (§3.2.1): a non-revoked `full` or `node` device in this document. A version that revokes the primary MUST name a new one.
- **`former_primaries`** lists every earlier primary's endpoint, oldest first. It's append-only like the entries: a version that changes `primary` MUST append the previous primary.
- **Merging `primary`:** a merged version keeps the `primary` of the highest-`seq` version it merges (on a tie, of the tie-break winner), and the union of `former_primaries`: that version's list as it is, then the entries each other version adds, taking the versions by descending `seq` and then descending payload hash, each list oldest first (E13). So the merge is a valid successor of the version it keeps, and every signer merging the same versions gets the same list.
- **Fields (E13):** `seq` starts at 1, `former_primaries` is always present (`[]` before the first change of primary), and a list holds at most 256 entries, revoked ones included (§16).
- **Device claims (normative):** every entry carries `claim`, two signatures with tag `bitbook/v1/device-claim` over `identity (32) || endpoint (32) || signing (32) || kem (32)` (raw public keys): one by the entry's **signing** key and one by its **endpoint** key (the endpoint key's holder signs it: the sidecar, or the daemon from the endpoint seed, V9). Receivers MUST verify both, and reject a `devices.json` with a missing or invalid claim. So nobody can list another identity's device keys, because only the device itself can claim them. (The example shows it on the first entry only.)
- **Key uniqueness:** a device key (endpoint, signing or KEM) MUST appear in only one entry of one identity's `devices.json`. Because of the claims, a collision means the device itself claimed two identities. A receiver MUST then quarantine the later `devices.json` and warn the user.
- **Revocation (fail closed):**
  - `revoked.last_seq` lists, per feed ID, the last batch `seq` of that device's chain that stays valid. Batches from a revoked device with a higher `seq` MUST be rejected. **For a feed not listed, no batch of that device is valid.** Its heads are valid only up to `last_seq`.
  - Anything else signed by a revoked device (a record, a state document or a self event) stays valid only if its **origin** (the chain and batch that first added it: that device's own chain, at a `seq`) is within `last_seq`. Snapshot manifests (§8.1) and `state.json` (§7.5) carry each item's `origin`, so this check survives pruning without trusting anyone's clock.
  - The revoking device sets `last_seq` to the last batch of that chain the owner's devices had received **before** the device was lost (by their own receive times, never by the lost device's claimed `time`). The UI asks for that moment as "the last time you had this device".
  - A receiver that learns of a revocation MUST re-check what it already accepted from that device, and remove what's no longer valid. The primary also re-folds the self feed without the revoked device's invalid events, and republishes the shared state (§3.2.1).

#### 3.2.1 The primary device

Shared state is written by **one device at a time**, so it never has to be merged:
- The **primary** (named in `devices.json`, §3.2) is the only device that signs the **shared state documents**: every feed's `audience.json` (§7.3) except a chat outbox's (§7.4, E12), the epoch keys `keys/<epoch>.json` (§12.2), `state.json` (§7.5), and mirror feeds' `readers.json` (§12.4). It also writes the mirror feeds.
- **Other own devices request changes** by writing self events (§7.5), as they already do for friends, audiences and settings. The primary folds the self feed and publishes the resulting documents. So a change made on another device reaches friends when the primary is next online.
- Until then, every own device **applies a removal locally at once**: it stops serving the removed friend and drops them from its allowlist.
- **Which document is current, per path:** receivers use the highest-`seq` version signed by the **current** primary. Until the current primary has published that path, they use the highest-`seq` version signed by the **most recent former primary** (from `former_primaries`, §3.2) that published it. Versions from any other device MUST be rejected.
- **Changing the primary** ("make primary" in the GUI, or promoting a device after the primary is lost): an identity-key holder signs a new `devices.json`. The new primary MUST fetch the latest shared state and self feed from reachable own devices before it writes, continues their `seq`, and **starts a new epoch** for every audience feed, so it never reuses an epoch number with a different key. A former primary that learns it's no longer primary MUST stop writing shared state, and re-submits any of its unpublished changes as self events.
- The first device of an identity (§3.1) is its primary. A recovered device (§3.6) makes itself primary.

### 3.3 Device keys

Each device has three key pairs:
- **Endpoint key** (Ed25519): the Iroh transport identity (TLS 1.3 raw public key).
- **Signing key** (Ed25519): signs records, batches, heads, `audience.json`, presence, self-feed events, `state.json`, progress documents and epoch-key documents, within its role's rights (§3.2).
- **KEM key** (X25519): receives epoch keys through HPKE (§12.2). A separate per-device key means the identity key can stay offline, and every device of a member can decrypt.

They're separate so no key is ever reused across protocols. The sidecar only ever holds the endpoint key (V9).

### 3.4 Key files

`identity/identity.key.enc` holds the identity seed, encrypted with the user's passphrase:

```json
{
  "format": 1,
  "type": "identity-key",
  "kdf":  { "alg": "argon2id", "ops": 3, "mem_kib": 262144, "salt": "<16 bytes b64u>" },
  "aead": { "alg": "xchacha20poly1305", "nonce": "<24 bytes b64u>" },
  "ciphertext": "<b64u>"
}
```

- The plaintext is the 32-byte Ed25519 seed. The AEAD associated data is `bitbook/v1/identity-key`.
- **Argon2id is fully pinned:** version 0x13, parallelism 1, a 32-byte output (libsodium `crypto_pwhash` with `ALG_ARGON2ID13`), with `ops` and `mem_kib` from the file (defaults 3 and 262144, minimums 2 and 65536, maximums 64 and 4194304, E15).
- **The passphrase is Unicode NFC-normalized, then UTF-8 encoded** (erratum E2). Different keyboards and systems can produce the same visible passphrase in different code-point forms (for example macOS's decomposed "é"), and a folder moved between machines must still unlock.

`identity/device-key.enc` holds this device's endpoint and signing seeds:
- Same structure, with `"type": "device-key"`.
- The plaintext is `endpoint_seed (32) || signing_seed (32) || kem_secret (32)`.
- The associated data is `bitbook/v1/device-key`.
- `kdf.alg` says where the 32-byte wrapping key comes from, and matches `bitbook.toml` `[unlock] mode`:

  | `kdf.alg` | `unlock.mode` | Wrapping key | Other `kdf` fields |
  |---|---|---|---|
  | `argon2id` | `passphrase` | Argon2id(passphrase), as above | `ops`, `mem_kib`, `salt` |
  | `identity` | `passphrase` (the identity key file is unlocked first) | `derive_key("bitbook/v1/device-key-wrap", identity_seed)` | none |
  | `keyring` | `keyring` | 32 random bytes stored in the OS keyring under the name `bitbook-device-key-<hex installation_id>` | none |
  | `none` | `plaintext` | no encryption: the file has no `aead` and holds `"plaintext": "<b64u>"` instead of `ciphertext` | none |

**Unattended headless nodes** MAY use `keyring` or `none` (with file permissions 0600). They MUST NOT store the identity key.

`device-key.enc` also carries an unencrypted **machine binding** (V11):

```
machine = "blake3:" + hex(BLAKE3.derive_key("bitbook/v1/machine-binding", os_machine_id || installation_id))
```

- **`os_machine_id`** (UTF-8, with surrounding whitespace removed, empty if unavailable, E18): `/etc/machine-id` (falling back to `/var/lib/dbus/machine-id`) on Linux, `IOPlatformUUID` on macOS, `HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid` on Windows.
- **`installation_id`**: 16 random bytes created at first run and stored **outside the BitBook folder**, in the OS user profile, as a file of **32 lowercase hex characters** (erratum E2; a single trailing LF is tolerated on read):
  - Linux: `~/.config/bitbook/installation-id`
  - macOS: `~/Library/Application Support/BitBook/installation-id`
  - Windows: `%APPDATA%\BitBook\installation-id`
- This detects copies to another machine, **another OS user** or a container. A mismatch never blocks: it always offers "moved" (§3.7).

### 3.5 Adding a device (pairing)

A user can have any number of devices in use **at the same time**: desktops, laptops, headless nodes and, later, mobile. Each device has its **own** device keys. Device keys MUST NOT be shared between two running devices.

**Pairing flow.** N is the new device, and E is an existing device that holds the identity key.

1. N runs `bitbook init --join`, or chooses "Add to existing account" in the GUI. N generates its device keys and shows a **pairing QR code**: the URI `bitbook:pair?d=<base64url(JSON)>`.
   ```json
   { "format": 1, "type": "pair", "name": "Work laptop",
     "endpoint": "bbe1q…", "signing": "bbs1q…", "kem": "bbk1q…", "addrs": ["192.168.1.30:41641"],
     "token": "<16 random bytes b64u>", "expires": "…" }
   ```
   The token expires after 10 minutes.
   **Fields (normative, E9):** as for invites (§9.2): `d` is unpadded base64url of the canonical JSON, parsed strictly, and unknown fields MUST be ignored. `name` is the device's display name, 1 to 64 bytes of UTF-8. `endpoint`, `signing` and `kem` are N's `bbe1…`, `bbs1…` and `bbk1…` keys. `addrs` lists 0 to 16 direct addresses as `ip:port`. `token` is exactly 16 bytes, `expires` an RFC 3339 time. Readers MAY refuse a URI longer than 4096 characters. Test vectors: `encodings.json` → `pair`.
2. E scans it, connects to N, and sends `DEVICE_CLAIM_REQUEST` with the token and its `identity` (§9.3).
3. **Both screens show a 6-digit confirmation code**:
   ```
   code = 6-digit code (§2.3) of BLAKE3.derive_key("bitbook/v1/pair-code", identity_pub || N.endpoint || N.signing || N.kem || token)
   ```
   The user confirms that the codes match on both devices. This stops the wrong device from being paired. **Only after the user confirms on N** does N answer `DEVICE_CLAIM` with its `claim` for that identity (§3.2), and N answers for **at most one identity per token**. So a photographed pairing QR can't harvest N's claim for someone else's identity.
   - **Waiting (normative, E14):** while N's user hasn't decided, N answers `ERROR` `not_allowed`, and E asks again (on a new stream) until the token expires. If the user refuses the code, N answers `invalid_token`, which is final.
4. E signs a new `devices.json` (`seq + 1`) that adds N with that claim, and may make N the primary. E then sends it in `DEVICE_PAIR`. The role is chosen by the user: `full`, `node` or `storage`. `DEVICE_PAIR.role` MUST equal N's role in that document, or N MUST refuse with `bad_request`.
5. **The identity key is transferred only if the user explicitly chooses "this device can add devices".** It's sent inside `DEVICE_PAIR` over the authenticated connection. N MUST then store it encrypted with a passphrase set on N (§3.4). By default N does **not** receive the identity key.
6. E publishes the new `devices.json` in `feeds/main`. Friends and the user's other devices apply it automatically, because it arrives through the user's feed from a trusted device (§3.2).
7. N syncs the **self feed** from E (§7.5), which gives it friends, audiences, read markers and settings, and then fetches all feeds as usual.

### 3.6 Recovery onto a new device

When no existing device is available (for example, all devices were lost):

1. N runs `bitbook init --restore` and enters the 24-word recovery phrase. N now holds the identity key, and generates new device keys.
2. **If the BitBook folder was restored from a backup**, N reads `feeds/main/devices.json`, signs `seq + 1` adding itself (and SHOULD revoke the lost devices, with each `last_seq` taken from the heads it holds or fetches from friends first, so their valid history stays valid), and proceeds as a moved device (§3.7).
3. **If there is no folder backup**, N has no friend addresses. The user re-meets at least one friend and scans that friend's invite QR. N then sends `DEVICE_ANNOUNCE` (§9.3) with a `devices.json` signed by the identity key.
   - The friend's node answers `DEVICES_CURRENT` if it holds a higher `seq`. N merges the device list, re-signs at a higher `seq`, and announces again.
   - The friend's user approves the new device manually.
   - Until that friend's decision is known, N allows the endpoints of the invites it scanned for this as peers (§11.1, E14), unless the self feed says this user removed or blocked that friend.
4. Once one friend accepts, N fetches its own `main` feed **from that friend's copy**, which restores the history and `audience.json` (the list of friend identities). The **self feed** can only come from the user's own node (§11.4), if they have one. Without a node, N rebuilds the friend list from `audience.json`: it makes itself primary (§3.2.1), starts a **new self feed** (a new self `topic_key`), and writes a `friend.accepted` event for every current member. It then contacts friends found through presence documents and mutual friends, and each of them approves the new device (step 3).

Because friends only hold `self` if it was served to them, and it never is (§11.4), full friend-list recovery without any backup and without any other own device relies on the **user's own nodes** (role `node`). Users SHOULD run a node or keep a folder backup.

### 3.7 Moving vs adding, and duplicate detection

- **Moving:** copy the whole BitBook folder to a new machine and stop using the old one. The device keys stay the same, so friends reconnect automatically.
- **Adding:** use pairing (§3.5). Never copy the folder to run two machines at once.

**Machine binding check.** At startup, if `device-key.enc` has a `machine` value different from the current machine, the daemon MUST stop before connecting and ask:
- **"I moved this folder here"**: update `machine` and continue as the same device. The user MUST NOT run the old copy again.
- **"I copied it to add this machine"**: generate **new device keys**, then pair or self-sign `devices.json` (if the identity key is present). The copied chains remain those of the original device, and this device starts its own.

**Duplicate-device detection at runtime:**
- Each running device puts a random 16-byte `instance` value, regenerated at every start, in its presence document (§10.3).
- If a device sees a valid presence document (§10.3) **of its own identity** for **its own endpoint** with a different `instance` and a newer `time`, **or** receives a batch in **its own chain** that it didn't write, it MUST:
  - stop publishing
  - tell the user "this device's keys are in use on another machine"
  - offer to **re-key this device** (new keys, pair again) or **revoke the other copy**
- Forked batches are quarantined (§8.4).

---

## 4. The BitBook folder

### 4.1 Layout (normative)

```
BitBook/
├── bitbook.toml                         # device-local settings (§15). Not synced. Shared settings live in the self feed.
├── identity/
│   ├── identity.pub                     # bech32m identity public key (text)
│   ├── identity.key.enc                 # optional (§3.4)
│   └── device-key.enc
├── feeds/
│   ├── main/                            # my main feed (audience: all friends)
│   │   ├── profile.md
│   │   ├── devices.json
│   │   ├── audience.json
│   │   ├── presence/<device-endpoint>.json
│   │   ├── authors/<identity>.json      # devices.json of foreign comment/reaction authors (§6.4)
│   │   ├── posts/YYYY/MM/<ULID>.md
│   │   ├── comments/YYYY/MM/<ULID>.md
│   │   ├── reactions/YYYY/MM/<ULID>.md
│   │   ├── edits/YYYY/MM/<ULID>.md
│   │   ├── deletes/YYYY/MM/<ULID>.md
│   │   ├── media/YYYY/MM/<post-ULID>/<filename>
│   │   ├── keys/<epoch>.json            # epoch keys for storage-node encryption (§12.2)
│   │   └── .manifest/<device-signing-key>/{head.json, batches/<seq>.json, snapshots/<seq>.json}
│   ├── self/                            # private state for my own devices only (§7.5)
│   │   ├── audience.json                # members [] (own devices only); carries the topic key (§7.3)
│   │   ├── events/YYYY/MM/<ULID>.json
│   │   ├── progress/<device-endpoint>.json  # each own device's held version vector (§7.5)
│   │   ├── state.json                   # optional compacted snapshot of the events
│   │   └── .manifest/<device-signing-key>/…
│   ├── aud-<name>/                      # additional audience feeds (e.g. aud-close), same structure minus devices/profile/presence/authors
│   ├── mirror-<feed>-<epoch>/           # encrypted mirror feeds for storage nodes (§12.4): devices.json, c/<hash>, index/<seq>, .manifest/
│   └── peers/<identity>/<feed-name>/    # friends' feeds as received (read-only)
├── chats/<friend-identity>/
│   ├── out/                             # my chat outbox to this friend (a feed, §7.4): audience.json, messages/,
│   │                                    #   media/, comments/, reactions/, edits/, deletes/, .manifest/
│   └── in/                              # their chat outbox to me (a feed, received)
└── .local/                              # derived or ephemeral. Safe to delete.
    ├── blobs/                           # iroh-blobs store
    ├── index.db                         # SQLite cache
    ├── friends.json                     # materialized view of the self feed (§4.3)
    ├── invites.json                     # outstanding invite and pairing tokens (§9.2, §3.5)
    ├── quarantine/                      # files that failed verification
    └── logs/
```

- `YYYY/MM` is the UTC year and month of the ULID timestamp.
- **Paths inside a feed** are relative, use `/`, MUST NOT contain `..`, empty segments or a leading `/`, and MUST be at most 255 bytes of UTF-8. File names are limited to `[A-Za-z0-9._-]` plus the ULID and the original file name, sanitized to that set.
- Paths MUST also be **unique ignoring ASCII case** within a feed (macOS and Windows file systems; a receiver keeps none of the paths that clash, E15), MUST NOT use a Windows reserved name as any segment (`CON`, `PRN`, `AUX`, `NUL`, `COM1`–`COM9`, `LPT1`–`LPT9`, with or without an extension, in any case), and no segment may end in `.` or a space. Ops MUST NOT target `.manifest/`, which is written by the daemon only.
- **Kinds and paths (normative):** a batch op's `kind` MUST match its path.

  | `kind` | Path |
  |---|---|
  | `post` · `comment` · `reaction` · `edit` · `delete` | `posts/` · `comments/` · `reactions/` · `edits/` · `deletes/` + `YYYY/MM/<ULID>.md` |
  | `chat` | `messages/YYYY/MM/<ULID>.md` (chat outboxes only) |
  | `profile` | `profile.md` (`main` only) |
  | `media` · `thumb` | `media/YYYY/MM/<post-ULID>/<filename>` |
  | `state` | `devices.json` (`main` and mirror feeds), `authors/<identity>.json` (`main` only, and used to verify comments in every feed, §6.4), `audience.json` (every feed except mirror feeds), `presence/<endpoint>.json` (`main` only), `keys/<epoch>.json` (`main` and `aud-*`), `progress/<endpoint>.json` and `state.json` (`self` only), `readers.json` (mirror feeds only) |
  | `event` | `events/YYYY/MM/<ULID>.json` (`self` only) |
  | `cipher` | `c/<hex>` (the ciphertext's BLAKE3 as 64 lowercase hex characters, never `blake3:`, whose colon Windows paths don't allow) and `index/<seq>` (mirror feeds only, §12.4; erratum E3) |
  | any other kind | `x/<kind>/…` only. Unknown kinds are stored opaquely and not displayed (§17.1). A new kind under `format: 1` MUST use this prefix. |

- **Numbers in paths** (`<seq>`, `<epoch>`) are decimal without leading zeros (erratum E3). Keys in paths (`<identity>`, `<endpoint>`) are their bech32m strings.
- **Content paths** (every kind except `state` and `profile`) are **immutable**: once added, the file never changes, and once removed it's **tombstoned** (§8.3).

### 4.2 Source of truth

- The folder is the source of truth. `.local/` is derived and MUST be rebuildable from the rest of the folder, except for this device's own local records (E18): invites, pairing and recovery sessions, pending device approvals, logs, the list of local purges (below) and the duplicate-device marker (§3.7). Losing them loses only those local decisions, never feed data: purged files are fetched again, and a duplicate device asks again. Read markers are self-feed events (§7.5), not local state.
- **Only the daemon writes to the folder.** The file watcher treats a user's manual changes in `feeds/main` and `aud-*` as edit or delete intents (§6.6). Changes under `peers/` or `chats/*/in/` are local purges.

### 4.3 `.local/friends.json` (derived)

The **self feed (§7.5) is the source of truth** for friends, requests, blocks and audiences. `.local/friends.json` is a materialized view of it, for fast access, and is rebuilt from the self feed whenever it's missing.

```json
{
  "format": 1,
  "friends": [
    { "identity": "bb1q…", "name": "B", "since": "2026-09-24T15:00:00Z",
      "audiences": ["main", "aud-close"], "relay": "https://relay.example.org", "status": "accepted" }
  ],
  "pending_in":  [ { "identity": "bb1q…", "received": "…", "request": { /* FRIEND_REQUEST */ } } ],
  "pending_out": [ { "identity": "bb1q…", "sent": "…" } ],
  "blocked":     [ "bb1q…" ]
}
```

It isn't synced itself. Its content syncs through the self feed. Users SHOULD still back up the whole BitBook folder, or run an own node (§3.6).

---

## 5. Feeds and IDs

### 5.1 Feed names and feed IDs

| Feed | Name | Folder (own) | Audience |
|---|---|---|---|
| Main feed | `main` | `feeds/main/` | all accepted friends (as listed in `audience.json`) |
| Audience feed | `aud-<name>` (`[a-z0-9-]{1,32}`) | `feeds/aud-<name>/` | a chosen subset of friends |
| Chat outbox | `chat-<recipient-identity>` | `chats/<recipient>/out/` | exactly one friend |
| Self feed | `self` | `feeds/self/` | **only the user's own devices** (roles `full` and `node`, never `storage`) |
| Mirror feed | `mirror-<feed>-<epoch>` | `feeds/mirror-<feed>-<epoch>/` | ciphertext for the owner's `storage` devices and the audience of `<feed>` (§12.4) |

```
feed_id = BLAKE3.derive_key("bitbook/v1/feed-id", identity_pubkey_bytes || UTF-8(feed_name))
```

It's shown as 64 lowercase hex characters.

---

## 6. Records (Markdown files)

### 6.1 Common front-matter fields

| Field | Required | Meaning |
|---|---|---|
| `format` | yes | `1` |
| `kind` | yes | `post`, `comment`, `reaction`, `edit`, `delete`, `chat`, `profile` |
| `id` | yes | ULID. It MUST equal the file name stem, except for `profile`. |
| `author` | yes | identity key (`bb1…`) |
| `signer` | yes | the device signing key (`bbs1…`). It MUST be a `full` device of the author that's valid for this record under §3.2 (revocation included). |
| `generator` | no | `<plugin id>/<version>` when the record was created by a plugin (docs/design/plugin-api.md §4). It's informational, and the GUI shows "via <plugin>". |
| `created` | yes | timestamp (claimed by the author) |
| `sig` | yes | last line (§2.5) |

Unknown fields MUST be preserved and ignored.

### 6.2 `post`

| Field | Required | Meaning |
|---|---|---|
| `audience` | yes | feed name where the post lives (`main`, `aud-…`) |
| `attachments` | no | list of attachments (§6.8), at most 32 |

The body is Markdown, at most 64 KiB.

### 6.3 `chat`

It lives in a chat outbox at `messages/YYYY/MM/<ULID>.md`.

| Field | Required | Meaning |
|---|---|---|
| `to` | yes | recipient identity |
| `attachments` | no | §6.8 |

### 6.4 `comment` and `reaction`

| Field | Required | Meaning |
|---|---|---|
| `target` | yes | a block mapping with `author` (`bb1…`) and `id` (ULID) of the post being commented on or reacted to |
| `reaction` | reaction only | one emoji or short string, at most 32 bytes of UTF-8 |

**Delivery (§7.7 of the analysis):**
1. The commenter writes the record into **their chat outbox to the post author**, at `comments/YYYY/MM/<ULID>.md` or `reactions/…`.
2. The post author's daemon verifies it and **copies it unchanged** into the author's own feed, into the same feed as the target post.
3. The daemon also copies the commenter's current `devices.json` to `authors/<commenter-identity>.json`, so audience members who aren't friends with the commenter can still verify the signature.

**Verification of copied comments and reactions:**
- `authors/<identity>.json` lives in the post author's **`main` feed**, even for comments copied into an `aud-*` feed. It MUST be a valid `devices.json` whose `identity` equals `<identity>` in its file name. A comment's `author` MUST have such a file (or be a friend of the receiver).
- A receiver verifies with the **highest-`seq` valid `devices.json`** of the author it holds: its own friend copy or the copied file, whichever is newer. Revocation applies as in §3.2, by **origin**: the post author's `add` op for a copied record (and its snapshot entry) carries `origin: { "feed": <outbox feed ID>, "signer": …, "seq": n }`, the commenter's outbox chain and batch that carried it. If the signer is revoked, the record stays valid only if that `seq` is within its `last_seq` for that outbox feed.
- **The commenter changes their comment** with an `edit` or `delete` record (`target` = their own comment), written to their outbox under `edits/` or `deletes/`. The post author copies it into the same feed exactly like the comment. **Un-reacting** is a `delete` of the reaction.

### 6.5 `profile`

It's located at `feeds/main/profile.md`, and it's the only replaceable record.

| Field | Required | Meaning |
|---|---|---|
| `seq` | yes | increases with every change. The highest valid `seq` wins. |
| `name` | yes | display name, at most 64 bytes |
| `avatar` | no | a path under `media/` in this feed: the author's picture, which readers show for them. The batch that sets it carries the file, like an attachment's. |

The body is the bio, at most 4 KiB.

### 6.6 `edit` and `delete`

| Field | Kind | Meaning |
|---|---|---|
| `target` | both | `{ author, id }` as a block mapping. It MUST be the record author's own record (`target.author` = `author`). |
| `attachments` | edit | the target's attachments after the edit: an edit that keeps some lists them again, and one without `attachments` removes them all (E5) |

- **Edit:** the body replaces the target's body. The latest edit (by ULID) wins. The original file is never modified.
- **Delete:** the body is empty. The batch that adds a `delete` record SHOULD also contain `remove` ops for the target and its media.

### 6.7 Validation

A receiver MUST reject (quarantine) a record if:
- the signature is invalid, or `signer` isn't a `full` device of `author` that's valid for it under §3.2 (revocation included)
- `author` isn't the feed owner. Exceptions: `comment` and `reaction` records copied under §6.4, whose `target.author` MUST be the feed owner, and the commenter's `edit` and `delete` records of those, copied the same way.
- a `post`'s `audience` isn't the name of the feed it's in, or a `chat` isn't in the outbox `chat-<to>` of its author
- its kind doesn't match its path (§4.1)
- `id` isn't a valid ULID, or doesn't match the file name
- size limits (§16) are exceeded

### 6.8 Attachments

```yaml
attachments:
  - path: media/2026/09/01J8Z3X9QKXW7N5TQ4V8R2M6PA/trip.mp4
    thumb: media/2026/09/01J8Z3X9QKXW7N5TQ4V8R2M6PA/thumb.webp
    mime: video/mp4
    size: 1073741824
    file_hash: blake3:…
    blob: hashseq
    hash: blake3:…
    part_size: 33554432
```

- `file_hash` is the BLAKE3 of the whole file. `blob` is `raw` or `hashseq`. `hash` equals `file_hash` for `raw`, and is the hash of the hash-sequence blob for `hashseq`. `part_size` is present for `hashseq` only.

- Files **≤ 256 MiB** MUST use `blob: raw`. Larger files MUST use `blob: hashseq` with `part_size` 32 MiB, where the last part may be shorter. These are **constants of `format: 1`**, not settings.
- After reassembly, the receiver MUST check `file_hash` before writing the file into the folder.
- A `thumb` (WebP, at most 256 KiB) SHOULD be present for images and videos.

---

## 7. Feed state documents

### 7.1 General

State documents are signed JSON (§2.4), signed by a device signing key except `devices.json` (§3.2).
- They're replaced wholesale by a higher `seq`, an integer ≥ 1 (E13). Each has **one writer at a time**:
  - presence and progress documents: their own device
  - `profile.md`, and a chat outbox's `audience.json` (E12): any `full` device (the user's last edit wins)
  - `devices.json`: identity-key holders (§3.2)
  - the **shared state documents** `audience.json` (except a chat outbox's), `keys/<epoch>.json`, `state.json` and mirror feeds' `readers.json`: the primary device (§3.2.1, which also defines which one is current).
- **Tie-break (deterministic):** with equal `seq`, the document whose `signer` string (bech32m, compared byte-wise) sorts **higher** wins. `devices.json` has its own rule (§3.2).
- Two documents with the same `seq` **and** the same `signer` whose **payloads** (§2.4) differ are a fork by one device. Both are quarantined, the previously held document stays in effect, and the user is warned (§3.7). Different bytes with the same payload aren't a fork: keep the first seen.

### 7.2 `devices.json`

See §3.2.

### 7.3 `audience.json`

Every feed has one, at its root. It's visible only to the feed's audience.

```json
{
  "format": 1, "type": "audience", "feed": "main", "owner": "bb1q…", "seq": 12,
  "time": "2026-09-25T10:00:00Z",
  "members": ["bb1q…", "bb1q…"],
  "mesh": true,
  "epoch": 3,
  "topic_key": "<32 random bytes b64u>",
  "signer": "bbs1q…", "sig": "ed25519:…"
}
```

- It's a shared state document: **only the primary signs it** (§3.2.1), from its folded self state (§7.5). A chat outbox's is the exception (§7.4).
- `members` MUST contain every identity allowed to read the feed, **sorted byte-wise by the bech32m string**, with no duplicates. For a chat outbox it's exactly the recipient. For `self` it's `[]`, because the audience is the owner's own `full` and `node` devices. Both have `mesh: false` and `epoch` `0`, and aren't mirrored.
- `mesh: false` forbids mesh serving of this feed (§11.3).
- `epoch` is used by encryption (§12). **Epoch 0 means the feed is never mirrored and has no epoch keys** (chat outboxes and `self`). An audience feed (`main`, `aud-*`) SHOULD start at epoch 1; a primary that finds one at epoch 0 MUST move it to a new epoch (1) before it writes its epoch keys (1.2).
- **`topic_key`** keys the feed's gossip topic (§9.4), so only members can compute it. **Removing a member MUST set a new random `topic_key` and a new `epoch`.** A new `topic_key` SHOULD also come with every other new `epoch`.
- `time` is informational: when this version was written.
- Every feed has an `audience.json` except mirror feeds (§12.4).

### 7.4 Chat outboxes

A chat outbox is a feed named `chat-<recipient>`. Its only audience member is the recipient, as its `audience.json` says (§7.3). It contains `messages/`, and `comments/`, `reactions/`, `edits/` and `deletes/` for §6.4.

Every one of the user's devices writes its own chain into the same outbox (§8.3). The user's other devices replicate both outboxes of each chat (their own `out/` and the friend's `in/`), so a conversation continues seamlessly across desktop, laptop and phone.

**The outbox's `audience.json` (normative, E12)** never changes: the recipient, `mesh: false`, epoch 0. So it isn't shared state. Whichever `full` device starts the outbox (sends the first message or comment there) signs it at `seq` 1, and versions resolve as §7.1 says for a single writer: higher `seq`, then the higher `signer`. Two devices that start the outbox at once converge on one version, and so on one `topic_key`.

### 7.5 Self feed

The self feed synchronizes the user's **private state** between their own devices. Several devices may change this state at the same time, so it's stored as an **event log**, not as replaceable documents. That way concurrent changes never overwrite each other.

**Event file:** `events/YYYY/MM/<ULID>.json`. It's signed JSON (§2.4) by the writing device's signing key.

```json
{ "format": 1, "type": "self-event", "id": "<ULID>", "signer": "bbs1q…", "time": "…",
  "event": "friend.accepted",
  "data": { "identity": "bb1q…", "name": "B", "relay": "https://…", "audiences": ["main"] },
  "sig": "ed25519:…" }
```

| `event` | `data` | Merge rule |
|---|---|---|
| `friend.request_received` | `identity`, `request` (the `FRIEND_REQUEST` body) | per identity, the latest by ULID. It's **pending** while no deciding event (`friend.accepted`, `rejected`, `removed` or `blocked`, never `unblocked`, E16) for that identity has a later ULID. |
| `friend.request_sent` | `identity` | per identity, the latest by ULID. It's **pending_out** under the same rule as above. |
| `friend.accepted` | `identity`, `name`, `relay`, `audiences` | per identity: the **latest event by ULID wins** among `accepted` / `rejected` / `removed` / `blocked` / `unblocked` (`unblocked` leaves the identity neither friend nor blocked) |
| `friend.rejected` · `friend.removed` · `friend.blocked` · `friend.unblocked` | `identity` | same, latest by ULID wins |
| `audience.created` · `audience.deleted` | `name` | latest by ULID wins, per audience name |
| `audience.member_added` · `audience.member_removed` | `name`, `identity` | latest by ULID wins, per (audience, identity) |
| `audience.mesh` (E11) | `name` (`main` or an `aud-*`), `mesh` (a boolean) | latest by ULID wins, per audience name. An audience without one is mesh-served (`mesh: true`). |

**Audience feeds (normative, E11):** the primary writes each audience's `audience.json` from the fold: `members` as below, `mesh` from the latest `audience.mesh` (default `true`). An `aud-*` feed starts with the first `audience.created`. Once its latest existence event is `audience.deleted`, the primary publishes its `audience.json` with no members, so nobody receives anything new there; what was already published stays. Removing the members gives it a new `epoch` and `topic_key` (§7.3); an audience that had none keeps them (E16).

**Audience membership (normative):** `friend.accepted` counts as an `audience.member_added` (with its own ULID) for every audience it lists. `friend.removed` and `friend.blocked` count as an `audience.member_removed` for every audience. `main`'s members are exactly the accepted friends. An `aud-*` feed's members are the accepted friends whose latest (audience, identity) event is an add, provided the audience's latest `audience.created`/`deleted` event is a create.
| `read.marker` | `feed` (feed_id), `upto` (ULID) | **maximum** `upto` wins (monotonic) |
| `setting.set` | `key`, `value` (a string, integer, boolean, or array of strings) | latest by ULID wins, per key, among the events with a valid value for a key marked *shared* in §15 (E16). An event for a device-local key or with an invalid value takes no part, so the previous value stays. An event for a key the reader doesn't know is kept like an unknown event. |

- **State** is the fold of all events in ULID order (ties broken by `signer`), using the rules above. Unknown events MUST be preserved and ignored.
- **Monotonic ULIDs:** a device writing an event MUST give it a ULID greater than that of every event it holds with the same merge key, pending ones included, raising the time part above its clock if needed. The friend status events of an identity share a key with that identity's `audience.member_*` events, because they count as membership changes (E16). Events with other keys never move it, so one far-future event doesn't hold back the rest. Receivers MUST keep an event whose ULID time is more than 24 h ahead of their clock pending (not folded) until that time. So a device with a fast clock can't lock a friend's status.
- **Compaction:**
  - Progress and completeness use **version vectors**: `held` maps each own device's self-feed chain (its `signer`) to the highest batch `seq` of that chain the device holds with no gaps, counting from the chain's start or from a snapshot the device started from.
  - Pending events (more than 24 h in the future) are never folded into `state.json` and never pruned. Pruned events are removed with `remove` ops, so they're tombstoned (§8.3).
  - The primary MAY write `state.json`, a shared state document (§3.2.1):
    ```json
    { "format": 1, "type": "self-state", "seq": 4, "held": { "bbs1q…": 17, "bbs1q…": 3 },
      "events": [ { "origin": { "signer": "bbs1q…", "seq": 17 }, "event": <event> }, … ],
      "signer": "bbs1q…", "sig": "ed25519:…" }
    ```
    - `held` is covered by the events it folds: the events in each chain up to `held[chain]`, which the writer MUST hold.
    - `events` holds, as complete signed event objects in ULID order, **the winning event for every merge key** among those events, plus **every** unknown event among them. A request event is kept only while it's still pending. Because of the membership rules above, it also keeps (E16): each identity's latest deciding event (a request that arrives later with an earlier ULID still loses to it) and latest `friend.removed` or `friend.blocked`, and the winner of every (audience, identity) pair, counting the virtual adds and removals.
    - Each `origin` is the chain and batch `seq` that added the event, carried over unchanged (§3.2 revocation checks it).
    - Folding `state.json`'s events, then every event in a chain beyond `held[chain]`, gives exactly the state of folding all events.
    - Receivers verify each embedded event's signature.
    - A new `state.json`'s `held` MUST be ≥ the previous one's for every chain.
  - Each own `full` and `node` device keeps a **progress document** at `progress/<its endpoint>.json` in the self feed, never in a friend-visible feed:
    ```json
    { "format": 1, "type": "self-progress", "endpoint": "bbe1q…", "seq": 9, "time": "…",
      "held": { "bbs1q…": 17, "bbs1q…": 3 }, "signer": "bbs1q…", "sig": "ed25519:…" }
    ```
    `endpoint` and `signer` MUST be the same `devices.json` entry, and the path MUST match `endpoint`.
  - **Pruning:** an event that chain `c` added at `seq` `k` MAY be pruned only when `k ≤ held[c]` both in the latest progress document of **every** non-revoked own `full` and `node` device and in the current `state.json`. A device whose progress document is unknown, or that doesn't list a chain, blocks pruning of that chain. Every device can check this exactly from what it holds.
- **Relationship to feeds:** accepting a friend writes `friend.accepted` **and** updates `audience.json` of the affected feeds. `audience.json` stays the authority for access control (§11), and the self feed is the authority for the user's *intent*.
- **Reconciliation:** only the primary turns intent into access control. It folds the self feed and writes every `audience.json` (and epoch keys) to match. Other devices never write them, so there's nothing to reconcile between devices: a stale device can't undo a removal, because it can't publish audience state at all. When the primary learns of a revoked device, it re-folds without that device's invalid events (§3.2), which undoes a thief's requests as far as the retained events allow. Because pruned events can't be restored, the primary SHOULD NOT prune events younger than 30 days.

---

## 8. Manifests: batches, chains, heads, snapshots

### 8.1 Batch

It's stored at `.manifest/<signer>/batches/<seq>.json` and is itself a raw blob.

```json
{
  "format": 1,
  "type": "batch",
  "feed": "<feed_id hex>",
  "owner": "bb1q…",
  "signer": "bbs1q…",
  "seq": 124,
  "prev": "blake3:…",
  "time": "2026-09-24T14:32:05Z",
  "snapshot": null,
  "ops": [
    { "op": "add", "path": "posts/2026/09/01J8Z3X9QKXW7N5TQ4V8R2M6PA.md", "hash": "blake3:…", "size": 812, "kind": "post" },
    { "op": "add", "path": "media/2026/09/01J8Z3X9QKXW7N5TQ4V8R2M6PA/thumb.webp", "hash": "blake3:…", "size": 18344, "kind": "thumb" },
    { "op": "add", "path": "media/2026/09/01J8Z3X9QKXW7N5TQ4V8R2M6PA/trip.mp4", "hash": "blake3:…", "size": 1073741824,
      "kind": "media", "blob": "hashseq", "part_size": 33554432 },
    { "op": "remove", "path": "posts/2026/08/01J7Q2W4E6R8T0Y2V4X6Z8P0AS.md" }
  ],
  "sig": "ed25519:…"
}
```

- **`kind`** is one of `post`, `comment`, `reaction`, `edit`, `delete`, `chat`, `profile`, `media`, `thumb`, `state`, `event` (self-feed events, §7.5) and `cipher` (mirror feeds, §12.4), or any other kind under `x/<kind>/` (§4.1, §17.1). It MUST match the path.
- **Op fields:** `add` has `path`, `hash`, `size` and `kind`, plus `blob: "hashseq"` and `part_size` for hash sequences only (a raw blob has neither), and `origin` for records copied from a friend's outbox (§6.4). `remove` has `path`, plus `seq` when the path is a state document (it removes the versions with that `seq` or lower). **Ops apply in list order.**
- **Chains:** `seq` starts at 1 per (feed, signer), and `prev` is `null` for seq 1. Each subsequent batch MUST have `seq = prev.seq + 1`, and `prev` MUST be the BLAKE3 hash of the previous batch's bytes.
- **`add`** creates a path, or replaces it for state documents and `profile.md`. Content records MUST NOT be replaced.
- **`remove`** deletes a path.
- **Snapshots:** `snapshot` is `null` for a normal batch. A snapshot batch has `"snapshot": { "manifest": "blake3:…", "size": <bytes>, "count": <number of files entries> }` and **empty `ops`**.
  - The **manifest** is a raw blob at `.manifest/<signer>/snapshots/<seq>.json`: the JCS canonical form (§2.4) of `{ "files": [<add op>, …], "removed": [<path>, …] }`.
    - `files` lists the **complete current file set** of the feed as this signer knows it (merged over all the owner's chains), sorted by `path` (byte-wise), with no duplicates. Each entry is an `add` op plus **`origin`**: `{ "signer": …, "seq": n }`, the chain and batch that first added that version. It's carried over unchanged by later snapshots, and it's what §3.2 revocation checks. When several valid origins carry the same version, the snapshot lists the lowest by (`feed`, absent first; then `signer` string; then `seq`), so every signer lists the same one (E17).
    - `removed` lists, sorted by path, every **explicit removal** the signer knows (§8.3): a content path as a string, or `{ "path": …, "seq": n }` for a state document. That way tombstones survive when old batches are pruned. Local retention prunes (§13) are never listed.
    - A path MUST NOT appear in both. A state document listed in `files` leaves out its removal: the listed version has a higher `seq` than every removed one, so it wins anyway (E17).
    - It's at most 256 MiB and 1,000,000 entries in total, so snapshots aren't bound by the batch limits (§16).
  - Authors SHOULD write a snapshot every `snapshot_interval_days` (default 30), and after retention prunes their own history.
  - **Omission from a snapshot isn't a removal.** Only explicit `remove` ops remove files at receivers.

### 8.2 Head

It's stored at `.manifest/<signer>/head.json`.

```json
{ "format": 1, "type": "head", "feed": "<feed_id>", "owner": "bb1q…", "signer": "bbs1q…",
  "seq": 124, "batch": "blake3:…", "last_snapshot": 118, "audience": "blake3:…", "time": "…",
  "sig": "ed25519:…" }
```

- `audience` is the hash of the feed's current `audience.json` (§7.3). It's `null` for mirror feeds (§12.4) and for the presence-only chains of `storage` devices, which never see `audience.json`.
- `last_snapshot` is the `seq` of this chain's most recent snapshot batch, or `null` if the chain has none yet.

### 8.3 Feed state

A feed's state is the **merge of all its chains**: one per device allowed to write that feed (§3.2). The merge is order-independent:
- **Content paths** (§4.1) form a set. A path is present if some valid batch or snapshot added it and it isn't tombstoned.
  - A `remove` op, or a snapshot's `removed` entry, **tombstones** a content path permanently for that feed. A later `add` of that path (from any chain, including snapshots) MUST be ignored. Receivers keep tombstones in their derived state. A receiver's own retention prunes (§13) act like tombstones **locally only**: it doesn't re-fetch them, and it never lists them in `removed`.
  - Two valid `add`s of the same content path with **different hashes** are a conflict. The receiver keeps neither, quarantines both, and warns.
- **State documents and `profile.md`** are resolved as §7.1 and §3.2.1 say, whichever chain carried them: by `seq` and the tie-break, and for shared state documents as §3.2.1 says. A `remove` of a state document path with `seq: n` (as an op, or as a snapshot `removed` entry) removes every version with `seq ≤ n`, from any chain. A later version with a higher `seq` is valid again.

### 8.4 Receiver rules

A receiver MUST:
1. Verify the head and batch signatures, and that `signer` is a device of `owner` allowed to write this feed (§3.2, including revocation limits and role rights).
   - The head's and batch's `feed` MUST equal the feed ID of the feed being synced (from its owner and name, §5.1), and `owner` MUST be that feed's owner. Anything else MUST be rejected, whoever relayed it. That stops content from one feed being passed off as another's.
2. Verify the hash chain from its last known batch to the new head.
   - If it's behind by more than the author retains, it MAY start from `last_snapshot`.
   - It MUST NOT accept a batch whose `seq` it already holds with a different **payload** (§2.4). That's a **fork**: quarantine it, and flag the device to the user.
3. Enforce limits (§16) and path rules (§4.1).
4. Fetch blobs according to the media policy (§14). Records and state documents are always fetched.
5. Write a file into the folder only after its hash (and `file_hash` for hash sequences) has been verified.

---

## 9. Network protocol `bitbook/1`

### 9.1 Transport

- **Iroh QUIC** connections between endpoint keys. BitBook uses iroh 1.7.0 (1.2.0 until 1.5.3); every 1.x version speaks the same protocol.
- **ALPNs:**
  - `bitbook/1`: BitBook request/response messages (this section)
  - the iroh-blobs ALPN: blob transfer (§11)
  - the iroh-gossip ALPN: announcements (§9.4)
- **Messages:** one request and one response per bidirectional stream. Each message is a **UTF-8 JSON object, at most 1 MiB**, framed with a 4-byte big-endian length prefix.
- Messages aren't signed themselves. The sender is authenticated by its endpoint key, and embedded documents carry their own signatures.
- **Message shape (normative):**
  - Every message is a JSON object with a `type` member (the message name below) and the fields its row lists. Unknown fields MUST be ignored.
  - Embedded signed JSON documents (`devices`, `head`, and so on) are embedded **as JSON objects**. The receiver verifies them over their canonical form (§2.4), and stores that canonical form.
  - `profile` is the complete text of `profile.md` as a JSON string.
  - `identity_key` is the 32-byte identity seed as base64url.

### 9.2 Invites (face to face)

An invite is shown as a QR code containing the URI `bitbook:invite?d=<base64url(JSON)>`:

```json
{ "format": 1, "type": "invite", "identity": "bb1q…", "name": "A",
  "endpoints": ["bbe1q…"], "addrs": ["192.168.1.20:41641"], "relay": "https://relay.example.org",
  "token": "<16 random bytes b64u>", "expires": "2026-09-25T14:32:00Z" }
```

- The invite isn't signed. Its authenticity comes from the physical, face-to-face scan.
- The token is single-use and stored in `.local/invites.json`. It expires after 24 hours by default.
- **Fields (normative, E8):** `d` is unpadded base64url (§2.2) of a JSON object, written in canonical form (§2.4) and parsed strictly (no duplicate keys). Unknown fields MUST be ignored.
  - `identity`: a `bb1…` key. `name`: 1 to 64 bytes of UTF-8, as a profile name (§6.5).
  - `endpoints`: 1 to 16 `bbe1…` keys of the inviter's devices. `addrs`: 0 to 16 direct addresses as `ip:port` (IPv6 in brackets).
  - `relay`: an `https://` URL, or `null` or absent when the inviter has none.
  - `token`: exactly 16 bytes. `expires`: an RFC 3339 time (§2.2).
  - Readers MAY refuse a URI longer than 4096 characters (a QR code can't carry much more).
- Test vectors: `encodings.json` → `invite`.

### 9.3 Messages

| Type | Direction | Fields | Response |
|---|---|---|---|
| `FRIEND_REQUEST` | invitee → inviter | `token`, `devices` (the invitee's identity-signed `devices.json`), `profile` (the text of `profile.md`), `relay` (the invitee's relay URL or `null`), optionally `addrs` (the invitee's direct addresses, as in an invite) | `FRIEND_PENDING` (no fields) or `ERROR` |
| `FRIEND_ACCEPT` | inviter → invitee (after the user approves) | `devices`, `profile`, `audiences` (feed names the invitee may read), `relay` | `FRIEND_ACCEPT_ACK` with `audiences` (the feed names the inviter may read) and `relay` |
| `FRIEND_REJECT` | inviter → invitee (optional) | `devices` (so the invitee can bind the sender, see below) | `OK` (no fields) |
| `UNFRIEND` | either way (optional courtesy) | none | `OK` |
| `HEADS_QUERY` | any friend or own device | `owner` (the feed owner's identity) and `feeds`: a list of `feed_id`, or `null` for **every** feed of that owner the responder may serve to the requester. Optionally `news` (1.6): `true` when the sender has something the responder can't have heard of by gossip (§9.4) | `HEADS`: `feeds`, a list of `{ "name": <feed name>, "feed_id": …, "heads": [<head>, …] }` with **every chain's** latest head, **only** for feeds the requester may read (§11). Others are silently omitted. Optionally `seen` (1.3): the `ip:port` the query arrived from, when it came over a direct path (§9.5). |
| `DEVICE_ANNOUNCE` | new, unknown device of a friend (§3.6) | `devices` (a higher `seq`, identity-signed) | `OK`: the receiver asks its user to approve. Or `DEVICES_CURRENT` with `devices`, the receiver's held `devices.json`, if it's the same or a higher `seq`. |
| `DEVICE_CLAIM_REQUEST` | existing own device → new device (§3.5) | `token`, `identity` | `DEVICE_CLAIM` with `claim` (§3.2), or `ERROR` |
| `DEVICE_PAIR` | existing own device → new device (§3.5) | `token`, `identity`, `devices` (the new identity-signed `devices.json` including the new device), `role`, optionally `identity_key` (only on explicit user choice) | `PAIR_ACK` (no fields) once the new device has stored it (the user confirmed the code before `DEVICE_CLAIM`, §3.5 step 3, E14), or `ERROR` |
| `INTRODUCE` (1.3) | a device → a device of a mutual friend (§9.5) | `identity`: the friend to be introduced to | `INTRODUCED` with `addrs`: the addresses (`ip:port`, at most 16) at which the introducer sees that friend's device that accepted, or `ERROR` |
| `INTRODUCTION` (1.3) | the introducer → a device of that friend (§9.5) | `identity`, `endpoint`: who asked, and from which device; `addr`: the `ip:port` the introducer sees that device at | `OK` once the receiver has accepted and started to dial, or `ERROR` |
| `ERROR` | response | `code`, `message` | none |

**Rules for unknown endpoints (not on the allowlist):**
- They MAY open only `bitbook/1`, and MAY send exactly one message:
  - `FRIEND_REQUEST`, with a valid unexpired invite token
  - `DEVICE_ANNOUNCE`, whose `devices` MUST be signed by the identity key of an existing friend
  - `DEVICE_CLAIM_REQUEST` and then `DEVICE_PAIR` (one message per stream), only to a device in pairing mode, with its valid unexpired pairing token
  - `FRIEND_ACCEPT` or `FRIEND_REJECT` for a `pending_out` entry (an invite this node scanned and sent a `FRIEND_REQUEST` for), from any endpoint that the embedded `devices` lists, signed by that invite's `identity`. That's how the inviter's reply reaches the invitee before they're friends, from whichever of the inviter's devices sends it.
- Anything else MUST close the connection. Nodes MUST rate-limit these attempts.

**From an existing friend (1.5.1):**
- `UNFRIEND` counts only from a non-revoked `full` or `node` device in the held `devices.json`, never from a `storage` device (§11.2).
- A `FRIEND_REQUEST` whose `devices` names a device the held list doesn't is no approval of that device, whatever token it carries: the receiver asks its user, as for `DEVICE_ANNOUNCE`, and replaces the held list only then, and only with a valid successor (§3.2).

**Binding the connection to the documents:** for `FRIEND_REQUEST`, `FRIEND_ACCEPT`, `FRIEND_REJECT`, `DEVICE_ANNOUNCE` and `DEVICE_PAIR`, the receiver MUST check that the connection's authenticated remote endpoint key appears in the embedded `devices` document, and that the document is validly signed by its identity key. Otherwise it MUST reject the message with `not_allowed`. For `FRIEND_ACCEPT` and `FRIEND_REJECT`, the `devices` identity MUST also equal the `identity` in the scanned invite. That stops a third party from answering on the inviter's behalf.
- **Enforcement (V1):** these rules are enforced by an `EndpointHooks::after_handshake` hook, which sees the remote endpoint ID and ALPN. Unknown endpoints are accepted only on `bitbook/1`, and the `bitbook/1` handler then applies the one-message rule.

**Friend confirmation code** (THREAT_MODEL A2):
```
code = 6-digit code (§2.3) of BLAKE3.derive_key("bitbook/v1/friend-code", inviter_identity || invitee_identity || token)
```
- After sending `FRIEND_REQUEST`, the invitee's device shows this code.
- The inviter's pending-request screen shows it too, and the inviter SHOULD approve only after comparing the two codes face to face.
- This stops someone who photographed the invite QR from being approved under a friend's name.

**Error codes:** `bad_request`, `invalid_token`, `expired_token`, `not_allowed`, `too_large`, `rate_limited`, `internal`. Instead of answering `too_large` or `rate_limited`, a node MAY reset the stream or close the connection, and the sender treats that as the same error (E14).

**Learning about feeds:** the feeds a friend may read change over time (for example a new `aud-*`). Nodes MUST send `HEADS_QUERY` with `feeds: null` for each friend's identity when they connect, and at least with every anti-entropy round (§9.4). The `name`s in the answer are the feeds to follow.

### 9.4 Gossip

```
topic_id = BLAKE3.derive_key("bitbook/v1/gossip-topic", feed_id (32) || topic_key (32))
```

`topic_key` comes from the feed's current `audience.json` (§7.3), which only the audience can read, and it changes when a member is removed. So the topic can't be computed by a friend outside the audience, or by a removed member. Nodes SHOULD also refuse gossip neighbours whose identity may not read the feed, where the gossip implementation allows it.

- Nodes join the topics of feeds they may read. The bootstrap peers are the feed owner's devices and the known mesh peers.
- **Message:** `{ "type": "HEAD_ANNOUNCE", "head": <head> }`, at most 4 KiB.
- Receivers verify the head (§8.4) before acting on it.
- Gossip only happens over friends-only connections (§11.1), so knowing a `topic_id` alone gives no access to anyone who isn't a friend. When `topic_key` changes, nodes leave the old topic and join the new one.
- **Gossip is best effort** (V8: 12 of 15 runs delivered 100%, and one run 78.5%), so **anti-entropy is mandatory**. Every node MUST send `HEADS_QUERY` for the feeds it follows:
  - to at least 2 connected friends who may read the feed (preferring the feed owner's devices)
  - **every 5 minutes ± 60 s of random jitter**
  - **immediately after (re)connecting** to a friend

  Heads learned this way are handled exactly like gossiped heads. Delivery is therefore **eventually complete**, and gossip only lowers latency.
- **News (1.6):** a reader can't be in a topic it doesn't know: that of a feed that's new to it (a first chat message or comment starts an outbox, §7.4; an audience it was added to) or of a feed whose `topic_key` changed. Without more, it would find out in its next round.
  - The device that publishes such an `audience.json` SHOULD send every reading device (`full`, `node`) of those readers, and the owner's other reading devices if the topic is new, a `HEADS_QUERY` with `news: true` (`feeds` MAY be empty), after the batch can be fetched. It SHOULD do the same for a new friend once it lets them in (§9.3).
  - A device that gets `news: true` from a friend's or an own device answers as usual and SHOULD then send that same device a `HEADS_QUERY` with `feeds: null`. It MUST bound how often: one question to a device at a time is enough. Any other value than `true` counts as absent.
  - **Neighbours:** when a device of a feed's owner becomes a gossip neighbour in that feed's topic (also again, after a restart), the reader SHOULD ask that device once more, and when the first neighbour in a topic it just joined is someone else's, the owner. What was published between its last question and then was announced to others only.


### 9.5 Seen addresses and introductions (1.3)

Two devices behind home routers can't reach each other unless one learns the other's public address and both send to
each other at about the same time. A relay (§10.1) does both; friends can too, without one:

- **Seen addresses.** A device answering `HEADS_QUERY` over a direct path MAY add `seen`, the `ip:port` the query came
  from: the asker's address as the internet sees it. A device MAY advertise an address that a friend's device reported
  as `seen` within the last hour among its own direct addresses, in presence `addrs` (§10.3) and invites (§9.2); it
  MUST NOT publish it anywhere else (the DHT holds the relay only, §10.1). A device advertises at most 4 such addresses,
  the most recently reported first.
- **Introductions.** When a device B can't reach any device of its friend A, it MAY send `INTRODUCE` with `identity` A
  to a device C of a friend who is also A's friend (a mesh peer, §11.3).
  - C MUST answer `not_allowed` unless both B's identity and A are its accepted friends and B's query came over a direct
    path (C must see B's address). Otherwise C sends `INTRODUCTION` (`identity` B, `endpoint` B's device, `addr` where
    C sees it) to A's reachable `full`/`node` devices, one at a time, and answers B with `INTRODUCED`: `addrs` holds
    where C sees each device that answered `OK` (empty if none did).
  - A's device MUST answer `not_allowed` unless `identity` is its accepted friend and `endpoint` a non-revoked `full`
    or `node` device in that friend's device list. Otherwise it answers `OK` and, within 2 seconds, starts sending
    `HEADS_QUERY` to `endpoint` at `addr`, repeating for up to 20 seconds until it gets an answer.
  - On `INTRODUCED`, B sends `HEADS_QUERY` to A's device at the given `addrs`, repeating likewise.
  - **Addresses go only between friends who chose it:** B's address reaches A because B asked to be introduced to A;
    A's address reaches B only after A accepted. C learns only that B looked for A, both its friends.
  - Rate limits: a device answers at most 6 `INTRODUCE` a minute from each friend, and accepts at most 6 `INTRODUCTION`
    a minute from each friend. Beyond that it answers `rate_limited`.
- This works where both routers keep one public port per local port whoever is sent to (endpoint-independent mapping,
  most home routers). Where either side's router changes the port per destination (symmetric NAT, some mobile and
  carrier networks), only a relay helps.

---

## 10. Finding peers

### 10.1 Iroh configuration (normative)

- The endpoint MUST be built from **`presets::Minimal`**: iroh's empty builder plus the mandatory TLS crypto provider, with **no n0 DNS lookup and no n0 relays**. `Builder::empty()` alone can't bind (V1).
- Friends-only access MUST be installed as an `EndpointHooks::after_handshake` hook (§9.3, §11.1), plus blob-protocol interception (§11.2).
- **Relays:** `RelayMode::Custom`, listing only the relays configured by the user, plus friends' relays learned from `FRIEND_ACCEPT`, the ack, and presence. A friend's relay or address that can't be used is left out without giving up the others, and so is a relay of n0's, whoever names it. A node MAY limit how many relays it takes from each friend (1.5.1).
- **Address lookup:**
  - Mainline DHT with the default `relay_only` address filter. This never publishes IP addresses, and publishes nothing at all without a relay (V4). Publishing can be turned off (`dht_publish = false`).
  - **DHT bootstrap:** nodes SHOULD bootstrap the DHT from reachable friends' nodes (their presence documents' `dht` addresses, §10.3), and MAY fall back to the public Mainline bootstrap servers (`network.dht_public_bootstrap`, default `true`). Those servers learn the node's IP address (THREAT_MODEL A5, TODO D6).
  - **mDNS** (`network.mdns`, device-local, THREAT_MODEL A4b). Queries carry no endpoint ID, but announcements carry the endpoint ID and local addresses to the whole LAN, so:
    - `"trusted"` (**default**): **browse on every network**, and **announce only while the device's current network is trusted**
    - `"always"`: browse and announce on every network
    - `"off"`: neither
  - **Trusted networks** are identified by a *network fingerprint*: `hex(first 16 bytes of BLAKE3.derive_key("bitbook/v1/lan-fingerprint", gateway_mac))`, where `gateway_mac` is the 6-byte link-layer address of the default gateway on the interface that holds the default route. The user marks the current network as trusted, and the fingerprints are stored device-locally in `network.mdns_trusted`. If the gateway's address can't be determined (no default route, some VPNs), the network is untrusted.
  - When the network changes, the node re-evaluates and switches announcing on or off (rebuilding its address-lookup services). Invites and pairing codes carry direct addresses (§9.2, §3.5), so meeting face to face never depends on mDNS announcing.
- Nodes MUST NOT contact any n0-operated service.

### 10.2 Lookup order

1. mDNS (only finds peers that announce, see §10.1)
2. last known direct addresses
3. addresses from friends' presence documents
4. DHT (which yields the home relay)
5. connect via the relay, and let Iroh upgrade to a direct connection
6. an introduction through a mutual friend's reachable device, when nothing above reached the friend (§9.5, 1.3)

### 10.3 Presence

It's stored at `feeds/main/presence/<device-endpoint>.json`, one per device, and signed by that device's signing key.

```json
{ "format": 1, "type": "presence", "owner": "bb1q…", "endpoint": "bbe1q…", "seq": 301,
  "time": "…", "addrs": ["203.0.113.7:41641", "[2001:db8::7]:41641"], "relay": "https://relay.example.org",
  "instance": "<16 random bytes b64u, new at every start>", "dht": ["203.0.113.7:41700"],
  "signer": "bbs1q…", "sig": "ed25519:…" }
```

- `instance` is used for duplicate-device detection (§3.7). `relay` is a URL or `null`.
- **`dht` (optional, E10):** the addresses (`ip:port`, at most 16) of the device's Mainline DHT node, which listens on another port than the endpoint. Friends use them to bootstrap the DHT (§10.1). Absent when the device runs no DHT node. Like `addrs`, they reach friends only. Test vectors: `documents.json` → `a-presence-laptop-2.json`.
- **Binding (normative):** a presence document is valid only if `owner`'s current `devices.json` has one non-revoked entry whose `endpoint` equals `endpoint` **and** whose `signing` equals `signer`, and its path is `presence/<endpoint>.json`. A `node` or `storage` device carries it in its own presence-only chain (§3.2).

- It's updated when addresses change, at most once per 5 minutes.
- **Direct IP addresses are shared only here**, never on the DHT. An implementation MUST keep its networking library from telling them to anyone else (1.5.3): not to a stranger who connects, not by answering a stranger's request for a direct connection, and not through gossip, which reaches friends of friends. Between friends, connections may exchange them as QUIC NAT traversal does. `addrs` MAY include addresses friends reported as
  `seen` (§9.5).

---

## 11. Access control

### 11.1 Connections

A node MUST accept a connection on the blobs and gossip ALPNs only from endpoint keys of:
- its own non-revoked devices, and
- non-revoked devices of **accepted** friends, and
- during a recovery, the endpoints of the invites scanned for it, until that friend's decision is known (§3.6 step 3, E14).

Connections whose remote endpoint ID is unknown (`None`) MUST be rejected. Unknown endpoints are limited to §9.3.

### 11.2 Blob requests

A node MUST serve a blob only if:
- the requester is one of the node's own devices with role `full` or `node`, **or**
- the blob belongs to a feed (own, or received with mesh allowed) whose current audience includes the requester's identity, and the requester's role isn't `storage`, **or**
- the requester has role `storage`, belongs to the same owner as the feed, and the blob belongs to one of that owner's **mirror feeds** (§12.4).

**A device with role `storage`, whether it's the owner's or a friend's, MUST NOT be served anything except its own owner's mirror feeds.** Each mirror feed carries the owner's current `devices.json` as its only plaintext file (§4.1), so the storage node can check signers, and `readers.json` (§12.4) is its allowlist. That covers heads, batches and blobs over every protocol (§9.3, §9.4, §11.2).

It MUST reject other requests with `AbortReason::Permission`. The sidecar maps `connection_id → endpoint → identity` (analysis §5.4). **Push requests MUST be disabled.**

### 11.3 Mesh

A node MAY serve friend X's feed data (heads, batches, blobs) to requester R only if **all** of these hold:
1. R is an accepted friend of the node
2. R is in the latest verified `audience.json` of that feed
3. that `audience.json` has `mesh: true`

A friend's feeds held here MAY also be served back to that friend's own `full` and `node` devices, whatever `mesh` says: it's their own data, and a recovered device restores from it (§3.6 step 4, E14).

Chat outboxes are never mesh-served to third parties. They're served by the owner's `full` and `node` devices to the recipient and to the owner's other devices, and a recipient's `full` and `node` devices serve a received outbox to each other, so every device of both people has the whole conversation.

### 11.4 Self feed

The self feed MUST be served **only to the owner's own non-revoked devices** with role `full` or `node`. It MUST NOT be mesh-served, MUST NOT be served to friends, and MUST NOT be given to `storage` nodes. Its `topic_id` MUST only be joined by own devices.

### 11.5 Local APIs

The daemon's local APIs (GUI and CLI, the sidecar API, and the plugin API) MUST be reachable **only by the same OS user**, and never from the network:
- **Linux and macOS:** a Unix domain socket in a per-user runtime directory (the directory at mode 0700, the socket at 0600).
- **Windows:** a named pipe whose ACL grants only the current user.
- **The sidecar** is the daemon's child process. The daemon gives it a per-launch session token and the device's endpoint key on its **stdin** (never over the socket), and the sidecar rejects every call without that token, because plugins run as the same OS user (the sidecar API, `sidecar.proto`). Only the endpoint key reaches the sidecar, never the identity or signing keys.
- **Plugins** (analysis §9.1) authenticate with a per-plugin token. Sandboxed plugins receive their socket bind-mounted or as a pipe granted to their AppContainer (V12).

---

## 12. Per-audience encryption (storage nodes)

Encryption at rest is used **only for replicas held by devices with role `storage`** (semi-trusted, for example a rented VPS). Friends, and the owner's `full` and `node` devices, receive plaintext over authenticated TLS. They're the intended readers (§11). The construction follows the "data encryption" model studied in docs/research/p2panda.md: a group key per epoch, rotated on removal, with late joiners able to read. It only uses primitives verified in V10.

### 12.1 Epochs

- Each audience feed (`main`, `aud-*`) has a 32-byte random **epoch key** `EK` per epoch. The epoch number is in `audience.json` (§7.3).
- A **new epoch** MUST start when a member is removed, or when a device that can open the current epoch's key is revoked: a member's or an own `full` or `node` device among its recipients (§12.2). A revoked `storage` device never had the key (it's never a recipient), so it doesn't call for one. Content published after that uses the new `EK` only. Earlier content isn't re-encrypted, because removed members and revoked devices already had it.

### 12.2 Distributing epoch keys: HPKE

- Stored at `keys/<epoch>.json` in the feed. It's signed JSON (tag `bitbook/v1/epoch-keys`), a shared state document **signed only by the primary** (§3.2.1), and **served to audience members and own devices only**:

```json
{ "format": 1, "type": "epoch-keys", "feed": "main", "owner": "bb1q…", "epoch": 3, "seq": 5,
  "recipients": [ { "kem": "bbk1q…", "enc": "<32 bytes b64u>", "ct": "<48 bytes b64u>" } ],
  "signer": "bbs1q…", "sig": "ed25519:…" }
```

- **Recipients** are the KEM keys of every non-revoked `full` and `node` device of every member, plus the owner's own `full` and `node` devices, sorted by KEM key. **`storage` devices are never recipients**, a member's or the owner's: they hold only ciphertext (§11.2, §12.4, 1.2). A device whose KEM key nothing can be encrypted to (a point of low order, RFC 9180 §7.1.4) is left out, and the others get theirs (1.5.1). When a reader device is added or revoked (a newer `devices.json`), the primary writes the next `seq` with the same `EK` (a revoked device also starts a new epoch, §12.1).
- Each entry is **HPKE (RFC 9180) base mode**, `mode_base`, with suite **DHKEM(X25519, HKDF-SHA256) / HKDF-SHA256 / ChaCha20-Poly1305** (KEM `0x0020`, KDF `0x0001`, AEAD `0x0003`):
  - `info = "bitbook/v1/epoch-key" || feed_id (32 bytes) || uint64_be(epoch)`
  - `aad` is empty
  - the plaintext is `EK`
  - `enc` is the encapsulated key, and `ct` is the AEAD ciphertext (32 + 16 bytes)
- Implementations MUST pass the RFC 9180 Appendix A test vectors for this suite.

### 12.3 Encrypted blobs

```
blob_key   = BLAKE3.derive_key("bitbook/v1/blob-key", EK || plaintext_blake3_hash)
ciphertext = "BBE1" || uint64_be(epoch) || secretstream_header (24) || chunk_1 || … || chunk_n
```

- **Chunks:** libsodium `secretstream` XChaCha20-Poly1305 (Geralt `IncrementalXChaCha20Poly1305`, V10). The plaintext is split into **64 KiB** chunks. Only the last chunk is tagged `FINAL` (all others `MESSAGE`): an empty plaintext is one empty `FINAL` chunk, and a plaintext that's an exact multiple of 64 KiB ends with a full `FINAL` chunk (no empty extra chunk). Each chunk grows by 17 bytes, and the per-chunk AD is empty.
- The ciphertext is a normal raw blob, with its own BLAKE3 hash.
- After decrypting, a receiver MUST check that `BLAKE3(plaintext)` equals the plaintext hash it expected.
- **A file stored as a hash sequence** (over 256 MiB, §6.8) is named everywhere in §12 by the hash its batch records, its hash-sequence hash: that's `plaintext_blake3_hash` in its blob key, its `plain` in the mirror index, and what the receiver checks after decrypting (1.2).

### 12.4 Mirror feeds (what storage nodes hold)

- For each audience feed and epoch, **the primary** (§3.2.1) maintains a **mirror feed**, named `mirror-<feed>-<epoch>`, with feed ID per §5.1. It's an ordinary feed (§8), written only by the primary, whose files are **only ciphertext** apart from two plaintext state documents:
  - `devices.json`: a copy of the owner's
  - `readers.json`: a shared state document signed by the primary with tag `bitbook/v1/readers`, `{ "format": 1, "type": "readers", "feed": <mirror feed name>, "seq": n, "endpoints": ["bbe1q…", …], "signer": …, "sig": … }`. It lists, sorted, the endpoint keys allowed to fetch this mirror feed: the non-revoked `full` and `node` devices of the audience's members and of the owner (storage devices hold mirrors; they don't read them, 1.2).

  Its ciphertext files are:
  - `c/<hex>` (the ciphertext hash as 64 lowercase hex, E3): each encrypted blob. This covers encrypted **batches** and **records** as well as media, so paths, kinds and text never appear in plaintext.
  - `index/<seq>`: an encrypted **mirror index** (same ciphertext format, with key `BLAKE3.derive_key("bitbook/v1/mirror-index", EK)`). Its plaintext is the JCS canonical form of `{ "format": 1, "type": "mirror-index", "feed": <plaintext feed_id>, "epoch": n, "seq": n, "entries": [ { "plain": "blake3:…", "cipher": "blake3:…", "size": <plaintext bytes> }, … ] }`, sorted by `plain`. `seq` increases with every index. It's unsigned inside, because the mirror feed's batches (signed by the primary) carry it.
- **What's mirrored (1.2):** every file of the audience feed (records, media, state documents, batches, heads and snapshot manifests) except its `keys/`, each **once**: a file already listed in an earlier epoch's mirror index isn't mirrored again (removed members had it, §12.1). Each index lists every ciphertext its epoch's mirror still holds (1.5). The primary MAY leave mirror feeds unwritten while the owner has no non-revoked `storage` device, since nothing would hold them.
- **A new primary goes on from its predecessor's mirrors (1.5.2).** It SHOULD fetch the earlier epochs' mirrors (§8.4) from the owner's storage nodes before it mirrors anything in an epoch of its own, or it would encrypt and upload every file again. Its first index in a mirror that another primary wrote SHOULD take a `seq` far above the newest it holds (BitBook adds 1,000,000): the other device may write one more before it learns of the change, and two different files at one path are a conflict (§8.3). Readers only need `seq` to increase.
- **What leaves a mirror (1.5):** the primary SHOULD `remove` each ciphertext whose plaintext the feed has given up, and SHOULD remove each index as it writes a newer one.
  - The feed has given up a plaintext when no path has those bytes any longer. If every path that had them was **removed** (§8.3), the ciphertext leaves every epoch's mirror. If a path carries a **newer version** (state documents, `profile.md`, heads), the ciphertext leaves only the current epoch's mirror, which holds that version. An earlier epoch's mirror MUST keep the last heads and state documents it got: a member who still holds that epoch can't read it without them.
  - **A file that's only missing from the primary's folder proves nothing:** an account that was just recovered holds few of its files, and MUST NOT remove the others' ciphertexts.
  - A plaintext that comes back is encrypted anew, under another path: the `secretstream` header (§12.3) is random. So the tombstones (§8.3) of a mirror never keep anything out.
  - Whoever holds a mirror deletes what's removed from it. A reader that finds a ciphertext or an index gone asks for the mirror's heads again.
- Mirror feeds carry only `devices.json` and `readers.json` in plaintext (kind `state`). They have no `audience.json` and **don't use gossip**: storage nodes and readers learn their heads with `HEADS_QUERY` (§9.3).
- **Storage nodes MUST receive only mirror feeds**: never plaintext feeds, chats or the self feed (§11.4). They serve a mirror feed only to the endpoints in its current `readers.json`, which is also their §11.1 allowlist for it.
- **Finding each other (1.5).** A storage node never gets the owner's presence documents, so the two sides meet like this:
  - It publishes its own presence document in its presence-only chain of `main` (§3.2, §10.3), and serves that chain **only to the owner's `full` and `node` devices**: heads in answer to a `HEADS_QUERY` that covers `main`, and the blobs behind them.
  - The owner's devices SHOULD send `HEADS_QUERY` for `main` to each of the owner's non-revoked storage nodes at least with every anti-entropy round (§9.4), and after writing mirror batches. They take only that device's own chain from the answer. Their `main` then carries the presence document to friends, who read through the node.
  - A storage node SHOULD remember the address such a query came from as a place to reach that device, and SHOULD then fetch the mirrors at once: behind a home router the way back is often open only for a moment.
- **Following the owner's device list (1.5.2).** A storage node sees its owner's `devices.json` only in the mirrors. It MUST take a newer valid one from there as its own (§3.2), so that a device paired since may ask it, and a revoked one no longer may. A mirror signed by a device that isn't a primary in the list it holds may come from a new primary: the node then reads the `devices.json` that this chain carries on its own, and takes the chain only if that list is a valid successor and says so.
- A member reading through a storage node:
  1. fetches the mirror head and index
  2. decrypts it with `EK`
  3. fetches and decrypts the encrypted batches and records
  4. verifies all signatures and hashes exactly as in §8.4

  A file is only in the mirror of the epoch it was posted in, so a member looks for one that the current epoch's index doesn't list in the mirrors of the earlier epochs whose keys they hold.
- **What a storage node learns:** blob counts, sizes and timing, and which endpoints fetch. Never content, paths or signatures (THREAT_MODEL A8).
- This is scheduled for TODO 5.1.

---

## 13. Retention and deletion

- **Receiver retention:** each node deletes received records and media older than `retention.months` (default 6, by ULID time) and never re-fetches them. This is local and never signalled to others. A node SHOULD NOT count a record as newer than its arrival, since its author chose the ULID (1.5.1). The file the current `profile` names as its `avatar` belongs to that state document and stays, whatever its age.
- **Author retention:** the author MAY drop old batches and blobs from their own store once a newer snapshot exists (§8.1). Snapshot omission isn't a removal.
- **Author deletion:** a `delete` record plus `remove` ops (§6.6). Receivers MUST remove the files and SHOULD remove derived data. There's no enforcement against modified clients.
- **Unfriending:**
  - remove the friend from the allowlist and all audiences (new `audience.json` `seq` and a new `epoch`)
  - stop serving
  - optionally purge `peers/<identity>/` and `chats/<identity>/`

---

## 14. Media policy (local, per receiver)

| Setting | Default |
|---|---|
| Always fetch | records, state documents, thumbnails |
| Auto-download media | ≤ 50 MiB (friends), ≤ 500 MiB (friends in `aud-close`) |
| Otherwise | fetched on user request |
| Files of unknown kinds (`x/<kind>/`, §17.1) | as media, except that nothing asks for them (1.5.1) |
| Large-file threshold (author side) | 256 MiB, which means `hashseq` with 32 MiB parts (fixed by §6.8, not a setting) |
| Seeding window | parts kept 14 days after download, then only the reassembled file is kept |
| Max attachment size (author side) | 2 GiB |

Providers are tried in order of preference: the owner's devices, then mesh-eligible friends known to have the blob (E18). The order is local.

---

## 15. `bitbook.toml`

```toml
[retention]
months = 6
snapshot_interval_days = 30

[storage]
disk_cap_gb = 50
trash_months = 6      # how long removed files wait in .local/trash/ (1.4)

[media]
auto_download_mb = 50
close_friends_auto_download_mb = 500
max_attachment_mb = 2048
seeding_window_days = 14
downscale_video_1080p = false

[network]
relays = ["https://relay.example.org"]
dht = true
dht_publish = true
dht_public_bootstrap = true   # fall back to public Mainline bootstrap servers (§10.1)
mdns = "trusted"              # trusted | always | off (§10.1)
mdns_trusted = []              # network fingerprints marked as trusted on this device (§10.1)

[unlock]
mode = "passphrase"   # passphrase | keyring | plaintext (headless nodes only)

[ui]
theme = "system"      # system | light | dark (1.1)
```

**Shared vs device-local settings.**
- **Shared** (synced through the self feed as `setting.set`): `retention.months`, `media.max_attachment_mb`, `media.downscale_video_1080p`, `network.relays` and `ui.theme` (1.1).
- **Device-local** (never synced): `retention.snapshot_interval_days`, `storage.*`, `media.auto_download_mb`, `media.close_friends_auto_download_mb`, `media.seeding_window_days`, `network.dht*`, `network.mdns*` and `unlock.*`.

**Values (normative, E6).** Every key is optional, and a missing key takes the default shown above, except `network.relays`, which defaults to `[]` (the example's relay is a placeholder, and BitBook never defaults to a third-party relay, invariant 7).

| Key | Valid values |
|---|---|
| `retention.months` | integer 1–1200 |
| `retention.snapshot_interval_days` | integer 1–3650 |
| `storage.disk_cap_gb` | integer 1–1000000 |
| `storage.trash_months` | integer 0–1200: files a node removed from its folder (deleted posts, removed attachments, replaced photos) wait in `.local/trash/` this many months, then are deleted for good; 0 deletes them at the next run (1.4) |
| `media.auto_download_mb`, `media.close_friends_auto_download_mb` | integer 0–1048576 |
| `media.max_attachment_mb` | integer 1–1048576 |
| `media.seeding_window_days` | integer 0–3650 |
| `media.downscale_video_1080p`, `network.dht`, `network.dht_publish`, `network.dht_public_bootstrap` | boolean |
| `network.relays` | at most 16 distinct absolute `https://` URLs without user info, query or fragment |
| `network.mdns` | `"trusted"`, `"always"` or `"off"` |
| `network.mdns_trusted` | at most 1024 distinct fingerprints, each 32 lowercase hex characters (§10.1, E15) |
| `unlock.mode` | `"passphrase"`, `"keyring"` or `"plaintext"` |
| `ui.theme` | `"system"` (follow the operating system), `"light"` or `"dark"` (1.1) |

- A file with a TOML syntax error, a wrong type or an out-of-range value MUST NOT be used: the daemon doesn't start its network and reports the problem, naming the key, rather than guessing (a wrong retention value would delete data). It keeps its local API running so the GUI and CLI can show what's wrong (E7).
- Unknown keys and tables are kept and ignored with a warning, so a newer version's settings survive an older daemon.
- A `setting.set` event (§7.5) for a key that isn't shared, or with an invalid value, is ignored, and the previous value stays.

A shared value in the self feed overrides `bitbook.toml`. The daemon writes the effective value back to `bitbook.toml` for readability.

---

## 16. Limits

| Item | Limit |
|---|---|
| Record file | 256 KiB total. Post body 64 KiB, bio 4 KiB. |
| Attachments per record | 32 |
| Batch | 1 MiB and 4096 ops |
| `bitbook/1` message | 1 MiB |
| Gossip message | 4 KiB |
| Path | 255 bytes |
| Reaction | 32 bytes |
| `devices.json` | 256 entries, revoked ones included (E15) |
| Feeds per owner | 1024: `main`, `self`, every `aud-*` and every chat outbox (E15) |
| `HEADS_QUERY` / `HEADS` | 1024 feeds, and 256 heads per feed (E15). An answer that wouldn't fit in one message lists as many feeds as fit, `main` first, then `self`, the `aud-*` feeds and the chat outboxes; a requester that knows the others by name (an own device, from the self feed) asks for them by `feed_id`. |
| `audiences` in friend messages | 256 names (E15) |
| JSON nesting | 64 levels (§2.4, E15) |
| Future-dated records | ULID time more than 24 h ahead of the receiver's clock is displayed at receipt time |

- These are the **fixed limits of `format: 1`**. Senders MUST NOT exceed them. Receivers MUST accept everything within them, and MUST reject anything beyond them. The V5 soak and V8 gossip tests found no reason to change them.
- **Per-friend quotas** (local policy, THREAT_MODEL A7): stored bytes per friend feed, excluding on-demand media (default 10 GiB), and incoming batches per friend per hour (default 600). When a quota is exceeded, fetching from that feed pauses and the user is told. A node SHOULD stop before the quota is passed, not after (1.5.1).
- **Other local limits (1.5.1):** a node MAY fetch a feed in portions, leave a provider that stops sending for another one, and limit how many warnings one friend's feeds can cause and keep. What it refuses stays refused either way.

---

## 17. Versioning and open items

### 17.1 Versioning

- Every file and document carries `format: 1`.
- Receivers MUST ignore unknown fields (keeping them in signed data) and MUST store but not display unknown `kind`s, which may only appear under `x/<kind>/` (§4.1).
- An incompatible change requires `format: 2` **and** the ALPN `bitbook/2`. Nodes SHOULD support the previous version for at least one major release.
- **Spec versions (normative)** are `MAJOR.MINOR.PATCH`, starting at 1.0 (1.0.0):
  - **PATCH** (1.0.x): wording only. A conforming node behaves exactly as before.
  - **MINOR** (1.x): compatible additions, under the same `format: 1` and `bitbook/1`. That means only what a node of an earlier 1.x keeps and ignores by the rules above: a new optional field, a new self event, a new `x/<kind>`, or a new message type that an older node answers with `bad_request`. A minor version never changes the bytes, validity or resolution of anything an earlier 1.x accepts, and never makes a node reject what an earlier one sends. E10 and E11 are of this kind.
  - **MAJOR**: anything else, with `format: 2` and `bitbook/2` as above.
  - Each version lists its changes in a new section at the end of §17. Every change to a format comes with its test vectors (§17.3).

### 17.3 Test vectors

- `docs/test-vectors/v1/` holds golden vectors for `format: 1`, from fixed, public, **test-only** seeds:
  - keys and every bech32m form
  - encodings
  - every `derive_key` context and the 6-digit codes
  - JCS canonicalization
  - exact-byte signed documents and chains
  - broken documents that MUST be rejected
- They're computed by an independent generator (`docs/test-vectors/generator`, using iroh's Rust crypto crates) and cross-checked with OpenSSL.
- **Conforming implementations MUST:**
  - verify every valid document and reject every invalid one
  - reproduce every derived value (keys, encodings, feed and topic IDs, codes, hashes)
  - produce the canonical JSON bytes of every JSON document
  - Records and batches may be serialized in any way the rules allow, such as another front-matter order or op order, so an implementation's *own* output needn't match these particular files byte for byte.
- A change to a format changes the vectors in the same commit, and `./build.sh` fails if the committed files differ from a fresh run.
- Key files (§3.4) are covered by golden values in `tests/BitBook.Core.Tests/Keys/KeyTests.cs`, with fixed salts and nonces, computed independently with argon2-cffi (the reference Argon2 C code) and PyNaCl, because the Rust generator has no Argon2 or XChaCha crate. `derive.json` covers §12's key derivations (`epoch_key_hex`, `blob_key`, `mirror_index_key`, `hpke_info`). §12's HPKE and ciphertexts are checked against the RFC 9180 Appendix A.2 vectors and an independent reference outside .NET (`tests/BitBook.Core.Tests/Encryption/reference.py`: Python's `cryptography` for HPKE, libsodium's own `secretstream` through PyNaCl), whose outputs are committed beside it; `secretstream` headers are random, so its blobs are known-answer decryptions rather than generated vectors.

### 17.2 Open items (all resolved for 1.0-rc1)

| # | Item | Status |
|---|---|---|
| 1 | §9.3 unknown endpoints limited to `bitbook/1` | ✅ resolved: the `after_handshake` hook (V1) |
| 2 | §12 encryption construction | ✅ resolved (S0.7): HPKE key wrapping, `secretstream` blobs, mirror feeds |
| 3 | §6.8 / §8.1 hash sequences with 32 MiB parts | ✅ resolved (V5: 128 parts, parallel, exact reassembly) |
| 4 | §2.2 bech32m libraries | ✅ resolved (V10: implemented in-house against the BIP-350 vectors) |
| 5 | §3.3 separate device keys | ✅ resolved (V9), plus a third KEM key (§3.3) |
| 6 | §8.3 / §7.1 tie-break for state documents | ✅ resolved (§7.1) |
| 7 | §10.1 no traffic to n0 services | ✅ resolved: verified in code (V1, V4) and on the wire (V2: no n0 address or name in 600 s under strace) |
| 8 | §16 limits | ✅ resolved: kept as the fixed limits of format 1, plus per-friend quotas |
| 9 | §3.5 pairing code and identity-key transfer | ✅ resolved: correct 6-digit encoding (§2.3), transfer acceptable after code confirmation. Friend code added (§9.3). |
| 10 | §3.7 machine ID | ✅ resolved (V11): binding includes an installation ID |
| 11 | §7.5 self-feed merge and compaction | ✅ rules defined (§7.5). Property tests in TODO 1.7a. |

**Freeze:** 1.0-rc1 on 2026-09-25 (TODO S0.10), after five independent review rounds (TODO S0.12, S0.13), and the final 1.0 on 2026-10-31, after the review against the implementation (TODO 2.18). The test vectors are in `docs/test-vectors/v1/` (§17.3).

### 17.4 Errata (1.0-rc1 → 1.0)

**Closed with 1.0.** From 1.0 on, every change is a versioned change (§17.1). A defect that implementation exposed was fixed here, not by a version bump, until 1.0:
- Each erratum got a numbered entry: date, the section changed, why, and whether it changes bytes (and so the test vectors).
- The spec text, the generator and `docs/test-vectors/v1/` changed in the same commit, which bumped the version to `1.0-rcN`.
- Anything that wasn't a defect, such as new features or style, waited for a later version (§17.1). E10 and E11 added an optional field and a self event that were missing for features 1.0 already describes, so they counted as defects.

| # | Date | Section | Fix | Changes bytes? |
|---|---|---|---|---|
| E1 | 2026-09-25 | §2.3, §12.4 | `readers.json` had no signing tag. It's now `bitbook/v1/readers`. Found while writing the tag registry in `BitBook.Core` (TODO 1.2). | no (there's no `readers.json` vector yet) |
| E2 | 2026-09-25 | §3.4 | Passphrases are NFC-normalized before Argon2id, so a folder moved between systems still unlocks. The `installation-id` file is 32 lowercase hex characters. Found while writing the key files (TODO 1.4). | no (derive vectors use raw bytes) |
| E3 | 2026-09-25 | §4.1, §12.4 | Mirror ciphertext paths are `c/<64 lowercase hex>`; the `blake3:` form would put a colon in a Windows path. Numbers in paths are plain decimal. Found while writing the folder layout (TODO 1.8). | no |
| E4 | 2026-09-25 | §3.2, §12.4 | §3.2.1 said the primary (which may be a `node`) writes the mirror feeds, but the role table gave no one that right and §12.4 said "a `full` device". Mirror feeds are now written by the primary, and accepted from the current or a former primary. Snapshot manifests are held to their signer's role rights, which the table left open. Found while writing the batch rules (TODO 1.9). | no |
| E5 | 2026-09-25 | §6.6 | An edit's `attachments` replaced the target's only "if present", but the front-matter subset has no empty list (§2.5), so no edit could remove the last attachment. An edit's `attachments` are now always the record's attachments after it, and an absent field means none, as for posts. Found while applying edits (TODO 1.10). | no (there's no edit vector) |
| E6 | 2026-09-25 | §15 | `bitbook.toml` had no valid ranges, no rule for bad or unknown keys, and didn't classify `retention.snapshot_interval_days`. Added the value table (device-local for the snapshot interval; `relays` defaults to none), refuse-to-start on invalid files, keep-and-warn for unknown keys, and ignore invalid `setting.set` values. Found while writing the settings loader (TODO 1.11). | no |
| E7 | 2026-10-21 | §15 | E6 said an invalid `bitbook.toml` makes the daemon "refuse to start". It now starts only its local API, in a failed state that names the key, and never starts the network, so the user can see the problem in the GUI. Found while writing the daemon host (TODO 2.4). | no |
| E8 | 2026-10-21 | §9.2 | The invite's fields had no rules: encoding, limits, an optional relay, unknown fields. They're now normative, with a valid invite and twelve invalid ones in `encodings.json`. Found while writing invites (TODO 2.5). | no (new vectors only) |
| E9 | 2026-10-21 | §3.5 | The pairing offer's fields had no rules either. They now follow the invite's (E8), with a valid offer (matching the `pair_code` vector) and eleven invalid ones in `encodings.json`. Found while writing pairing (TODO 2.16a). | no (new vectors only) |
| E10 | 2026-10-30 | §10.1, §10.3 | §10.1 says to bootstrap the DHT from friends' addresses in presence, but presence carried only the endpoint's addresses, and the DHT node listens on another port. Presence gains an optional `dht` list. Found while wiring DHT bootstrap (TODO 2.11b). | no (an optional field; a new vector, the old one unchanged) |
| E11 | 2026-10-30 | §7.5 | Nothing recorded the user's choice of `mesh` for an audience (§7.3, §11.3), and nothing said what deleting an audience does. The `audience.mesh` self event records it (an audience without one is mesh-served), and a deleted audience's feed is closed: no members, a new epoch and topic key. Found while building audience management (TODO 2.12b). | no (a new event, which older readers keep and ignore; a new vector) |
| E12 | 2026-10-31 | §3.2.1, §7.1, §7.3, §7.4 | A chat outbox's `audience.json` was shared state, so only the primary could sign it, but any device may start a chat, and a receiver following the spec would ignore the outbox a laptop started. It never changes, so it's now signed by whichever `full` device starts the outbox, and resolved as a single-writer document. Found in the 1.0 review (TODO 2.18). | no |
| E13 | 2026-10-31 | §3.2, §7.1 | "The union of `former_primaries` in first-seen order" wasn't deterministic, and a merge could fail the append-only rule against the version it kept. The order is now defined. `seq` starts at 1 for every state document, `former_primaries` is always present, and a list holds at most 256 entries. Found in the 1.0 review (TODO 2.18). | no (the vectors already conform) |
| E14 | 2026-10-31 | §3.5, §3.6, §9.3, §11.1, §11.3 | The pairing flow had no "not decided yet" answer, and §9.3 put `PAIR_ACK` after the code confirmation that §3.5 puts before `DEVICE_CLAIM`. A node may close instead of answering `too_large` or `rate_limited`. During a recovery, the scanned invites' endpoints are peers until each friend decides. A friend's feeds may be served back to that friend's devices. Found in the 1.0 review (TODO 2.18). | no |
| E15 | 2026-10-31 | §2.4, §2.5, §3.4, §4.1, §15, §16 | Receivers "MUST accept everything within" §16, but limits the formats need were missing: device lists, feeds per owner, `HEADS`, `audiences`, JSON nesting, Argon2 maximums, `mdns_trusted`. The YAML subset now also quotes `~`, a trailing `:` and control characters, refuses lone surrogates and nested sequences, and paths that clash by case are all dropped. Found in the 1.0 review (TODO 2.18). | no |
| E16 | 2026-10-31 | §7.5 | An invalid `setting.set` could win its key and erase the previous value; `friend.unblocked` was unclear as a deciding event; monotonic ULIDs didn't say whether pending events count, nor how friend status relates to membership keys; `state.json` kept too little to give the same fold; and a deleted audience without members needed no new epoch. Found in the 1.0 review (TODO 2.18). | no |
| E17 | 2026-10-31 | §8.1 | A snapshot's `origin` for a version several chains added, and a state document that was removed and then replaced, weren't defined. Found in the 1.0 review (TODO 2.18). | no |
| E18 | 2026-10-31 | §3.2, §3.4, §4.2, §14 | `.local/` holds a few local records that can't be rebuilt (a lost one loses only a local decision); `os_machine_id` is trimmed; the endpoint claim is signed by whoever holds the endpoint key; and the download order is local, by preference. Found in the 1.0 review (TODO 2.18). | no |

### 17.5 Version 1.1 (2026-11-05, MINOR)

| Section | Change | Compatible because |
|---|---|---|
| §15 | A new shared setting, `ui.theme` (`system`, `light` or `dark`, default `system`): the apps' colour theme, the same on all of a user's devices (TODO 4.3f). | A 1.0 daemon keeps the unknown `[ui]` table and ignores a `setting.set` for a key it doesn't share (§15), so its own theme stays as it was. No bytes, vectors or validity rules change. |

### 17.6 Version 1.2 (2026-11-20, MINOR)

| Section | Change | Compatible because |
|---|---|---|
| §7.3 | Epoch 0 means "never mirrored, no epoch keys". Audience feeds start at epoch 1, and a primary moves one still at epoch 0 to epoch 1 before keying it (found in TODO 5.1: `keys/<epoch>.json` needs an epoch ≥ 1, so an audience feed at 0 could never be mirrored). | Readers accept the same `audience.json` versions as before (any epoch ≥ 0); a new epoch is the ordinary new-version path (§7.3), which 1.0 and 1.1 nodes already follow. |
| §12.2 | Recipients are members' and the owner's `full` and `node` devices only, never `storage` devices; recipients are sorted; a reader device added or revoked gives the next `seq` with the same key. | Nothing reads the recipient list's composition but the recipients themselves; the document's bytes and validity rules don't change. |
| §12.3 | A file stored as a hash sequence is named by its hash-sequence hash in its blob key, the index and the receiver's check. | Mirrors weren't written before; nothing else changes. |
| §12.4 | `readers.json` lists reading (`full`, `node`) devices only; what's mirrored, once per file; the primary may skip mirrors while the owner has no storage device. | Mirror feeds weren't written by any earlier implementation; their formats and validity rules don't change. |
| §17.3 | Where §12's HPKE and ciphertexts are checked (RFC 9180 A.2, an independent reference). | Wording only. |

### 17.7 Version 1.2.1 (2026-11-21, PATCH)

| Section | Change | Compatible because |
|---|---|---|
| §12.1 | "A member device or an own device revoked" means one that can open the current epoch's key, a recipient (§12.2): since 1.2 a `storage` device never is, so revoking one starts no new epoch (found in TODO 5.2). | Wording: when to start an epoch is the owner's primary's choice alone, and readers follow whatever epoch `audience.json` names (§7.3), so no node can tell the difference. |

### 17.8 Version 1.3 (2026-12-19, MINOR)

| Section | Change | Compatible because |
|---|---|---|
| §9.3, §9.5 | `HEADS` MAY carry `seen`, the address the query came from; presence `addrs` MAY include such seen addresses. | An optional field of a message: earlier nodes ignore unknown fields (§17.1), and `addrs` is a list of addresses as before. |
| §9.3, §9.5 | New messages `INTRODUCE` / `INTRODUCED` and `INTRODUCTION`, with their rules and rate limits. | New message types, which an earlier node answers with `bad_request`; the asker then goes on as before (no introduction). |
| §10.2 | Step 6: an introduction when nothing else reached a friend. | It only adds a step after the existing ones. |

### 17.9 Version 1.3.1 (2026-12-19, PATCH)

| Section | Change | Compatible because |
|---|---|---|
| §6.5 | Says what `avatar` is for (the author's picture) and that the batch setting it carries the file. | Wording only: the field and the batch rules are unchanged. |
| §13 | Receiver retention keeps the file the current profile names as `avatar`. | Wording only: that file belongs to a state document, which retention always kept. |

### 17.10 Version 1.4 (2026-12-19, MINOR)

| Section | Change | Compatible because |
|---|---|---|
| §15 | New device-local setting `storage.trash_months` (default 6): how long removed files wait in `.local/trash/` before they're deleted for good. | A new optional key: earlier daemons keep it and ignore it (§15), and `.local/` is never exchanged between nodes. |

### 17.11 Version 1.5 (2026-12-31, MINOR)

| Section | Change | Compatible because |
|---|---|---|
| §12.4 | How a storage node and its owner's devices find each other: the owner's devices ask it for its presence-only chain and when there's something new, and it remembers where they asked from and fetches at once. | Messages, documents and rights are those of §3.2, §9.3 and §10.3. An earlier storage node answers with its mirrors only, and an earlier owner's device never asks: both work as before, by a relay, the DHT or mDNS. |
| §12.4 | What leaves a mirror: ciphertexts of what the feed has given up, and superseded indexes, on proof only. | `remove` ops and indexes are read as before. An earlier primary removes nothing, which only takes space; an earlier reader or storage node follows the ops it always followed. |

### 17.12 Version 1.5.1 (2027-01-01, PATCH)

From BitBook's own security pass (TODO 5.43). All of it is each node's own choice about what it fetches, keeps and contacts.

| Section | Change | Compatible because |
|---|---|---|
| §9.3 | Who may end a friendship, and what a friend request with an unknown device of an existing friend means. | Wording: both follow from §11.2 (a `storage` device only holds mirrors) and §3.6 (the user approves a friend's new device). The sender gets the same answers. |
| §10.1 | A friend's relay or address that can't be used is left out alone; n0's relays are never used, whoever names them. | Wording: "no n0 relays" already held for the node's own list. |
| §12.2 | A device whose KEM key nothing can be encrypted to gets no epoch key. | HPKE already refuses such a key; now the others' keys are written all the same. |
| §13, §14, §16 | Retention doesn't trust a time later than the arrival; files of unknown kinds follow the media policy; quotas stop before they're passed; portions, providers that stall, and limits on warnings. | Local policy, never signalled: no node can tell the difference. |

### 17.13 Version 1.5.2 (2027-01-01, PATCH)

| Section | Change | Compatible because |
|---|---|---|
| §12.4 | How a new primary goes on from its predecessor's mirrors, and the gap in its index numbers (TODO 5.41). | Advice: the formats stay, and `seq` only ever had to increase. |
| §12.4 | How a storage node follows its owner's device list (TODO 5.44). | Wording: §3.2 already says which list a receiver takes, and the mirrors already carried it. |

### 17.14 Version 1.5.3 (2027-01-01, PATCH)

| Section | Change | Compatible because |
|---|---|---|
| §9.1 | The iroh version. | iroh 1.x keeps its wire protocol; 1.2.0 and 1.7.0 nodes connect (checked, TODO 5.45). |
| §10.3 | "Shared only here" spelled out for the networking library (TODO 5.43b). | Wording: the rule is as old as the section. A stranger still gets its answers, over the path it came by. |

### 17.15 Version 1.6 (2027-01-01, MINOR)

| Section | Change | Compatible because |
|---|---|---|
| §9.3, §9.4 | `HEADS_QUERY` MAY carry `news`: the sender has something the receiver can't have heard of by gossip, so it's asked at once (TODO 5.46). Readers ask once more when they become neighbours in a topic. | An optional field of a message: earlier nodes ignore unknown fields (§17.1) and answer the question. They learn of it in their next round, as before. |
