# BitBook Specification

**Version:** draft 0.3 (targets `format: 1` and protocol `bitbook/1`).
- Draft 0.2 added multi-device pairing, the self feed, recovery and duplicate-device detection.
- Draft 0.3 fixes the friend-acceptance path for invitees (§9.3), binds connections to the device lists in messages, and adds the plugin scope note.
**Status:** DRAFT. It's frozen at the end of Stage 0 (see [TODO.md](TODO.md)). Until then, anything here may change.
**Companion documents:**
- [feasability_analysis.md](feasability_analysis.md): the reasons behind these decisions
- [TODO.md](TODO.md): the execution plan
- [AGENTS.md](AGENTS.md): working rules for the repository (`CLAUDE.md` imports it)

This document defines what two BitBook nodes must agree on to interoperate: keys, encodings, file formats, the folder layout, the sync protocol and access rules. Internal APIs (daemon gRPC, sidecar gRPC, plugin API) are defined in `.proto` files under `src/BitBook.Contracts/` and aren't part of this spec.

**Plugins** (analysis §9.1) act only through the daemon. In `format: 1` they can create only the record kinds defined here, and they never change the wire format. Content a plugin creates is signed by the user's device like any other content.

The key words **MUST**, **MUST NOT**, **SHOULD**, **SHOULD NOT** and **MAY** are used as in RFC 2119.

Items marked **[OPEN]** must be resolved before the spec is frozen. They're listed together in §17.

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
| Key wrapping | X25519 sealed box (libsodium `crypto_box_seal`) |
| Recovery phrase | BIP39 English word list, 24 words (256-bit entropy) |
| IDs | ULID (26 characters, Crockford base32) |

Implementations MUST use NSec/libsodium (C#) or the Rust crates used by iroh. Hand-written cryptographic primitives MUST NOT be used.

### 2.2 Text encodings

| Value | Encoding | Example |
|---|---|---|
| Identity public key | bech32m (BIP-350), HRP `bb` | `bb1q…` |
| Device signing public key | bech32m, HRP `bbs` | `bbs1q…` |
| Device endpoint public key | bech32m, HRP `bbe`. Converted to Iroh `EndpointId` bytes internally. | `bbe1q…` |
| Hash | `blake3:` + 64 lowercase hex characters | `blake3:9f86d0…` |
| Signature | `ed25519:` + base64url without padding | `ed25519:MEUC…` |
| Binary values (salts, nonces, tokens, ciphertext) | base64url without padding | |
| Timestamp | RFC 3339, UTC, `Z` suffix, second precision | `2026-09-24T14:32:00Z` |
| Record ID | ULID | `01J8Z3X9QKXW7N5TQ4V8R2M6PA` |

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

`derive_key` contexts:

| Context | Used for |
|---|---|
| `bitbook/v1/feed-id` | feed IDs (§7.1) |
| `bitbook/v1/gossip-topic` | gossip topic IDs (§9.4) |
| `bitbook/v1/device-key-wrap` | encrypting device keys (§3.4) |

### 2.4 Signed JSON

- The payload is the **RFC 8785 (JCS) canonical form** of the object with the `sig` member removed.
- Signed JSON MUST NOT contain floating-point numbers. Only integers, strings, booleans, `null`, arrays and objects are allowed.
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
4. The front-matter MUST use this YAML subset only: mappings, sequences, plain or quoted strings, integers and booleans. There are no anchors, aliases, tags or multi-document streams.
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
  "devices": [
    {
      "name": "Laptop",
      "endpoint": "bbe1q…",
      "signing": "bbs1q…",
      "role": "full",
      "added": "2026-09-24T14:00:00Z"
    },
    {
      "name": "Pi node",
      "endpoint": "bbe1q…",
      "signing": "bbs1q…",
      "role": "node",
      "added": "2026-10-01T09:00:00Z"
    },
    {
      "name": "Old phone",
      "endpoint": "bbe1q…",
      "signing": "bbs1q…",
      "role": "full",
      "added": "2026-01-01T00:00:00Z",
      "revoked": { "at": "2026-09-01T00:00:00Z", "last_seq": { "<feed-id>": 88 } }
    }
  ],
  "sig": "ed25519:…"
}
```

- **Roles:**
  - `full`: can post, and holds the device signing key
  - `node`: an always-on node that stores and serves, and never authors content
  - `storage`: a semi-trusted node that holds ciphertext only (§12)
- **`seq`** MUST increase with every change. Receivers keep the highest valid `seq`.
- **Revocation:** `revoked.last_seq` lists, per feed, the last batch `seq` from that device that stays valid. Batches from a revoked device with a higher `seq` MUST be rejected.
- **Updating device lists:**
  - Receivers MUST accept a new `devices.json` only if it's signed by the identity key they already hold for that user.
  - A new `devices.json` that arrives through the user's feed (§8), from an already trusted device, is applied automatically.
  - One presented by an unknown endpoint (§9.3 `DEVICE_ANNOUNCE`) requires manual approval.

### 3.3 Device keys

Each device has two Ed25519 key pairs:
- **Endpoint key:** Iroh transport identity (TLS 1.3 raw public key).
- **Signing key:** signs records, batches, heads, `audience.json` and presence.

They're separate so transport keys and content-signing keys are never reused across protocols.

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

`identity/device-key.enc` holds this device's endpoint and signing seeds:
- Same structure, with `"type": "device-key"`.
- The plaintext is `endpoint_seed (32) || signing_seed (32)`.
- The wrapping key is **either** Argon2id(passphrase) **or**, when the identity key is present, `derive_key("bitbook/v1/device-key-wrap", identity_seed)`. `kdf.alg` is `"argon2id"` or `"identity"`.
- The associated data is `bitbook/v1/device-key`.

**Unattended headless nodes** MAY store `device-key.enc` with `"kdf": {"alg": "none"}`, relying on file permissions (0600) or an OS keyring (`bitbook.toml` → `[unlock] mode`). They MUST NOT store the identity key.

`device-key.enc` also carries an unencrypted **machine binding**: `"machine": "blake3:<hash of the OS machine ID>"`. The OS machine ID is `/etc/machine-id` on Linux, `IOPlatformUUID` on macOS, and `MachineGuid` on Windows (§3.7).

### 3.5 Adding a device (pairing)

A user can have any number of devices in use **at the same time**: desktops, laptops, headless nodes and, later, mobile. Each device has its **own** device keys. Device keys MUST NOT be shared between two running devices.

**Pairing flow.** N is the new device, and E is an existing device that holds the identity key.

1. N runs `bitbook init --join`, or chooses "Add to existing account" in the GUI. N generates its device keys and shows a **pairing QR code**: the URI `bitbook:pair?d=<base64url(JSON)>`.
   ```json
   { "format": 1, "type": "pair", "name": "Work laptop",
     "endpoint": "bbe1q…", "signing": "bbs1q…", "addrs": ["192.168.1.30:41641"],
     "token": "<16 random bytes b64u>", "expires": "…" }
   ```
   The token expires after 10 minutes.
2. E scans it, connects to N, and sends `DEVICE_PAIR` (§9.3).
3. **Both screens show a 6-digit confirmation code**:
   ```
   code = first 20 bits of BLAKE3(identity_pub || N.endpoint || N.signing || token), in decimal
   ```
   The user confirms that the codes match on both devices. This stops the wrong device from being paired.
4. E signs a new `devices.json` (`seq + 1`) that adds N. The role is chosen by the user: `full`, `node` or `storage`.
5. **The identity key is transferred only if the user explicitly chooses "this device can add devices".** It's sent inside `DEVICE_PAIR` over the authenticated connection. N MUST then store it encrypted with a passphrase set on N (§3.4). By default N does **not** receive the identity key.
6. E publishes the new `devices.json` in `feeds/main` and in the self feed. Friends apply it automatically, because it arrives through the user's feed from a trusted device (§3.2).
7. N syncs the **self feed** from E (§7.5), which gives it friends, audiences, read markers and settings, and then fetches all feeds as usual.

### 3.6 Recovery onto a new device

When no existing device is available (for example, all devices were lost):

1. N runs `bitbook init --restore` and enters the 24-word recovery phrase. N now holds the identity key, and generates new device keys.
2. **If the BitBook folder was restored from a backup**, N reads `feeds/main/devices.json`, signs `seq + 1` adding itself (and SHOULD revoke the lost devices), and proceeds as a moved device (§3.7).
3. **If there is no folder backup**, N has no friend addresses. The user re-meets at least one friend and scans that friend's invite QR. N then sends `DEVICE_ANNOUNCE` (§9.3) with a `devices.json` signed by the identity key.
   - The friend's node answers `DEVICES_CURRENT` if it holds a higher `seq`. N merges the device list, re-signs at a higher `seq`, and announces again.
   - The friend's user approves the new device manually.
4. Once one friend accepts, N fetches its own `main` feed **from that friend's copy**, which restores the history and `audience.json` (the list of friend identities). The **self feed** can only come from the user's own node (§11.4), if they have one. Without a node, N rebuilds the friend list from `audience.json`. It then contacts friends found through presence documents and mutual friends, and each of them approves the new device (step 3).

Because friends only hold `self` if it was served to them, and it never is (§11.4), full friend-list recovery without any backup and without any other own device relies on the **user's own nodes** (role `node`). Users SHOULD run a node or keep a folder backup.

### 3.7 Moving vs adding, and duplicate detection

- **Moving:** copy the whole BitBook folder to a new machine and stop using the old one. The device keys stay the same, so friends reconnect automatically.
- **Adding:** use pairing (§3.5). Never copy the folder to run two machines at once.

**Machine binding check.** At startup, if `device-key.enc` has a `machine` value different from the current machine, the daemon MUST stop before connecting and ask:
- **"I moved this folder here"**: update `machine` and continue as the same device. The user MUST NOT run the old copy again.
- **"I copied it to add this machine"**: generate **new device keys**, then pair or self-sign `devices.json` (if the identity key is present). The copied chains remain those of the original device, and this device starts its own.

**Duplicate-device detection at runtime:**
- Each running device puts a random 16-byte `instance` value, regenerated at every start, in its presence document (§10.3).
- If a device sees a valid presence document for **its own endpoint** with a different `instance` and a newer `time`, **or** receives a batch in **its own chain** that it didn't write, it MUST:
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
│   │   └── .manifest/<device-signing-key>/{head.json, batches/<seq>.json}
│   ├── self/                            # private state for my own devices only (§7.5)
│   │   ├── events/YYYY/MM/<ULID>.json
│   │   ├── state.json                   # optional compacted snapshot of the events
│   │   └── .manifest/<device-signing-key>/…
│   ├── aud-<name>/                      # additional audience feeds (e.g. aud-close), same structure minus devices/profile
│   └── peers/<identity>/<feed-name>/    # friends' feeds as received (read-only)
├── chats/<friend-identity>/
│   ├── out/                             # my chat outbox to this friend (a feed, §7.4)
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

### 4.2 Source of truth

- The folder is the source of truth. `.local/` is derived and MUST be rebuildable from the rest of the folder, except for ephemeral data (invites, logs, read state).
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
| `signer` | yes | the device signing key (`bbs1…`). It MUST be a non-revoked `full` device in the author's `devices.json`. |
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
| `target` | yes | `{ author: bb1…, id: <ULID> }` for the post being commented on or reacted to |
| `reaction` | reaction only | one emoji or short string, at most 32 bytes of UTF-8 |

**Delivery (§7.7 of the analysis):**
1. The commenter writes the record into **their chat outbox to the post author**, at `comments/YYYY/MM/<ULID>.md` or `reactions/…`.
2. The post author's daemon verifies it and **copies it unchanged** into the author's own feed, into the same feed as the target post.
3. The daemon also copies the commenter's current `devices.json` to `authors/<commenter-identity>.json`, so audience members who aren't friends with the commenter can still verify the signature.

### 6.5 `profile`

It's located at `feeds/main/profile.md`, and it's the only replaceable record.

| Field | Required | Meaning |
|---|---|---|
| `seq` | yes | increases with every change. The highest valid `seq` wins. |
| `name` | yes | display name, at most 64 bytes |
| `avatar` | no | a path under `media/` |

The body is the bio, at most 4 KiB.

### 6.6 `edit` and `delete`

| Field | Kind | Meaning |
|---|---|---|
| `target` | both | `{ author, id }`. It MUST be the author's own record. |
| `attachments` | edit | replaces the target's attachments if present |

- **Edit:** the body replaces the target's body. The latest edit (by ULID) wins. The original file is never modified.
- **Delete:** the body is empty. The batch that adds a `delete` record SHOULD also contain `remove` ops for the target and its media.

### 6.7 Validation

A receiver MUST reject (quarantine) a record if:
- the signature is invalid, or `signer` isn't a valid device of `author` at the batch's `seq`
- `author` isn't the feed owner. Exception: `comment` and `reaction` records copied under §6.4, whose `target.author` MUST be the feed owner.
- `id` isn't a valid ULID, or doesn't match the file name
- size limits (§16) are exceeded

### 6.8 Attachments

```yaml
attachments:
  - path: media/2026/09/01J8Z3X9QK/trip.mp4
    thumb: media/2026/09/01J8Z3X9QK/thumb.webp
    mime: video/mp4
    size: 4294967296
    file_hash: blake3:…        # BLAKE3 of the whole file
    blob: hashseq              # raw | hashseq
    hash: blake3:…             # raw: equals file_hash. hashseq: hash of the hash-sequence blob
    part_size: 33554432        # hashseq only
```

- Files **≤ 256 MiB** MUST use `blob: raw`. Larger files MUST use `blob: hashseq` with `part_size` 32 MiB, where the last part may be shorter.
- After reassembly, the receiver MUST check `file_hash` before writing the file into the folder.
- A `thumb` (WebP, at most 256 KiB) SHOULD be present for images and videos.

---

## 7. Feed state documents

### 7.1 General

State documents are signed JSON (§2.4), signed by a device signing key except `devices.json` (§3.2). They're replaced wholesale by a higher `seq`. Ties are broken by `signer` in lexicographic order.

### 7.2 `devices.json`

See §3.2.

### 7.3 `audience.json`

Every feed has one, at its root. It's visible only to the feed's audience.

```json
{
  "format": 1, "type": "audience", "feed": "main", "owner": "bb1q…", "seq": 12,
  "members": ["bb1q…", "bb1q…"],
  "mesh": true,
  "epoch": 3,
  "signer": "bbs1q…", "sig": "ed25519:…"
}
```

- `members` MUST contain every identity allowed to read the feed.
- `mesh: false` forbids mesh serving of this feed (§11.3).
- `epoch` is used by encryption (§12).

### 7.4 Chat outboxes

A chat outbox is a feed named `chat-<recipient>`. Its only audience member is the recipient, and it has no `audience.json`. It contains `messages/`, and `comments/` and `reactions/` for §6.4.

Every one of the user's devices writes its own chain into the same outbox (§8.3). The user's other devices replicate both outboxes of each chat (their own `out/` and the friend's `in/`), so a conversation continues seamlessly across desktop, laptop and phone.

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
| `friend.request_received` | `identity`, `request` (the `FRIEND_REQUEST` body) | adds to pending, unless the identity is already accepted or blocked |
| `friend.request_sent` | `identity` | adds to pending_out |
| `friend.accepted` | `identity`, `name`, `relay`, `audiences` | per identity: the **latest event by ULID wins** among `accepted` / `rejected` / `removed` / `blocked` |
| `friend.rejected` · `friend.removed` · `friend.blocked` · `friend.unblocked` | `identity` | same, latest by ULID wins |
| `audience.created` · `audience.deleted` | `name` | latest by ULID wins, per audience name |
| `audience.member_added` · `audience.member_removed` | `name`, `identity` | latest by ULID wins, per (audience, identity) |
| `read.marker` | `feed` (feed_id), `upto` (ULID) | **maximum** `upto` wins (monotonic) |
| `setting.set` | `key`, `value` (string, integer or boolean) | latest by ULID wins, per key. Only keys marked *shared* in §15 are synced. |

- **State** is the fold of all events in ULID order (ties broken by `signer`), using the rules above. Unknown events MUST be preserved and ignored.
- **Compaction:** a device MAY write `state.json`, a signed JSON document (`type: "self-state"`, `upto: <ULID>`) with the folded state. Events older than a `state.json` that every own device has acknowledged in its presence document (`self_upto`) MAY be pruned.
- **Relationship to feeds:** accepting a friend writes `friend.accepted` **and** updates `audience.json` of the affected feeds. `audience.json` stays the authority for access control (§11), and the self feed is the authority for the user's *intent*. On conflict, a device reconciles `audience.json` to match the folded self state.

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
  "snapshot": false,
  "ops": [
    { "op": "add", "path": "posts/2026/09/01J8Z3X9QK.md", "hash": "blake3:…", "size": 812, "kind": "post" },
    { "op": "add", "path": "media/2026/09/01J8Z3X9QK/thumb.webp", "hash": "blake3:…", "size": 18344, "kind": "thumb" },
    { "op": "add", "path": "media/2026/09/01J8Z3X9QK/trip.mp4", "hash": "blake3:…", "size": 4294967296,
      "kind": "media", "blob": "hashseq", "part_size": 33554432 },
    { "op": "remove", "path": "posts/2026/08/01J7…" }
  ],
  "sig": "ed25519:…"
}
```

- **`kind`** is one of `post`, `comment`, `reaction`, `edit`, `delete`, `chat`, `profile`, `media`, `thumb`, `state`, `event` (self-feed events, §7.5).
- **Chains:** `seq` starts at 1 per (feed, signer), and `prev` is `null` for seq 1. Each subsequent batch MUST have `seq = prev.seq + 1`, and `prev` MUST be the BLAKE3 hash of the previous batch's bytes.
- **`add`** creates a path, or replaces it for state documents and `profile.md`. Content records MUST NOT be replaced.
- **`remove`** deletes a path.
- **Snapshots:** a batch with `"snapshot": true` MUST list, as `add` ops, the **complete current file set** of the feed as seen by this signer's chain, merged with all the owner's chains the signer knows of.
  - Authors SHOULD write a snapshot every `snapshot_interval_days` (default 30), and after retention prunes their own history.
  - **Omission from a snapshot isn't a removal.** Only explicit `remove` ops remove files at receivers.

### 8.2 Head

It's stored at `.manifest/<signer>/head.json`.

```json
{ "format": 1, "type": "head", "feed": "<feed_id>", "owner": "bb1q…", "signer": "bbs1q…",
  "seq": 124, "batch": "blake3:…", "last_snapshot": 118, "audience": "blake3:…", "time": "…",
  "sig": "ed25519:…" }
```

`audience` is the hash of the current `audience.json`, and it's `null` for chat outboxes.

### 8.3 Feed state

A feed's state is the **union of all its chains** (one per `full` device of the owner), applied in the order `(ULID of the record or path, then signer)`.

Paths never collide between devices, because records use ULIDs. State documents are resolved by `seq` (§7.1).

### 8.4 Receiver rules

A receiver MUST:
1. Verify the head and batch signatures, and that `signer` is a valid device of `owner` (including revocation limits).
2. Verify the hash chain from its last known batch to the new head.
   - If it's behind by more than the author retains, it MAY start from `last_snapshot`.
   - It MUST NOT accept a batch whose `seq` it already holds with different content. That's a **fork**: quarantine it, and flag the device to the user.
3. Enforce limits (§16) and path rules (§4.1).
4. Fetch blobs according to the media policy (§14). Records and state documents are always fetched.
5. Write a file into the folder only after its hash (and `file_hash` for hash sequences) has been verified.

---

## 9. Network protocol `bitbook/1`

### 9.1 Transport

- **Iroh 1.2.0 QUIC** connections between endpoint keys.
- **ALPNs:**
  - `bitbook/1`: BitBook request/response messages (this section)
  - the iroh-blobs ALPN: blob transfer (§11)
  - the iroh-gossip ALPN: announcements (§9.4)
- **Messages:** one request and one response per bidirectional stream. Each message is a **UTF-8 JSON object, at most 1 MiB**, framed with a 4-byte big-endian length prefix.
- Messages aren't signed themselves. The sender is authenticated by its endpoint key, and embedded documents carry their own signatures.

### 9.2 Invites (face to face)

An invite is shown as a QR code containing the URI `bitbook:invite?d=<base64url(JSON)>`:

```json
{ "format": 1, "type": "invite", "identity": "bb1q…", "name": "A",
  "endpoints": ["bbe1q…"], "addrs": ["192.168.1.20:41641"], "relay": "https://relay.example.org",
  "token": "<16 random bytes b64u>", "expires": "2026-09-25T14:32:00Z" }
```

- The invite isn't signed. Its authenticity comes from the physical, face-to-face scan.
- The token is single-use and stored in `.local/invites.json`. It expires after 24 hours by default.

### 9.3 Messages

| Type | Direction | Fields | Response |
|---|---|---|---|
| `FRIEND_REQUEST` | invitee → inviter | `token`, `devices` (the invitee's identity-signed `devices.json`), `profile` (the text of `profile.md`) | `FRIEND_PENDING` or `ERROR` |
| `FRIEND_ACCEPT` | inviter → invitee (after the user approves) | `devices`, `profile`, `audiences` (feed names the invitee may read), `relay` | `FRIEND_ACCEPT_ACK` with the invitee's `audiences` and `relay` |
| `FRIEND_REJECT` | inviter → invitee (optional) | `devices` (so the invitee can bind the sender, see below) | `OK` |
| `UNFRIEND` | either way (optional courtesy) | none | `OK` |
| `HEADS_QUERY` | any friend | `feeds`: list of `feed_id` | `HEADS`: `heads[]`, **only** for feeds the requester may read (§11). Others are silently omitted. |
| `DEVICE_ANNOUNCE` | new, unknown device of a friend (§3.6) | `devices` (a higher `seq`, identity-signed) | `OK`: the receiver asks its user to approve. Or `DEVICES_CURRENT` with the receiver's held `devices.json`, if it's the same or a higher `seq`. |
| `DEVICE_PAIR` | existing own device → new device (§3.5) | `token`, `identity`, `devices` (the new identity-signed `devices.json` including the new device), `role`, optionally `identity_key` (only on explicit user choice) | `PAIR_ACK` after the user confirms the 6-digit code on the new device, or `ERROR` |
| `ERROR` | response | `code`, `message` | none |

**Rules for unknown endpoints (not on the allowlist):**
- They MAY open only `bitbook/1`, and MAY send exactly one message:
  - `FRIEND_REQUEST`, with a valid unexpired invite token
  - `DEVICE_ANNOUNCE`, whose `devices` MUST be signed by the identity key of an existing friend
  - `DEVICE_PAIR`, only to a device in pairing mode, with its valid unexpired pairing token
  - `FRIEND_ACCEPT` or `FRIEND_REJECT`, only from an endpoint listed in an invite this node scanned and sent a `FRIEND_REQUEST` for (a `pending_out` entry). That's how the inviter's reply reaches the invitee before they're friends.
- Anything else MUST close the connection. Nodes MUST rate-limit these attempts.

**Binding the connection to the documents:** for `FRIEND_REQUEST`, `FRIEND_ACCEPT`, `DEVICE_ANNOUNCE` and `DEVICE_PAIR`, the receiver MUST check that the connection's authenticated remote endpoint key appears in the embedded `devices` document, and that the document is validly signed by its identity key. Otherwise it MUST reject the message with `not_allowed`. For `FRIEND_ACCEPT` and `FRIEND_REJECT`, the `devices` identity MUST also equal the `identity` in the scanned invite. That stops a third party from answering on the inviter's behalf.
- **[OPEN]** Confirm that the iroh `incoming_filter` and protocol router allow "`bitbook/1` only" for unknown endpoints (Stage 0, V1).

**Error codes:** `bad_request`, `invalid_token`, `expired_token`, `not_allowed`, `too_large`, `rate_limited`, `internal`.

### 9.4 Gossip

```
topic_id = BLAKE3.derive_key("bitbook/v1/gossip-topic", feed_id_bytes)
```

- Nodes join the topics of feeds they may read. The bootstrap peers are the feed owner's devices and the known mesh peers.
- **Message:** `{ "type": "HEAD_ANNOUNCE", "head": <head> }`, at most 4 KiB.
- Receivers verify the head (§8.4) before acting on it.
- Gossip only happens over friends-only connections (§11.1), so knowing a `topic_id` alone gives no access.

---

## 10. Finding peers

### 10.1 Iroh configuration (normative)

- The endpoint MUST be built from `Builder::empty()`: **no n0 DNS lookup and no n0 relays**.
- **Relays:** `RelayMode::Custom`, listing only the relays configured by the user, plus friends' relays learned from `FRIEND_ACCEPT`, the ack, and presence.
- **Address lookup:**
  - Mainline DHT with the default `relay_only` address filter. Publishing can be turned off (`dht_publish = false`).
  - mDNS.
- Nodes MUST NOT contact any n0-operated service.

### 10.2 Lookup order

1. mDNS
2. last known direct addresses
3. addresses from friends' presence documents
4. DHT (which yields the home relay)
5. connect via the relay, and let Iroh upgrade to a direct connection

### 10.3 Presence

It's stored at `feeds/main/presence/<device-endpoint>.json`, one per device, and signed by that device's signing key.

```json
{ "format": 1, "type": "presence", "owner": "bb1q…", "endpoint": "bbe1q…", "seq": 301,
  "time": "…", "addrs": ["203.0.113.7:41641", "[2001:db8::7]:41641"], "relay": "https://relay.example.org",
  "instance": "<16 random bytes b64u, new at every start>", "self_upto": "<ULID>",
  "signer": "bbs1q…", "sig": "ed25519:…" }
```

`instance` is used for duplicate-device detection (§3.7), and `self_upto` for self-feed compaction (§7.5).

- It's updated when addresses change, at most once per 5 minutes.
- **Direct IP addresses are shared only here**, never on the DHT.

---

## 11. Access control

### 11.1 Connections

A node MUST accept a connection on the blobs and gossip ALPNs only from endpoint keys of:
- its own non-revoked devices, and
- non-revoked devices of **accepted** friends.

Connections whose remote endpoint ID is unknown (`None`) MUST be rejected. Unknown endpoints are limited to §9.3.

### 11.2 Blob requests

A node MUST serve a blob only if:
- the requester is one of the node's own devices, **or**
- the blob belongs to a feed (own, or received with mesh allowed) whose current audience includes the requester's identity.

It MUST reject other requests with `AbortReason::Permission`. The sidecar maps `connection_id → endpoint → identity` (analysis §5.4). **Push requests MUST be disabled.**

### 11.3 Mesh

A node MAY serve friend X's feed data (heads, batches, blobs) to requester R only if **all** of these hold:
1. R is an accepted friend of the node
2. R is in the latest verified `audience.json` of that feed
3. that `audience.json` has `mesh: true`

Chat outboxes are never mesh-served. They're served only by their owner's devices, to the recipient, and to the owner's other devices.

### 11.4 Self feed

The self feed MUST be served **only to the owner's own non-revoked devices** with role `full` or `node`. It MUST NOT be mesh-served, MUST NOT be served to friends, and MUST NOT be given to `storage` nodes. Its `topic_id` MUST only be joined by own devices.

---

## 12. Per-audience encryption (semi-trusted storage nodes)

**[OPEN]** The scheme below is a draft. Before freezing, it must be reviewed against `p2panda-encryption` (analysis §12.1), and the chunked AEAD construction must be fixed.

- Each audience feed has a 32-byte random **content key per epoch** (`audience.json → epoch`). A new epoch starts when a member is removed.
- **Key distribution:** for each member, the epoch key is wrapped with an X25519 sealed box to that member's key, derived from their identity Ed25519 key (libsodium `crypto_sign_ed25519_pk_to_curve25519`). Wrapped keys are published in `keys/<epoch>.json` (signed JSON, `type: "epoch-keys"`), which is itself only served to members.
- **Storage nodes** (`role: "storage"`) receive **ciphertext copies** only:
  - Each blob is encrypted with XChaCha20-Poly1305 in 64 KiB chunks, with a per-blob random nonce prefix, a chunk counter and a final flag.
  - An encrypted mirror index maps plaintext hash → ciphertext hash. The index is itself encrypted.
- Members who fetch from a storage node decrypt locally, and MUST verify the plaintext against the plaintext hash in the batch.
- Encryption isn't used between friends directly. That traffic is already end-to-end encrypted by TLS, and friends are the intended readers.

---

## 13. Retention and deletion

- **Receiver retention:** each node deletes received records and media older than `retention.months` (default 6, by ULID time) and never re-fetches them. This is local and never signalled to others.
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
| Large-file threshold (author side) | 256 MiB, which means `hashseq` with 32 MiB parts |
| Seeding window | parts kept 14 days after download, then only the reassembled file is kept |
| Max attachment size (author side) | 2 GiB |

Download order uses `Shuffled` providers: the owner's devices plus mesh-eligible friends known to have the blob.

---

## 15. `bitbook.toml`

```toml
[retention]
months = 6
snapshot_interval_days = 30

[storage]
disk_cap_gb = 50

[media]
auto_download_mb = 50
close_friends_auto_download_mb = 500
max_attachment_mb = 2048
chunk_threshold_mb = 256
part_size_mb = 32
seeding_window_days = 14
downscale_video_1080p = false

[network]
relays = ["https://relay.example.org"]
dht = true
dht_publish = true
mdns = true

[unlock]
mode = "passphrase"   # passphrase | keyring | plaintext (headless nodes only)
```

**Shared vs device-local settings.**
- **Shared** (synced through the self feed as `setting.set`): `retention.months`, `media.max_attachment_mb`, `media.chunk_threshold_mb`, `media.part_size_mb`, `media.downscale_video_1080p` and `network.relays`.
- **Device-local** (never synced): `storage.*`, `media.auto_download_mb`, `media.close_friends_auto_download_mb`, `media.seeding_window_days`, `network.dht*`, `network.mdns` and `unlock.*`.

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
| Future-dated records | ULID time more than 24 h ahead of the receiver's clock is displayed at receipt time |

---

## 17. Versioning and open items

### 17.1 Versioning

- Every file and document carries `format: 1`.
- Receivers MUST ignore unknown fields (keeping them in signed data) and MUST store but not display unknown `kind`s.
- An incompatible change requires `format: 2` **and** the ALPN `bitbook/2`. Nodes SHOULD support the previous version for at least one major release.

### 17.2 Open items (resolve in Stage 0, then freeze)

1. §9.3: allowing only `bitbook/1` for unknown endpoints, using the iroh 1.2.0 router and `incoming_filter`.
2. §12: final encryption construction (chunked AEAD, mirror index), reviewed against p2panda-encryption.
3. §6.8 and §8.1: confirm that iroh-blobs' hash-sequence format and `SplitStrategy::Split` behave as assumed with 32 MiB parts, or adjust the part size.
4. §2.2: confirm bech32m libraries for C# and Rust, or switch to a simpler encoding.
5. §3.3: confirm that separate endpoint and signing keys work cleanly with the sidecar's key handling.
6. §8.3: define deterministic merge ordering for state documents across devices with equal `seq` (the current tie-break is `signer`).
7. §10.1: confirm that no traffic reaches n0 services, via network capture (Stage 0, V2).
8. §16: tune limits after the soak and scale tests.
9. §3.5: review the pairing confirmation code (a 20-bit, 6-digit comparison) and the identity-key transfer inside `DEVICE_PAIR` against the threat model.
10. §3.7: confirm that a machine ID is available and stable on every target OS (including a future Android), and that the check can't lock out legitimate moves.
11. §7.5: confirm that the self-feed merge rules cover every concurrent case (property tests), and define the acknowledgement rule for compaction precisely.
