# BitBook: Feasibility Analysis and Final Approach

*A FOSS, private, friend-to-friend social network built on .NET 10 / C#*

*Status: **final approach**, 2026-09-24. BitBook is built as a complete product (v1.0), not an MVP. Revision history is in §17.*

*Companion documents:*
- *[SPEC.md](SPEC.md): normative formats and protocol. Where this document and SPEC.md differ in detail, SPEC.md wins.*
- *[DESIGN.md](DESIGN.md): the GUI design (Material 3, tokens, adaptive layout, media).*
- *[TODO.md](TODO.md): the execution plan and progress.*
- *[AGENTS.md](AGENTS.md): working rules for the repository (the DOX root). `CLAUDE.md` imports it.*

---

## 1. Executive summary

**Verdict: feasible.** Your social life stored in one folder you own, shared only with friends you've met face to face, synced peer-to-peer with **no central server**, ads or tracking. That's achievable with today's tools. The hardest infrastructure (encrypted connections, getting through home routers, relays, verified file transfer) already exists in **Iroh 1.2.0**. What's left to build is BitBook itself.

**The approach, in one sentence:**
> BitBook is written in C#: GUI, CLI, daemon, and its **own folder sync protocol**. Networking is **Iroh 1.7.0**, run in a small **Rust sidecar**, with all of n0's hosted services **turned off** and replaced by serverless peer lookup and friend-run relays.

**Decisions made:**

| Area | Decision |
|---|---|
| Product scope | A full v1.0 product. No MVP release. |
| Languages | C# on .NET 10 for everything, plus a thin Rust sidecar for networking |
| GUI | Avalonia app (not a web app, not MAUI). Desktop in v1.0, with the UI structured so an Android phone and tablet app can reuse it later (§10.1). |
| Networking | **Iroh 1.7.0**, pinned. n0 DNS lookup and n0 relays disabled. |
| Folder sync | **BitBook's own protocol:** single-writer feeds and signed manifest batches over iroh-blobs and iroh-gossip |
| Finding peers | Face-to-face QR invite, then local network (mDNS), Mainline DHT (relay URL only), and friend-shared presence |
| Relays | Friend-run `iroh-relay`, **one per friend circle** |
| Large files | Split into parts, downloaded in parallel from several friends |
| Local index | SQLite, as a rebuildable cache |
| Encryption | Friends-only connections, TLS 1.3, everything signed. Per-audience encryption for semi-trusted always-on nodes. |
| Multi-device | Supported in v1.0 (per-device chains) |
| Plugins | C# plugins in v1.0, **out of process**, through a permissioned plugin API (§9.1) |
| **Not used** | BitTorrent (§3), Syncthing (§11) |

**How the original idea changed:**

| # | Original assumption | Problem | Final design |
|---|---|---|---|
| 1 | "BitTorrent syncs the folders and files" | BitTorrent downloads fixed, pre-agreed files and can't announce changes (§3) | BitBook's own sync protocol, carried by Iroh (§5–§6) |
| 2 | "Encrypt with the private key; only the public-key owner can read it" | Backwards. Encrypting with a private key is *signing*, which anyone can check and therefore read. | Only friends can connect, traffic is encrypted, and everything is signed (§7.4) |
| 3 | "Both daemons must be online at the same time" | Friends' laptops rarely overlap | Mutual-friend mesh, plus optional always-on nodes (§7.6) |
| 4 | "B adds A's public key, A gets notified" | A key alone contains no network address | QR invite with keys, addresses and a token, then connection by public key (§7.2, §7.5) |
| 5 | "GUI uses the CLI in the background" | Fragile, and can't stream live progress | The daemon is the core, and the GUI and CLI are both clients of it (§9) |

**Is it better than Scuttlebutt?** In specific ways, yes: deletion and retention, large media, a readable folder, multi-device, private by default, and a native desktop app. Scuttlebutt is more mature as a protocol, so borrow from its design (§12).

---

## 2. The idea

- Each user generates a **public/private key pair**. The public key is their identity.
- A **daemon** runs in the background and syncs data with friends' daemons peer to peer.
- A **CLI** and an **Avalonia desktop GUI** sit on top of the daemon.
- **Friendship** is mutual and approval-based. Keys are exchanged **face to face**, so friend suggestions and public discovery aren't needed.
- All data lives in **one folder** of subfolders and Markdown files. The GUI visualizes this folder, the way Logseq does.
- **Posts** are Markdown plus attached media. They replicate to friends and show up on their timelines.
- Friends who hold the same data help deliver it to other friends.
- **Sync progress** is visible. A post appears only once it's complete.
- **Retention** is 6 months by default and configurable, depending on disk space.
- **Portability**: copy the folder to a new machine, enter the key, and everything works.
- **No central server** of any kind.

---

## 3. Why BitTorrent isn't used

**BitTorrent doesn't sync folders.** It downloads a fixed set of files that were decided in advance.

**A torrent is a frozen snapshot.** A torrent is identified by a hash of its file list and contents. Add or change one file and you get a **different torrent with a different ID**. There's no "the folder has changed" message.

**What happens when UserA posts:**

1. A's `posts/` folder is shared as torrent `abc123`, and B has downloaded it.
2. A writes `hello.md`, so A's daemon builds a new torrent, `def456`.
3. **B has no way of knowing `def456` exists.** B's client is still looking at `abc123`.
4. A's daemon has to tell B "my folder is now `def456`". **BitTorrent has no message for that.**
5. Only then can B join the new swarm and download `hello.md`.

That "tell my friends what's new" channel *is* the real sync protocol, and BitTorrent doesn't provide it. Resilio Sync (formerly *BitTorrent Sync*) had to build one on top. BEP 46 "mutable torrents" is barely supported, and it leaks who follows whom on the public DHT.

**BitTorrent's real strength is one BitBook doesn't want:** huge public swarms of strangers. Its wire protocol isn't authenticated, and its public peer discovery reveals who has which file.

**Everything BitTorrent would have done is covered:**

| BitTorrent feature | In BitBook |
|---|---|
| Split files into pieces and verify each one | iroh-blobs: BLAKE3 verified streaming |
| Resume interrupted downloads | iroh-blobs fetches only missing ranges |
| Download from several peers in parallel | Large files split into parts, fetched from several friends (§7.12) |
| Find peers, get through NAT | Iroh: connect by key, DHT and mDNS lookup, hole punching, relays |
| Notice changes and announce them | Not possible in BitTorrent. BitBook manifests plus iroh-gossip. |

**Analogy:** BitTorrent is a *delivery truck* with no *notification service*. In BitBook, the **signed manifest** is the list of tracking numbers, **iroh-gossip** is the notification service, and **iroh-blobs** is the truck.

---

## 4. The components

```
 [Avalonia GUI]     [CLI]            ← C#, thin clients
        \            /
      gRPC (local socket)
             |
        [Daemon]  ─── Core library, SQLite index   ← C#, sync logic lives here
             |
      gRPC (local socket)
             |
     [bitbook-net sidecar]           ← Rust: iroh 1.7.0 + iroh-blobs + iroh-gossip
             |
      internet / LAN (QUIC, encrypted)
             |
   friends' daemons · friend relays · always-on nodes
```

| # | Component | Language | Role |
|---|---|---|---|
| 1 | **Avalonia GUI** | C# | Timeline, compose, chats, comments, friends and QR codes, sync progress, settings |
| 2 | **CLI** (`bitbook`) | C# | Every function, for scripting and headless machines |
| 3 | **Local API contract** | `.proto` | gRPC over a Unix domain socket or named pipe: commands plus streamed events |
| 4 | **Daemon** (`bitbookd`) | C# | The brain: identity and signing, friends, **the feed sync engine**, file watcher, retention, media policy, encryption, and supervising the sidecar |
| 5 | **Core library** | C# | Folder layout, file formats, manifests, signatures. Shared by the daemon and CLI. |
| 6 | **Local index** | SQLite | Timeline, search, counts, read state. A rebuildable cache (§7.11). |
| 7 | **`bitbook-net` sidecar** | Rust | Hosts Iroh (connections, hole punching), iroh-blobs (transfer), iroh-gossip (announcements), DHT and mDNS lookup, the friends-only allowlist and per-feed access lists |
| 8 | **Relay** (run by one friend per circle) | `iroh-relay` | Coordinates hole punching and forwards traffic when direct connections fail (§5.4) |
| 9 | **Always-on node** (optional deployment) | same daemon + sidecar, headless | A Raspberry Pi, NAS or VPS that keeps a feed available when laptops are off |
| 10 | **Protocol spec** | [SPEC.md](SPEC.md) | File formats, batches, snapshots, `bitbook/1` messages, invite QR. Frozen at the end of Stage 0. |
| 11 | **Packaging** | per OS | Installers bundling the sidecar and registering the daemon, plus the relay and node recipes |
| 12 | **Plugin host and SDK** | C# | The host in the daemon (install, launch, permissions), `plugin.proto`, and the NuGet SDK for plugin authors. Plugins are separate processes (§9.1). |

**Folder sync is BitBook's own code** in the daemon, built on Iroh:

| Job | Who does it |
|---|---|
| "What changed in A's feed?" | **BitBook**: signed manifest batches (§6) |
| "Tell friends something changed" | **iroh-gossip**, plus direct head queries |
| "Move the bytes, verified and resumable" | **iroh-blobs** |
| "Turn received blobs back into files in the folder" | **BitBook** daemon |

---

## 5. Networking: Iroh 1.7.0

[Iroh](https://github.com/n0-computer/iroh) (by n0-computer; *not* Hyperledger Iroha, which is an unrelated blockchain project) is a Rust library that "adds QUIC + NAT traversal to your apps". Its tagline is *"dial keys, not IPs"*.

### 5.1 Facts (checked 2026-09-24)

- **Version:** 1.0 was released on 15 June 2026. **BitBook uses v1.7.0** (released 10 December 2026), pinned exactly; 1.2.0 until 2027-01-01 (TODO 5.45: nine published security notices concerned it or its relay). Releases since 1.0 have still included some breaking changes (for example a serialization fix in 1.1.0), so upgrades are deliberate.
- **License:** dual MIT / Apache-2.0.
- **Connections:** an endpoint is identified by an Ed25519 public key (its *EndpointId*). Iroh connects directly when possible and "falls back to relay servers if necessary".
- **Add-on crates used by BitBook:**
  - **iroh-blobs 0.105.0** (depends on iroh ^1.0; 0.103.0 until 2027-01-01): BLAKE3 content-addressed transfer. It verifies each chunk on both sides, resumes, and supports range requests. ⚠️ Its docs say it's "not yet considered production quality" (§5.4).
  - **iroh-gossip 0.103.0** (released 16 November 2026, depends on iroh ^1.4; 0.101.0 until 2027-01-01): topic-based broadcast using epidemic broadcast trees.
  - **iroh-mainline-address-lookup 0.6.1:** signed endpoint records on the BitTorrent Mainline DHT. It needs no central party.
  - **iroh-mdns-address-lookup:** discovery on the local network.
  - Not used: **iroh-docs**, because BitBook's feeds are single-writer and don't need a multi-writer store.
- **Relays** coordinate hole punching ("when two endpoints first connect, they exchange network information through the relay to attempt a direct P2P connection") and forward traffic when a direct connection fails. `iroh-relay` can be self-hosted:
  - official binaries for Linux x86_64 and aarch64 (gnu and musl), macOS x86_64 and arm64, and Windows x86_64, plus Docker
  - it needs a **domain name, TLS certificates (Let's Encrypt works), and ports 80/443**
- **Platforms (Rust core):** Linux x86_64, aarch64 and armv7, macOS x86_64 and arm64, Windows x86_64 and aarch64, iOS, Android.
- **Other languages:** there's no C# binding. The C bindings (`iroh-c-ffi`) cover only basic connections and streams (no blobs or gossip), and must be built from source. BitBook doesn't use them.

### 5.2 Why Iroh fits

| BitBook need | Iroh |
|---|---|
| "My key is my identity" | Connect **by public key**. No IP address, account or server. |
| No central server | DHT and mDNS lookup built in. n0's DNS and relays can be switched off. |
| Getting through home routers | Hole punching over QUIC, coordinated by a relay, with relay fallback |
| Verified, resumable media | iroh-blobs |
| "Something new was posted" | iroh-gossip |
| 150+ friends | One endpoint, many connections. The cost depends on BitBook's own protocol design. |

### 5.3 The Rust sidecar

Blobs, gossip and address lookup exist only as Rust crates. So `bitbook-net` is a **thin Rust program** (an estimated few thousand lines) that wraps them and exposes a narrow gRPC API to the daemon. **All social and sync logic stays in C#.**

Sidecar API, daemon ↔ `bitbook-net`, gRPC over a local socket:

```
Endpoint:  Start(deviceKey, relays[], lookup{dht, mdns, publish}), GetMyAddresses()
Peers:     SetAllowlist(endpointIds[]), AddPeerAddressHints(endpointId, addrs[])
           Request(endpointId, bytes) -> bytes      # "bitbook/1" RPC: friend requests, head queries
           stream IncomingRequests
Blobs:     AddFile(path) -> hash, AddChunked(path, partSize) -> hashSeq
           Fetch(hash|hashSeq, fromPeers[], split) , stream Progress
           SetAcl(feed, hashes[], endpointIds[])    # who may download what
           Drop(hash)                               # retention / seeding window
Gossip:    Join(topicId, bootstrapPeers[]), Broadcast(topicId, bytes), stream Messages
Events:    stream PeerConnected / PeerDisconnected / ConnectionType(direct|relay)
```

### 5.4 Verified behaviour and required configuration

Checked against the docs, the API reference (docs.rs) and the source code. It must also be confirmed in running code in Stage 0 (§14).

**1. Friends-only access, enforced at three levels:**
1. **Before the handshake:** `RouterBuilder::incoming_filter()` "decides whether to accept an incoming connection before the TLS handshake completes". It may use `Incoming::decrypt` to learn who is connecting, which is relatively expensive, so check cheap signals first.
2. **On connect (blob protocol):** `EventMask.connected = ConnectMode::Intercept` ("can reject incoming connections"). `ClientConnected` carries `endpoint_id: Option<EndpointId>`. The sidecar rejects anyone not on the allowlist, **and rejects `None`**, so it fails closed.
3. **Per request (per-feed access lists):** `get` and `get_many` are set to `RequestMode::Intercept` and rejected with `AbortReason::Permission`. `RequestReceived` only has a `connection_id`, so the sidecar maps `connection_id → endpoint_id` from `ClientConnected`. **Push** (writing into your store) stays disabled, as in `EventMask::DEFAULT`.

**2. DHT privacy:** the default `AddrFilter::relay_only` "avoids leaking IP addresses to the public DHT". Records contain **your endpoint ID and home relay URL, not your IP**. They're signed (pkarr), not encrypted. `no_publish()` allows "look up others, but don't publish me". **Direct IP addresses are shared only with friends**, via `presence.json` (§7.5).

**3. Platforms:** the Rust core and the official relay binaries cover everything BitBook ships on, including 64-bit Raspberry Pi. The sidecar is cross-compiled in CI for every target.

**4. No n0 services:** `RelayMode` is one of `Disabled`, `Default` (n0), `Staging` (n0) or `Custom(RelayMap)`. The default builder uses "N0 DNS and N0 relays". **`Builder::empty()`** "creates an empty builder with no address lookup services, and `RelayMode::Disabled`". **Verified on the wire (2026-09-25, docs/validation/V2.md):** 600 s under strace showed no n0 address and no n0 DNS name.

```rust
Endpoint::builder(presets::Minimal)                // Builder::empty() + TLS provider: no n0 DNS, no relays (V1)
    .relay_mode(RelayMode::Custom(friend_relays))  // only relays run by the friend circle
    .address_lookup(dht_lookup)                    // Mainline DHT, relay_only filter (default)
    .address_lookup(mdns_lookup)                   // local network
    // + incoming_filter and blob ConnectMode/RequestMode::Intercept for friends-only access
```

*(Illustrative. **Corrected by V1:** start from `Endpoint::builder(presets::Minimal)` (`Builder::empty()` plus the mandatory TLS crypto provider), and enforce friends-only access with the `EndpointHooks::after_handshake` hook. See `native/bitbook-net/src/endpoint.rs` and `access.rs`.)*

**Consequence:** relays coordinate hole punching, so without one, two friends behind home routers can probably connect only on the same LAN. **Every friend circle needs one relay** (§7.5).

*(Revised 2026-12-19, TODO 5.15, from iroh 1.2.0's source: iroh learns its public address only from relays (QAD) or the router (portmapper), and punches holes only inside a connection that already works. BitBook now supplies both from friends instead (SPEC 1.3 §9.5): a friend's answer says where it sees the device, which advertises that to friends, and a mutual friend both can reach introduces two devices so they dial each other at once. That covers most home routers (endpoint-independent mapping) without a relay; symmetric NATs (some mobile and carrier networks) still need one, so a relay stays recommended, not required. Measured only on the in-memory router model so far; a real-network check is V6.)*

**5. The iroh-blobs quality caveat:**
- iroh-blobs 0.103.0, the version for iroh 1.x, says it's "not yet considered production quality" and points to 0.35 for production.
- 0.35 requires the pre-1.0 **iroh ^0.35**, which rules it out, because BitBook is on iroh 1.2.0.

**Will it become stable?** Probably, but **there's no published timeline or commitment**. The evidence, as of 2026-09-24:

| Signal | Finding |
|---|---|
| Release cadence | Roughly monthly through 2026: 0.99 (March), 0.100 (April), 0.102 (May), **0.103.0 (15 June: "update to iroh 1.0")** |
| Commits on `main` | **None since 15 June 2026** (over 3 months) |
| Work in progress | Open PRs updated up to 23 September. They include *"harden durability recovery, GC, and provider shutdown"*, which suggests durability issues are known and being worked on. |
| Roadmap | None published. The README still says "not yet considered production quality". |
| Ecosystem | iroh itself is active (commits on 21 September) and n0 ships its add-on crates together, but that isn't a promise for iroh-blobs |

**Stance:** betting on iroh-blobs 0.103.x is reasonable, because v1.0 is more than a year away and it's the maintained line for iroh 1.x. But **v1.0 must not depend on it becoming stable in time**. The safeguards:
1. iroh-blobs is only ever used **behind the sidecar's Blobs API**
2. exact version pins
3. Stage 0 soak tests
4. a working fallback design (below)
5. **tracking, and if possible contributing to**, the durability PR

**Release gate:** before v1.0, either iroh-blobs has a release its authors consider production quality, or BitBook's own soak and durability tests pass on the pinned version, or BitBook ships its own transfer.

**Decision rule:** BitBook builds on **iroh-blobs 0.103.x behind the sidecar's Blobs API**. Stage 0 soak tests (§14) decide whether it's good enough for v1.0. If not, the sidecar gets **BitBook's own chunked, BLAKE3-verified transfer over plain iroh streams**, behind the **same Blobs API**, with no change to the daemon or the folder format.

---

## 6. BitBook's feed sync protocol

This is the heart of the product. It stays simple because of one rule:

> **Single writer:** each feed has exactly one author. Files have unique, time-sorted names (ULIDs) and are **never edited in place**. Edits and deletes are new records that reference the original.

So there are **no merge conflicts**. Syncing is only ever "fetch what's new".

### 6.1 Manifest batches

- Every file in a feed is a **blob**, identified by its BLAKE3 hash. Large media is a **hash sequence of parts** (§7.12).
- The author's daemon records changes in **manifest batches**: small signed JSON documents, each itself a blob. They're signed by the writing device's signing key (§7.1). The example below is illustrative, and the normative format is SPEC §8.

```json
{
  "format": 1,
  "owner": "bb1q…",              // author identity key
  "signer": "bbs1q…",            // signing key of the author's device that wrote this batch
  "seq": 124,
  "prev": "blake3:7f3a…",        // previous batch (hash chain)
  "ops": [
    { "op": "add", "path": "posts/2026/09/01J8Z3X9QK.md", "hash": "blake3:…", "size": 812, "kind": "post" },
    { "op": "add", "path": "media/2026/09/01J8Z3X9QK/thumb.webp", "hash": "blake3:…", "size": 18344, "kind": "thumb" },
    { "op": "add", "path": "media/2026/09/01J8Z3X9QK/trip.mp4", "hash": "blake3:…", "size": 4294967296,
      "kind": "media", "blob": "hashseq", "part_size": 33554432 }
  ],
  "sig": "ed25519:…"
}
```

- The **head** (latest batch hash plus `seq`, signed) is what friends track.
- **Snapshots:** periodically (monthly by default), and whenever retention prunes history, the author writes a `"snapshot": true` batch listing the *entire* current file set. Friends who are far behind, and new friends, start from the latest snapshot. This is what makes retention compatible with a hash chain.

### 6.2 Sync flow

```
A posts ─► A's daemon writes files → adds blobs via sidecar → writes batch #124 → new head
       ─► gossip on A's feed topic: "head = #124 (blake3:…)"          (push, when friends are online)

B (now or later) ─► learns head #124  (gossip, or asks A or any mutual friend: "bitbook/1 HEAD?")
                 ─► fetches missing batches #122–#124, verifies signatures and the hash chain
                 ─► fetches blobs according to media policy (text + thumbnails now, full media per §7.9)
                    from A or any friend who has them; hashes make them tamper-proof
                 ─► writes files into feeds/<A>/…, updates the index → GUI shows the post
```

### 6.3 Multi-device without forks

**Each device writes its own batch chain** within its user's feed, so two devices posting at once never fork a chain. A user's feed is the **union** of their devices' chains. File names are unique ULIDs, so the union never conflicts. Devices are listed in a signed `devices.json` (§7.1).

### 6.4 Chats

Each chat is two single-writer feeds: **my outbox to you** and **your outbox to me**. Each is shared only with that one friend. The GUI interleaves them by ULID/timestamp into one conversation.

---

## 7. Design

### 7.1 Identity and keys

1. **Identity key** (Ed25519, via [NSec](https://nsec.rocks/)). This is *who you are*. It signs **only `devices.json`**, the list of your devices. It's backed up as a **24-word BIP39 recovery phrase** that encodes the key itself, shown once at `bitbook init`. Because everyday posting doesn't need it, it can even be kept offline.
2. **Device keys**, two Ed25519 pairs per device, stored encrypted in `identity/device-key.enc`:
   - the **endpoint key**: the Iroh transport identity that friends connect to
   - the **signing key**: signs posts, comments, batches, heads, audience lists and presence

Friends accept connections only from endpoint keys, and content only from signing keys, listed in their friends' identity-signed `devices.json` (SPEC §3).

**Why this split:**
- A lost or stolen laptop is **revoked** without changing your identity. Its old posts stay valid up to a recorded point, and anything after that is rejected.
- Always-on nodes carry **no identity key and no posting rights** (role `node`).
- Transport keys and content-signing keys are never reused across protocols.

**Key loss is permanent.** There's no server to reset it, so the recovery phrase matters.

### 7.2 Friend request flow (face to face)

1. A and B meet. A's GUI shows a **QR code** containing:
   - A's identity key
   - A's endpoint IDs
   - A's current direct addresses and relay
   - a one-time invite token
2. B scans it. B's daemon connects to A, often over the same Wi-Fi via mDNS, and sends a **signed friend request** with the token (`bitbook/1 FRIEND_REQUEST`).
3. A's GUI shows *"B wants to be friends"*. **A approves or rejects.**
4. On approval:
   - both exchange `profile.md` and `devices.json`
   - each adds the other's endpoint IDs to their allowlist
   - each grants the other access to the relevant feeds and chat outbox
   - each joins the other's gossip topic
   - each adds the other's relay to their relay map
5. Each daemon fetches the other's feed from the latest snapshot.

**Unfriend or block:** remove them from the allowlist and access lists, rotate the audience encryption key (§7.4), and optionally purge their data. **Unfriending isn't retroactive.** What they already downloaded, they keep.

### 7.3 Folder layout

A summary is below. The normative layout is SPEC §4.

```
BitBook/                                   # the one folder the user owns
├── bitbook.toml                           # settings: retention, disk cap, media policy, relays, lookup
├── identity/
│   ├── identity.pub                       # identity public key
│   ├── identity.key.enc                   # identity private key, passphrase-encrypted (optional on a device)
│   └── device-key.enc                     # this device's endpoint + signing keys, encrypted
├── feeds/
│   ├── main/                              # my main feed (only my devices write here)
│   │   ├── profile.md                     #   name, avatar, bio (signed)
│   │   ├── devices.json                   #   my devices (signed by the identity key)
│   │   ├── audience.json                  #   who may read this feed (signed)
│   │   ├── presence/<device>.json         #   my devices' current addresses + relays (§7.5)
│   │   ├── authors/<identity>.json        #   device lists of friends who commented (§7.7)
│   │   ├── posts/2026/09/01J8Z3X9QK.md    #   one post per file
│   │   ├── comments/…  reactions/…        #   comments and reactions on my posts, collected (§7.7)
│   │   ├── edits/…   deletes/…            #   edit/delete records pointing at originals
│   │   ├── media/2026/09/01J8Z3X9QK/
│   │   │   ├── thumb.webp                 #   always fetched
│   │   │   └── trip.mp4                   #   fetched per media policy (§7.9)
│   │   └── .manifest/<signing-key>/       #   my signed batch chain(s) + head
│   ├── self/                              # private state for my own devices only: friends, audiences, read markers (§7.10)
│   ├── aud-close/                         # audience feed, e.g. "close friends"
│   └── peers/<identity>/<feed>/           # friends' feeds, as received (read-only)
├── chats/
│   └── <friend-identity>/
│       ├── out/                           # my outbox to this friend
│       └── in/                            # their outbox to me
└── .local/                                # derived or ephemeral; safe to delete
    ├── blobs/                             # iroh-blobs store
    ├── index.db                           # SQLite cache (§7.11)
    ├── friends.json                       # materialized from the self feed
    ├── invites.json  quarantine/  logs/
```

**Example post** (`feeds/main/posts/2026/09/01J8Z3X9QK.md`; illustrative, see SPEC §6 for the required fields):

```markdown
---
format: 1
id: 01J8Z3X9QK…
author: bb1q…            # identity public key
created: 2026-09-24T14:32:00Z
audience: friends
attachments:
  - path: ../../media/2026/09/01J8Z3X9QK/trip.mp4
    thumb: ../../media/2026/09/01J8Z3X9QK/thumb.webp
    hash: blake3:9f86d0…
    size: 4294967296
sig: ed25519:MEUCIQ…     # signature over the file with this field removed
---
Road trip! 🚗
```

Everything a user writes is **plain, human-readable Markdown**, in keeping with the Logseq idea.

### 7.4 Privacy and encryption

**Who can read what:**
- **Only friends can connect.** There are three enforcement levels (§5.4).
- **Per-feed access lists.** Each feed's blobs are served only to its audience. Chat outboxes are served only to their one friend.
- **In transit:** QUIC with TLS 1.3, authenticated by endpoint keys on both sides. Relays forward bytes they can't read.
- **At rest on friends' disks:** plaintext, because friends are the intended readers. The installer recommends full-disk encryption (BitLocker, FileVault, LUKS).
- **Signed everything.** Content may arrive via a mutual friend, so every batch and file is verified, and anything invalid is quarantined.

**Per-audience encryption (v1.0), for semi-trusted always-on nodes** such as a VPS:
- Each audience feed has a random content key per **epoch**, wrapped for each member device's X25519 KEM key with **HPKE (RFC 9180)**. This replaced the earlier sealed-box plan on 2026-09-24 (docs/validation/V10.md: no C# library offers `crypto_box_seal`).
- Files stored on semi-trusted nodes are encrypted with XChaCha20-Poly1305, so the node stores and serves ciphertext only.
- Unfriending starts a new epoch, so the removed friend can't read anything posted afterwards.

**Limits, documented honestly:**
- **Unfriending isn't retroactive.**
- **DHT records reveal your relay and when you're online, not your IP** (§5.4). Users can choose `no_publish()` or switch the DHT off entirely.
- **Relay operators** can't read content, but probably see endpoint IDs and timing. Run relays within the friend circle.
- **Metadata:** friends see your IP and online times, and network observers see encrypted traffic between IPs. Tor-style anonymity is out of scope.

### 7.5 No central server: finding peers, NAT and relays

Face to face solves **introductions**. Afterwards, friends must **find each other again** as IP addresses change.

| Iroh default | In BitBook |
|---|---|
| DNS address lookup (n0 servers) | **Off** (`presets::Minimal`, i.e. `Builder::empty()` plus the TLS provider) |
| Relays (n0) | **Replaced** by friend-run relays (`RelayMode::Custom`) |
| DHT lookup | **On**, relay URL only. The user can choose `no_publish` or off. |
| mDNS | **Browse everywhere, announce only on trusted networks** (`network.mdns = "trusted"`). V2 (2026-09-25) showed that announcements carry the endpoint ID to the whole LAN. |

**How a friend's current address is found:**
1. **Local network (mDNS).** Instant at home, in the office, or when you meet.
2. **Mainline DHT, to find the relay.** A signed record gives your endpoint ID and home relay URL. A friend reaches you through that relay, and Iroh upgrades to a direct connection when it can.
3. **`presence.json` via friends, for direct addresses.** Your signed direct addresses and relays go only to friends, and spread through the mesh (§7.6).
4. **Last known addresses.**

**Getting through NAT:**
1. **A friend-run relay, one per circle.** It coordinates hole punching and forwards traffic when direct connections fail. BitBook ships a **one-command relay recipe** (Docker, or the official aarch64 binary on a Raspberry Pi) with dynamic-DNS and Let's Encrypt guidance.
2. **Hole punching over QUIC,** coordinated via the relay. Once it succeeds, traffic flows directly.
3. **IPv6** where available.
4. **Without a relay:** same LAN, or a public or port-forwarded address from `presence.json`, only.

**The hard limit:** networks that can't be hole-punched (typical for mobile data and some ISPs) stay relayed. A circle with no relay can't connect across the internet. **Onboarding requires each new circle to choose or set up a relay.**

### 7.6 Every user is a node: hops, mesh and always-on nodes

**Every running BitBook is an equal node.** It stores its user's feed plus the friends' feeds they may see, **serves** them to friends, and **fetches** from friends. There's no client/server split.

**Mutual-friend mesh.** Each audience feed's head carries a **signed audience list**. If B and C are both on A's list and are friends with each other, C may serve A's batches and blobs to B.

```
A posts (A's audience: B, C, D)

A ──► B ──► C        ✅ C is A's friend and B's friend. C can get A's post from B while A is offline.
          └─► D      ✅ same for D, and D can pass it on to other members of A's audience
B ──► E              ❌ E is B's friend but not A's. B's daemon won't serve A's feed to E.
```

- **Hops can chain** (A → B → C → D), as long as every node on the path is in A's audience and each pair is friends.
- **Nothing can be tampered with on the way:** everything is signed and hash-checked.
- **Gossip announcements** hop through the same group, so friends learn about new posts even without being online at the same time as the author.
- **Relays aren't hops.** They forward ciphertext and store nothing.
- **What can't be prevented:** B deliberately copying A's post and sending it to E, as on every platform.
- **Trade-off:** audience members can see each other's identity keys on the list. The mesh can be switched off per audience.

**Always-on nodes** (`bitbookd --headless` plus the sidecar, on a Pi, NAS or VPS):
- **Your own node:** a trusted device of yours, listed in `devices.json`. It keeps your feed available around the clock.
- **Semi-trusted node:** stores encrypted feeds only (§7.4).

### 7.7 Comments and reactions

B writes a signed `comment` record, addressed to A's post, into **B's chat outbox to A**. A's daemon verifies it and **copies it into A's own feed** (`feeds/main/comments/…`), keeping B's signature. It also copies B's device list into `authors/`, so A's friends who don't know B can still verify the signature. Everyone who can see A's post then sees the comment, with proof that B wrote it. A moderates their own posts. Reactions work the same way.

### 7.8 "Post appears only when complete" and sync progress

- A file is written into the folder only **after its blob (or all its parts) has been downloaded and verified**.
- A **post shows up once its `.md` file has arrived and its signature checks out**, which is nearly instant.
- **Attachments show a thumbnail, then a progress placeholder** until the full file is verified.
- **Progress** comes from iroh-blobs events (`TryProvider`, `ProviderFailed`, `Progress`, `PartComplete`) and reaches the GUI as:
  - overall sync status
  - "last synced" per friend
  - per-post media progress, with the source ("from B, C")
  - connection type (direct or relayed)

### 7.9 Retention, storage and media policy

- **Retention (6 months by default, configurable):** friends' files older than the limit are deleted from *your* disk, dropped from the blob store, and removed from the index. The rule lives in `bitbook.toml`, so expired content is never re-fetched.
- **Author-side retention:** your posts older than your setting drop out of your next snapshot.
- **Author-side deletion:** a `delete` op plus a `deletes/` record. Well-behaved clients remove their copy. A modified client can ignore deletes, which is unavoidable.
- **Media policy:**
  - text and thumbnails are always fetched
  - full media is auto-downloaded below a configurable size (for example 50 MB, with a separate limit for close friends)
  - anything larger is downloaded on tap
- **Disk cap:** when it's reached, the oldest and largest media is evicted first.
- **Attachment limit and downscaling:** the author sets a maximum attachment size (2 GB by default, configurable). Videos can optionally be downscaled to 1080p before posting, which often turns 4 GB into 400–800 MB. The original stays in your own `media/`.
- **Storage efficiency:** where iroh-blobs can reference files in place, media isn't duplicated between the folder and the blob store (verified in Stage 0). Otherwise the blob store keeps only what's inside the **seeding window** (§7.12).

### 7.10 Portability and multiple devices

**One identity can be used on any number of devices at the same time** (desktops, laptops, headless nodes and, later, a phone). Each device has **its own device keys**, listed in the identity-signed `devices.json`, and writes its own batch chain (§6.3). Posting, chatting and commenting from two devices at once never conflicts.

| Situation | What to do | What happens |
|---|---|---|
| **Moving** to a new computer | Copy the folder, run `bitbook unlock` | Same device keys, so friends reconnect automatically, and `.local/` is rebuilt. The old copy must not run again. |
| **Adding** a second computer (both in use) | **Pair it** (don't copy the folder): the new device shows a QR code, an existing device scans it, and both show a 6-digit code to confirm | New device keys are signed into `devices.json`, and friends accept the new device automatically. The identity key is only handed over if you explicitly choose that. |
| **All devices lost** | `bitbook init --restore` with the 24-word recovery phrase | From a folder backup, it continues as before. Without one, you re-meet one friend, and friends approve the new device once. History comes back from friends' copies of your feed. |

**Private state syncs between your own devices** through the **self feed** (SPEC §7.5): friends, pending requests, blocks, audiences, read markers and shared settings. It's an event log, so changes made on two devices at once never overwrite each other. It's served only to your own devices, never to friends. Running an **own always-on node** also makes full recovery possible without a folder backup.

**Copying by mistake is caught.** If the folder is copied to another machine, BitBook notices the changed machine at startup and asks "moved or copied?". A copy gets new device keys. If two machines still end up with the same device keys, a random per-start `instance` value in presence documents reveals it, and BitBook stops publishing and offers to re-key the device (SPEC §3.7).

### 7.11 The local index (SQLite)

The folder is the source of truth, and `.local/index.db` is a **fast, disposable cache** built from it. With 150 friends posting twice a day, six months is about **54,000 posts**, plus comments and reactions. Scanning the Markdown files for every screen would be far too slow.

| GUI need | With SQLite |
|---|---|
| Timeline across all friends | One sorted query |
| Search | Full-text search (FTS5) |
| Comment and reaction counts, threads | Indexed lookups |
| Unread counts, "last synced" per friend | Small tables |
| Media download state | One column |

**How changes, including deletions, reach the index:** the **daemon is the only writer of both the folder and the index**, so every change updates both through one code path.

| Case | What the daemon does |
|---|---|
| **Retention purge** | Query expired posts. Delete the files and blobs, then delete the rows (post, comments, reactions, search entries) in one transaction. Notify the GUI. |
| **The author deletes a post** | Verify the signed `remove` op, delete the files and rows, notify the GUI |
| **You edit or delete a file by hand** | The file watcher notices. In your own feed, publish the matching edit or delete batch. In a friend's feed, treat it as a local purge. |
| **Crash, or `index.db` lost** | At startup, reconcile the index with the folder (file list, sizes, hashes), or rebuild it completely |

The only things lost in a rebuild are small conveniences, such as read/unread status.

### 7.12 Large files and parallel downloads

*Behaviour checked in iroh-blobs v0.103.0 source (`src/api/downloader.rs`).*

**What iroh-blobs does:**

| Case | Behaviour | Evidence |
|---|---|---|
| **One file (a raw blob)** | One friend at a time. If that friend fails, it moves to the next and **asks only for the missing part**. | `execute_get`: *"if the first provider had the first 10% of the data, it will only ask the next provider for the remaining 90%. This is fully sequential"* |
| **A collection of parts** (a *hash sequence*) | **Up to 32 parts in parallel**, each from any friend who has it, each resumable and verified | `SplitStrategy::Split` → `split_request` (*"can be run in parallel"*) → `buffered_unordered(32)`. Upstream tests fetch parts from different nodes. |
| **Load spreading** | `Shuffled` randomizes the order of friends for every download | `Shuffled::find_providers` |

`SplitStrategy::Split` works only on hash sequences, not on a single plain file. So BitBook decides how a file is stored when it's posted:

| File size | Stored as | Download behaviour |
|---|---|---|
| **≤ 256 MB** (photos, most videos) | One blob | One friend at a time, with fallback, in the daemon's order: the author's devices first, then mutual friends. (Corrected 2026-11-03, TODO 3.8: not `Shuffled`. Only the author's devices are sure to hold a new file, and a mutual friend tried first may not have it yet.) |
| **> 256 MB** | **Hash sequence of 32 MB parts** (a 4 GB file is 128 parts) | **In parallel from several friends** (`Split` plus `Shuffled`), then reassembled into one file in the folder once every part is verified |

- **Speed:** if B, C and D each upload at 20 Mbit/s, E gets about 60 Mbit/s. A 4 GB file then takes about **9 minutes instead of 27**, if E's download speed allows.
- **Resume:** a laptop sleeping, a disconnect or a restart resumes where it stopped, from any friend who has the file. (Verified 2026-11-03 at the daemon level, docs/validation/stage-3-soak.md: after a stop and a start, a raw download continues from where it stopped. After a **hard kill** (SIGKILL) the store keeps what it wrote and the download completes byte for byte, but a partial blob may start again from 0, so a crash can cost a re-download; V5c only proved the recovery.)
- **Seeding window:** parts stay in the blob store for **14 days by default** (configurable) so the file can be served to other friends, then they're dropped and only the reassembled file remains. This limits double storage to recently posted large files.
- **The practical limit is home upload speed.** One 4 GB copy at 20 Mbit/s takes about 27 minutes, and 150 friends pulling from the author alone would take about 2.8 days. Download-on-tap for large files, the mesh, and parallel parts keep this manageable.
- **Post-1.0 idea:** each piece can be checked on its own, so video playback could start before the download finishes.

---

## 8. v1.0 scope

**In v1.0:**

| Area | Features |
|---|---|
| Identity | Key generation, recovery phrase, passphrase-encrypted keys, device keys, key rotation |
| Multi-device | Any number of devices at once, QR pairing with a confirmation code, the self feed (friends, audiences, read markers, settings), recovery, move-vs-copy and duplicate-device detection |
| Friends | QR invite, request and approve, reject, unfriend, block, audience lists |
| Content | Posts with Markdown and media, edits, deletes, comments, reactions, profile, chats |
| Sync | Manifest batches, snapshots, gossip, head queries, mutual-friend mesh, per-device chains |
| Media | Thumbnails, media policy, attachment limits, optional downscaling, chunked parallel large files, seeding window |
| Networking | Iroh 1.7.0 with no n0 services, DHT and mDNS lookup, presence, friend relays |
| Privacy | Friends-only access at three levels, per-feed access lists, signatures, per-audience encryption for semi-trusted nodes |
| Storage | Retention, disk cap, SQLite index with reconciliation and rebuild |
| Apps | Avalonia GUI (full feature set), CLI (full feature set), headless node mode |
| Plugins | Out-of-process C# plugins: events, actions, commands, importers and exporters, declarative UI contributions, a permission model with a consent UI, the SDK, and sample plugins (§9.1) |
| Operations | Relay recipe (Docker, Pi), always-on node recipe, installers for Windows, macOS and Linux |
| Platforms | Windows x64, macOS x64 and arm64, Linux x64 and arm64. Headless node on Linux x64 and arm64 (Raspberry Pi). |

**Out of scope for v1.0** (possible later):
- mobile apps (iOS forbids long-running background sync, and Android needs a different model)
- video playback before download completes
- "reshare with the author's permission"
- Tor-style metadata protection
- public or one-way "follow" profiles

### 8.1 Future: an Android app

The protocol already supports it. **A phone is simply another device** with its own keys in `devices.json`, so a user can be signed in on desktop and phone **at the same time**, with posts, chats and comments flowing between them like between two computers. What would differ is the app's construction, not the protocol:

| Topic | Desktop (v1.0) | Android (future) |
|---|---|---|
| Networking | Rust sidecar as a separate process | Iroh's Rust core supports Android. It would be **linked in-process** as a native library, because Android discourages extra processes. The `INetworkTransport` boundary already allows an in-process implementation. |
| App and daemon | Avalonia GUI plus a .NET daemon | .NET and Avalonia both run on Android, so `BitBook.Core`, `.Sync` and `.Index` **and the shared UI (`BitBook.App`)** can be reused, with an Android head (`BitBook.Android`) supplying platform services (§10.1) |
| Background sync | Always running | Android restricts background work: a foreground service while syncing, or periodic sync. The phone is often offline, which the mesh and always-on nodes are designed to cover. |
| Media policy | Desktop defaults | Stricter defaults (Wi-Fi only, smaller auto-download limits) |
| The folder | A user-chosen folder | App storage, with export |
| Distribution | Installers | F-Droid and Google Play are compatible with GPL-3.0. **iOS isn't planned**, because of App Store terms that conflict with GPL-3.0 and iOS background limits. |

Keeping the core logic in plain .NET libraries, with Iroh behind `INetworkTransport`, keeps this path open.

---

## 9. Architecture

```
 ┌─────────────────────┐      ┌─────────────────────┐
 │  Avalonia GUI (C#)  │      │  bitbook CLI (C#)   │
 └─────────┬───────────┘      └──────────┬──────────┘
           │   gRPC over Unix domain socket / named pipe
           │   (commands + server-streamed events)
           └───────────────┬──────────────┘
                           ▼
 ┌──────────────────────────────────────────────────────────┐
 │  bitbookd  (.NET 10 Worker Service)                      │
 │                                                          │
 │  Identity, signing, encryption (NSec)                    │
 │  Friend manager · audiences · access lists               │
 │  Feed sync engine: batches, heads, snapshots, fetcher    │
 │  Media policy · chunking · seeding window · retention    │
 │  File watcher · signature verifier · SQLite index        │
 │                                                          │
 │  INetworkTransport ──► SidecarTransport (gRPC client)    │
 └───────────────────────────┬──────────────────────────────┘
                             │ launches & supervises; gRPC over local socket
                             ▼
 ┌──────────────────────────────────────────────────────────┐
 │  bitbook-net  (Rust sidecar, iroh 1.7.0)                 │
 │  endpoint · iroh-blobs · iroh-gossip                     │
 │  DHT + mDNS lookup · allowlist · per-feed ACLs           │
 │  presets::Minimal: no n0 DNS · RelayMode::Custom         │
 └───────────────────────────┬──────────────────────────────┘
                             │ QUIC + TLS 1.3 (direct / hole-punched / friend relay)
                             ▼
             friends' devices · friend relays · always-on nodes

     The daemon reads and writes ~/BitBook/ (the folder).
```

**Why the daemon is the core:**
- Sync must keep running with no UI open.
- Only one process may write the folder.
- The GUI needs streamed events.

**`INetworkTransport`** is the boundary between BitBook and Iroh. The folder format and the sync protocol don't depend on Iroh.

**Repository layout:**

```
AGENTS.md                  # working rules (DOX root). CLAUDE.md imports it.
SPEC.md                    # normative formats and protocol
TODO.md                    # execution plan and progress
feasability_analysis.md    # this document
src/
  BitBook.Core/            # identity, signing, encryption, file formats, folder layout, manifests
  BitBook.Sync/            # feed sync engine: batches, heads, snapshots, fetch scheduler, retention
  BitBook.Net/             # INetworkTransport + SidecarTransport (gRPC client, process supervisor)
  BitBook.Index/           # SQLite timeline/search index
  BitBook.Daemon/          # Worker Service host + gRPC server for GUI/CLI
  BitBook.Contracts/       # .proto files: daemon API + sidecar API
  BitBook.Cli/             # System.CommandLine client
  BitBook.App/             # shared Avalonia UI: views, view models, platform-service interfaces (no platform code)
  BitBook.Desktop/         # desktop head: Windows/macOS/Linux entry point + desktop platform services
  (BitBook.Android/)       # future Android head, not in v1.0 (§8.1)
  BitBook.Plugins.Abstractions/  # plugin API contracts: manifest, permissions, plugin.proto (§9.1)
  BitBook.Plugins.Sdk/     # NuGet SDK that plugin authors reference
  BitBook.Plugins.Host/    # plugin host inside the daemon: install, launch, supervise, enforce permissions
native/
  bitbook-net/             # Rust sidecar (Cargo workspace)
plugins/
  samples/                 # sample plugins (e.g. an importer, a reminder bot)
deploy/
  relay/                   # iroh-relay Docker + Pi recipe
  node/                    # headless always-on node recipe
docs/
  adr/                     # architecture decision records
  research/                # notes on p2panda, Bailiwick, SSB
  validation/              # Stage 0 experiment reports
  test-vectors/            # golden files for every signed format
tests/
  BitBook.Core.Tests/
  BitBook.Sync.Tests/          # sync engine against an in-memory fake transport
  BitBook.Integration.Tests/   # multiple real daemons + sidecars on localhost
  soak/                        # large-file, churn and scale tests
```

### 9.1 Plugins (out of process, in v1.0)

BitBook can be extended with **plugins written in C#**. Each plugin runs **in its own process** and talks to the daemon only through a **versioned, permissioned plugin API**. It's never loaded into the daemon or GUI.

**Why out of process:** .NET has no in-process sandbox. A plugin loaded into the daemon could read the device keys in memory, the passphrase and every private post, and could bypass every rule in SPEC.md. Out of process, a plugin can see only what the API hands it, and only after the user granted the matching permission.

```
 bitbookd ── Plugin host ──gRPC (plugin.proto, local socket, per-plugin token)──► plugin process (C#, BitBook.Plugins.Sdk)
            • installs, launches, supervises and stops plugins
            • checks every call against the permissions the user granted
            • never exposes keys; all writes go through the normal publish pipeline
```

**What plugins can do (v1.0 extension points):**

| Extension point | Example |
|---|---|
| **Events** (subscribe) | new post, new chat message, friend accepted, sync finished |
| **Actions** (call the daemon) | create a post or chat message (signed by the user's device like any other content), read the timeline, read chats, fetch media |
| **Commands** | `bitbook plugin run <plugin> <command>` on the CLI (corrected 2026-11-20: commands run through one `plugin run` verb, so a plugin can never shadow a built-in verb), and command-palette entries in the GUI |
| **Importers and exporters** | import a Facebook or other platform data export as posts, or export to a static site |
| **UI contributions (declarative)** | panels, settings pages and context actions on a post, described as data (text, Markdown, lists, forms, buttons) and **rendered by `BitBook.App`**. Plugins ship no UI code. That keeps the UI safe and working unchanged on a future Android app. |

**Verified 2026-11-20 (TODO 4.19):** a framework-dependent .NET 10 plugin runs under bubblewrap (`--unshare-all`, read-only `/usr`, its code at `/plugin`, its data at `/data`, its socket bound in) with the system's .NET, and can't read the user's files, write its own code or connect even to loopback; it reaches only its own socket (`SupervisionTests`, the misbehaving test plugin).

**Permissions** are requested in the plugin manifest (`plugin.toml`), shown at install, and granted or revoked by the user at any time. The scopes are:
- `timeline.read`
- `posts.read:<audience>`
- `posts.write:<audience>`
- `chats.read`
- `chats.write`
- `media.read`
- `friends.read`
- `notifications`
- `ui.contribute`
- `commands`

There's **no permission that exposes keys, raw folder access or network identity.**

**What plugins can't do:** hold keys, write the folder directly, bypass access control or audiences, change the wire format (they can only create the record kinds in SPEC §6), or run while the user has disabled them.

**Honest limit:** a plugin is still a normal OS process running as the user. BitBook's API can't stop a **malicious** plugin from reading plaintext files in the BitBook folder or opening its own network connections. Protecting against that needs **OS-level sandboxing**:
- Linux: bubblewrap / Flatpak
- Windows: AppContainer
- macOS: App Sandbox

Stage 0 researches it (TODO V12). Until then, plugins are installed only on explicit user action, with the requested permissions shown, the author named and the package hash displayed.

**Distribution:** there's no central plugin store, because there's no central server. Plugins are installed from a file or URL. They can be **signed by the author's BitBook identity key** and shared between friends later.

**Licensing, decided 2026-09-24: plugins must be GPL.** `BitBook.Plugins.Sdk`, `BitBook.Plugins.Abstractions` and `plugin.proto` are licensed **GPL-3.0-or-later**, like the rest of BitBook, so any plugin that uses them must be released under GPL-3.0-or-later (or a later GPL version).
- The plugin docs and templates state this, and the plugin manifest has a required `license` field. The host warns about plugins that don't declare a GPL license.
- **An honest caveat:** a plugin that avoids the SDK and speaks the gRPC protocol from its own independent code may, legally, be a separate work. The GPL's reach over pure-IPC programs isn't settled. The requirement is clear and enforceable for everything built on BitBook's SDK and contracts.

**Effort:** the plugin API, host, permission UI, SDK and samples add roughly **1–2 months**.

**Detailed contract:** [docs/design/plugin-api.md](docs/design/plugin-api.md) (TODO D3, ADR-0010). It covers package and signature, manifest, permission scopes and rate limits, gRPC services, declarative UI schema, lifecycle and per-OS confinement.

---

## 10. Technology stack

| Need | Choice | Notes |
|---|---|---|
| Runtime | .NET 10 (LTS) | Windows, Linux, macOS |
| GUI | **Avalonia** | MVVM (CommunityToolkit.Mvvm). Markdown rendering through community controls. One shared UI project with platform heads (§10.1). |
| Design system | **Material 3** via **BitBook's own theme** from design tokens (ADR-0013), with **Material.Icons.Avalonia** (MIT) for icons. Palettes are generated at design time by **MaterialColorUtilities** (Apache-2.0) from seed `#00696B`. | DESIGN.md §2–§4, docs/design/color-tokens.md. V14: Material.Avalonia is Material 2, so a custom theme. Colours pass AA/AAA. |
| Media playback | **libmpv** (GPL-2.0-or-later) or **LibVLC** (LGPL-2.1+) behind `IMediaEngine` | DESIGN.md §7.5, ADR-0012. Decided by V13. |
| CLI | **System.CommandLine** | |
| Daemon | **Worker Service** (`Microsoft.Extensions.Hosting`) | Runs as a systemd service, a Windows Service, or a login item |
| Local IPC | **gRPC** (Grpc.AspNetCore / Grpc.Net.Client) over Unix domain sockets or named pipes | Used for GUI/CLI ↔ daemon and daemon ↔ sidecar |
| Crypto | **NSec** (libsodium), plus a **BLAKE3** package | Ed25519, X25519, Argon2id and XChaCha20-Poly1305 via NSec. NSec has no BLAKE3 and no `crypto_box_seal`, so the BLAKE3 package and the sealed-box binding are confirmed in Stage 0 (TODO V10). |
| Recovery phrase | BIP39 word list | |
| Markdown | **Markdig** + **YamlDotNet** | |
| Media | **ImageSharp** or **SkiaSharp**, FFmpeg | Thumbnails, downscaling, video thumbnails |
| Local index | **SQLite** (`Microsoft.Data.Sqlite`) + FTS5 | Rebuildable cache |
| IDs | ULID | Time-sortable, unique file names |
| **Sidecar** | Rust: **iroh =1.7.0**, **iroh-blobs =0.105.0**, **iroh-gossip =0.103.0**, **iroh-mainline-address-lookup =0.6.1**, `iroh-mdns-address-lookup`, **tonic**, **tokio** | Exact version pins. Upgrades are deliberate and tested. |
| Sidecar builds | `cross` / `cargo-zigbuild` in CI | Linux x86_64 and aarch64, macOS x86_64 and arm64, Windows x86_64 |
| Relay | **iroh-relay** 1.7.0 (official binaries or Docker) | Domain, TLS, ports 80/443 |

### 10.1 UI framework: Avalonia, not MAUI (checked 2026-09-24)

.NET MAUI was considered, to make future Android phone and tablet support easier. **Avalonia was kept**, because it covers Android too, and MAUI can't run on Linux.

| Platform | **Avalonia** | **.NET MAUI** (.NET 10) |
|---|---|---|
| Windows | ✅ (Windows 10 19045+, Tier 1 on Windows 11) | ✅ WinUI 3 |
| macOS | ✅ native (macOS 14+) | ✅ via Mac Catalyst (iPad-style apps ported to the Mac) |
| **Linux desktop** | ✅ **Tier 1** (Ubuntu 25.x, Fedora 43, Debian 13) | ❌ **not supported** (Android, iOS, Mac Catalyst and Windows only) |
| **Raspberry Pi** | ✅ Tier 1 (ARM64, ARM32) | ❌ |
| Android phones and tablets | ✅ Android 12–16 (API 31–36) | ✅ Android 5.0+ (API 21) |
| iOS / iPadOS | ✅ | ✅ |

- **Linux is essential**, because the v1.0 scope includes Linux x64 and arm64 and Pi nodes. With MAUI, Linux would need a second GUI.
- **Avalonia already reaches Android**, using the same views and view models, and both frameworks run on the same .NET for Android underneath. Avalonia follows Microsoft's mobile support lifecycle: *"When Microsoft drops support for a mobile OS version under the MAUI support policy, our support for that version ends too."*
- **The trade-off:** Avalonia's minimum Android version is 12 (API 31), where MAUI supports older phones. That's acceptable, since Android 12 dates from 2021.
- **The UI framework isn't the hard part of Android.** Linking Iroh into the app, background-sync limits and storage are (§8.1).

**How the UI is structured, so Android can be added later without rewrites:**
1. **`BitBook.App`** holds all views, view models, navigation and styles, and **contains no platform-specific code**.
2. **Platform heads** are thin projects that host the app and provide platform services: `BitBook.Desktop` now, `BitBook.Android` later.
3. **Platform services sit behind interfaces** in `BitBook.App`, for example `IQrScanner` (camera), `IFilePicker`, `INotifications`, `IBackgroundSync`, `IFolderLocation`, `ILauncher` (open file or URL), `IClipboard` and `IDaemonConnection`. On desktop, the daemon is a separate process reached over gRPC. On Android it may run in-process, and the same interface hides that difference.
4. **Layouts adapt to window width:** phone-width (single column), tablet (two panes) and desktop (multi-pane). They're tested at all three widths from the start, even though v1.0 ships desktop only.
5. **Touch-friendly controls:** hit targets, no hover-only actions, and no right-click-only features without an alternative.

---

## 11. Alternatives considered

| Option | Why it wasn't chosen |
|---|---|
| **BitTorrent** (MonoTorrent) | Can't sync changing folders, and its public discovery leaks metadata (§3) |
| **Syncthing** (bundled) | It would have given folder sync out of the box. But it needs about 2 folders per friend (heavy at hundreds of friends), has weaker NAT traversal, relies on central services that would all have to be turned off, and would still need a serverless peer lookup built by us. **Iroh fits the design better, and BitBook doesn't depend on Syncthing.** |
| **Iroh via C bindings** (`iroh-c-ffi`) | Connections and streams only, so blobs and gossip would have to be rewritten in C#. It's also build-from-source with limited platforms. |
| **Hypercore / Holepunch** | A great conceptual match, but JavaScript runtime only |
| **.NET MAUI** (instead of Avalonia) | No Linux desktop and no Raspberry Pi support, and macOS only via Mac Catalyst. Avalonia supports Android phones and tablets too (§10.1). |
| **p2panda** (Rust toolkit on iroh 1.x) | The most relevant toolkit found: signed append-only logs, log sync, networking and gossip on iroh, group encryption with post-compromise security, and group permissions. **Not adopted as a dependency** (§12.1): it's pre-1.0 with an explicit "not yet considered stable for production" warning, its blob crate is currently being rewritten, and adopting it would move BitBook's core logic from C# into Rust. **Kept as the main design reference.** |
| **libp2p** (.NET port) | The right concepts, but the .NET implementation is young |
| **IPFS** (Kubo) | Reviewed 2026-10-07. Public by design: it announces who holds which content to a global DHT, and its private-network mode is one shared key, which can't express per-audience access. Its useful idea, content addressing, is already in iroh-blobs (BLAKE3, verified streaming); iroh itself began as an IPFS implementation. It would add a third runtime (Go), slow lookups and constant public-network load. **Possible later as an opt-in plugin** to publish chosen public posts or archives, never for private content. |
| **Scuttlebutt** | A valuable design reference. The ecosystem is largely dormant. |
| **Fully custom networking in .NET** | Reliable NAT traversal is years of work that Iroh already did |

**Long-term safety:** BitBook's folder format, file formats and signatures don't depend on Iroh, and the network layer sits behind `INetworkTransport`. Iroh is MIT/Apache-2.0, so it can be forked if ever needed.

---

## 12. Comparison with Scuttlebutt and RetroShare

| | **BitBook** | **Scuttlebutt** | **RetroShare** |
|---|---|---|---|
| Private by default | ✅ friends-only connections | ⚠️ public-first | ✅ friend-to-friend |
| No central server | ✅ DHT, mDNS, friend relays | ✅ pubs/rooms | ✅ |
| Delete / retention | ✅ snapshots + per-user retention | ❌ append-only forever | ⚠️ |
| Large media | ✅ verified, resumable, parallel parts | ⚠️ awkward blob system | ✅ file sharing |
| Multi-device | ✅ per-device chains | ❌ causes forks | ⚠️ |
| Readable data folder | ✅ Markdown | ❌ database log | ❌ |
| Native desktop app | ✅ Avalonia | ⚠️ Electron / mobile | ✅ Qt |
| Protocol maturity | ⚠️ new (on Iroh 1.x) | ✅ years in production | ✅ years in production |

**Is BitBook better than Scuttlebutt?** In specific ways, yes. SSB's logs can never be pruned, multi-device causes forks, media is awkward, and it's public by default. SSB is ahead on years of real-world lessons (spam, moderation, forks), so borrow from its design.

**Also study:**
- **RetroShare:** the closest existing concept. Learn why its UX never reached ordinary users. Reviewed 2026-09-26: key swapping by copy and paste, no delivery while friends are offline, connections failing behind home routers, a crowded all-in-one interface with three kinds of identity, a file-sharing reputation, and no phone app. BitBook answers with face-to-face QR invites, own nodes and mesh delivery, Iroh's NAT traversal, a focused core with plugins, and one identity. The one-click friend-group node (TODO 5.10) targets offline delivery and setup. Still open: getting a friend group to join at all, and no phone app in v1.0 (desktop first, owner decision).
- **p2panda:** log, sync and group-encryption design on iroh (§12.1).
- **Bailiwick:** a social network on iroh (§12.1).
- **Hypercore/Holepunch:** single-writer logs.
- **Briar:** offline sync and metadata protection.
- **Peergos:** encrypted sharing.

### 12.1 Related projects on iroh (checked 2026-09-24)

| Project | What it is | Status | Use to BitBook |
|---|---|---|---|
| **[p2panda](https://github.com/p2panda/p2panda)** | A Rust toolkit (MIT/Apache-2.0) with crates for signed append-only logs (`p2panda-core`), log sync (`-sync`), networking, discovery and gossip on **iroh ^1.0.3 and iroh-gossip 0.101** (`-net`), group encryption "with post-compromise security and optional forward secrecy" (`-encryption`), multi-device group encryption (`-spaces`), group permissions (`-auth`), and blobs (`-blobs`) | Active (v0.7.1, 21 August 2026; commits on 24 September). **Pre-1.0**: "APIs are not yet considered stable for production use". `p2panda-blobs` is currently disabled pending a refactor (*"TODO: Needs refactoring since p2panda-net refactor"*). | **High, as a reference.** Read its log format, sync protocol and especially **`p2panda-encryption`** before writing BitBook's per-audience encryption. If BitBook later wants stronger group encryption than the epoch/sealed-box scheme (§7.4), `p2panda-encryption` is the candidate to embed in the sidecar, once it reaches 1.0. It's compatible with our iroh 1.2.0 pin. |
| **[Meli](https://github.com/p2panda/meli)** | An Android app (Flutter/Dart + Rust) for documenting stingless bee species in the Brazilian Amazon, built by p2panda. Offline-first, with mDNS discovery and optional relay. AGPL-3.0. | Uses p2panda's **older stack** (p2panda-rs, aquadoggo), **not iroh**. Last push December 2024. | **Low.** It's a real-world example of offline-first collaboration UX, but a different domain, platform and stack. No code to reuse. |
| **[Bailiwick](https://github.com/swordsmanluke/bailiwick)** | An Android app (Kotlin) for a decentralized, privacy-focused social network on **iroh**: pull-based subscriptions, posts encrypted on-device with access keys, "your device is both a client and server". GPL-3.0. | Early-stage. The README says *"You can't [use it]. It's not done yet."* One star, last commit January 2026. | **Medium, as a reference.** It's the closest in *concept* (a social network on iroh with encrypted posts). Its `docs/`, `designs/` and `diagrams/` are worth reading for key and post-encryption ideas. Not reusable as code: it's Kotlin/Android, and GPL-3.0 code can't be copied into BitBook unless BitBook's license is GPL-compatible. |

---

## 13. Risks

| Risk | Severity | Mitigation |
|---|---|---|
| Friends can't reach each other (NAT, offline) | **High** | Relay per circle (required at onboarding), hole punching, DHT, presence, mesh, always-on nodes, clear "last synced" UI |
| Network effect: useless without friends on it | **High** | Target families and small groups. Make face-to-face QR onboarding delightful. |
| Sync bugs lose or duplicate data | **High** | Single-writer design, written spec, fake-transport tests, property tests on batch chains, soak tests |
| Format mistakes are hard to fix after release | **High** | `format:` version in every file and batch. Spec reviewed before implementation. |
| iroh-blobs 0.103 isn't marked production quality, and there's no stability timeline (no commits on `main` since 15 June 2026) | Medium–High | Blobs API abstraction, exact pins, Stage 0 soak tests, a release gate, tracking the upstream durability PR. Fallback: BitBook's own transfer behind the same API (§5.4). |
| Iroh breaking changes | Medium | Exact version pins, integration tests, deliberate upgrades |
| Two languages (C# + Rust) | Medium | Thin sidecar, narrow API, all logic in C# |
| Relays need a domain and TLS | Medium | One-command recipe, dynamic-DNS guidance. Only one person per circle does it. |
| Malicious friend injecting content | Medium | Verify every signature and hash, quarantine anything invalid |
| Key loss | Medium | Recovery phrase, passphrase-encrypted keys, multi-device |
| Storage and upload bandwidth from media | Medium | Media policy, attachment limit, downscaling, disk cap, seeding window, parallel parts |
| DHT reveals relay URL and online status | Low–Medium | Relay-only records, rotatable device keys, `no_publish` or DHT off |
| A malicious plugin reads plaintext files or leaks data (OS processes can't be fully contained by the API) | Medium–High | Out-of-process design with no keys exposed, explicit install and permission consent, author and hash shown, OS-level sandboxing researched in Stage 0 (V12). The plugin API is in the security review's scope. |

---

## 14. Build plan to v1.0

BitBook is released **once, as a complete v1.0**. Development is staged so the riskiest assumptions are proven first, but no stage ships to the public on its own.

**Stage 0: Foundation and validation**
- Complete **[SPEC.md](SPEC.md)**: resolve its open items (SPEC §17.2), produce test vectors, and freeze it at `format: 1`. Draft `THREAT_MODEL.md`. **Done 2026-09-25:** 1.0-rc1 after five review rounds, and the final 1.0 comes after the Stage 2 integration tests (SPEC §17.4).
- Prototype `bitbook-net` on iroh 1.2.0 from `presets::Minimal` (V1: `Builder::empty()` alone can't bind), with `RelayMode::Custom` pointing at one self-hosted `iroh-relay`, plus DHT (relay-only) and mDNS.
- **Confirm in running code:**
  1. non-friends and `endpoint_id = None` are rejected at all three levels, and per-feed access lists work through the `connection_id` map
  2. a network capture shows **no traffic to n0 hosts**
  3. the sidecar builds for every target in CI and runs on a real Raspberry Pi
  4. a published DHT record contains only the relay URL, and lookup time is measured
  5. **iroh-blobs soak test:**
     - a 4 GB file interrupted and resumed several times, with fallback between friends
     - the chunked 32 MB-part version fetched from 3 friends in parallel
     - progress events checked
     - **Decision: iroh-blobs 0.103 or BitBook's own transfer**
  6. hole-punching success through a friend relay on typical home and mobile networks
  7. whether iroh-blobs can reference files in place (storage efficiency)
  8. gossip behaviour with about 150 peers
  9. the remaining checks in TODO.md (V9 separate keys, V10 C# crypto libraries, V11 machine binding, V12 plugin sandboxing). **TODO.md is the authoritative list.**
- **Exit criterion:** every item confirmed or resolved, and the spec frozen at `format: 1`.

**Stage 1: Core**
- Identity, recovery phrase, device keys, signing and encryption, folder layout, file formats, manifests, snapshots, SQLite index with reconciliation.

**Stage 2: Networking and sync**
- The full sidecar API, the daemon's sync engine, friend requests, access lists, gossip and head queries, presence, the mutual-friend mesh, multi-device chains, chats, comments and reactions.

**Stage 3: Media**
- Thumbnails, media policy, attachment limits, downscaling, chunked parallel large files, seeding window, retention, disk cap, progress events.

**Stage 4: Applications**
- The complete Avalonia GUI and the complete CLI over the daemon API, and headless node mode.
- The plugin API, host, permissions and consent UI, SDK, and sample plugins (§9.1).

**Stage 5: Hardening and release preparation**
- Per-audience encryption and key rotation on unfriend, a full end-to-end test matrix across OSes, soak and scale tests (150 friends, 6 months of data), an external security review, installers (MSI, DMG, Flatpak/AppImage), relay and node recipes, user docs, and the threat model.

**Stage 6: Pre-release testing**
- Several real friend circles use release candidates on their own machines and networks. This is quality assurance, not a public MVP. Fix what they find.

**v1.0 release criteria:**
- every feature in §8 works on every listed platform
- no known data-loss bugs
- the security review's findings are fixed
- the relay and node recipes have been tested by non-developers
- friend circles in pre-release testing sync reliably over the internet

**Effort (re-estimated after Stage 0, TODO S0.11):** roughly **14–22 months for one experienced .NET developer** comfortable with some Rust, or roughly **8–11 months for a team of 2–3**.

| Change | Effect |
|---|---|
| iroh-blobs validated at 4 GB, including crash recovery (V5, ADR-0009): no in-house transfer layer | about −1 month of contingency removed |
| Sidecar endpoint and friends-only access control already prototyped and tested (S0.6, V1) | small head start on Stage 2 |
| Custom Material 3 theme instead of Material.Avalonia (V14, ADR-0013) | about +3–4 weeks |
| Plugin OS sandboxing on Linux and Windows (V12) | about +3–5 weeks |
| Device KEM keys and HPKE storage-node encryption (SPEC §12) | contained in Stage 5 (no change) |
| Mandatory anti-entropy (V8) | small, inside Stage 2 |
| Own libmpv builds for Windows and macOS, with EGL or ANGLE, if libmpv is confirmed (V13, 2026-09-25) | about +2–4 weeks, plus upkeep per release; pushes Stage 4 toward the upper end of its range |

**Net:** about +1–2 months over the earlier 13–20 months. Remaining uncertainty is mostly in V6 (real-network hole punching), which needs the owner's infrastructure, and in the media engine's Windows and macOS paths (V13 measured Linux only, 2026-09-25).

---

## 15. Answers to your questions

**"Is my idea making sense?"**
Yes. The goal is sound and achievable, with the final design above: Iroh for key-based, serverless, encrypted connections, BitBook's own single-writer sync protocol, friends-only access, the mutual-friend mesh, and the daemon at the core.

**"Is it better than Scuttlebutt?"**
Better in specific ways: retention and deletion, media, a readable folder, multi-device, private by default, and a native desktop app. SSB is more mature as a protocol, so learn from it and from RetroShare.

**"Will BitTorrent be able to do this? Do we need it, or Syncthing?"**
No, and neither is needed. BitTorrent can't announce changes (§3), and everything it would have contributed is covered by Iroh plus BitBook's manifests. Syncthing was considered and not chosen (§11).

**"Existing technology or our own protocol?"**
Both. **Iroh 1.7.0** for networking, and **BitBook's own sync protocol** for the social data (§6).

**"Which components do we need?"**
GUI, CLI, local API contract, daemon (including the sync engine), core library, SQLite index, the Rust `bitbook-net` sidecar, a relay per friend circle, optional always-on nodes, the protocol spec, and packaging (§4).

**"Do we need SQLite? How is it updated when an old post is deleted?"**
It's a disposable, rebuildable cache that makes the timeline, search and counts fast. The daemon is the only writer of both the folder and the index, so every deletion updates both, and a startup check reconciles them (§7.11).

**"Is every user a node? Can data hop A → B → C?"**
Yes. Data hops, but only among the author's audience, who must also be friends with each other (§7.6).

**"Will a 4 GB file distribute properly, with resume and status?"**
Yes. It's split into 32 MB parts, downloaded in parallel from several friends, resumable, verified, and shown with progress (§7.12).

---

## 16. References

- Iroh repo: https://github.com/n0-computer/iroh (release v1.2.0)
- Iroh docs (index: https://docs.iroh.computer/llms.txt):
  - Address lookup: https://docs.iroh.computer/concepts/address-lookup.md
  - DHT lookup: https://docs.iroh.computer/connecting/dht-address-lookup.md
  - Local lookup (mDNS): https://docs.iroh.computer/connecting/local-address-lookup.md
  - Relays: https://docs.iroh.computer/concepts/relays.md
  - Self-hosted relays: https://docs.iroh.computer/iroh-services/relays/self-hosted.md
  - Blobs: https://docs.iroh.computer/protocols/blobs.md
  - Gossip: https://docs.iroh.computer/connecting/gossip.md
- Iroh API reference (docs.rs):
  - `RelayMode`: https://docs.rs/iroh/latest/iroh/endpoint/enum.RelayMode.html
  - Endpoint `Builder`: https://docs.rs/iroh/latest/iroh/endpoint/struct.Builder.html
  - `RouterBuilder::incoming_filter`: https://docs.rs/iroh/latest/iroh/protocol/struct.RouterBuilder.html
  - iroh-blobs provider events: https://docs.rs/iroh-blobs/latest/iroh_blobs/provider/events/index.html
  - iroh-blobs downloader: https://docs.rs/iroh-blobs/latest/iroh_blobs/api/downloader/index.html
  - iroh-blobs downloader source: https://github.com/n0-computer/iroh-blobs/blob/v0.103.0/src/api/downloader.rs
  - DHT lookup builder: https://docs.rs/iroh-mainline-address-lookup/latest/iroh_mainline_address_lookup/struct.Builder.html
- pkarr: https://github.com/pubky/pkarr
- p2panda: https://github.com/p2panda/p2panda (especially `p2panda-encryption`, `p2panda-core`, `p2panda-sync`)
- Bailiwick: https://github.com/swordsmanluke/bailiwick
- Meli: https://github.com/p2panda/meli
- iroh-blobs design notes (blob store trade-offs): https://github.com/n0-computer/iroh-blobs/blob/main/DESIGN.md
- Scuttlebutt Protocol Guide: https://ssbc.github.io/scuttlebutt-protocol-guide/
- RetroShare: https://retroshare.cc/
- Hypercore / Holepunch: https://docs.pears.com/
- NSec: https://nsec.rocks/
- ULID spec: https://github.com/ulid/spec

---

## 17. Revision history

| Revision | Change |
|---|---|
| 1 | First analysis: BitTorrent hybrid, envelope encryption |
| 2 | Syncthing as the sync engine, no central servers |
| 3 | Iroh in a Rust sidecar, BitBook's own sync protocol |
| 3.1 | Iroh access control, DHT privacy, arm64 and relay settings verified |
| 3.2 | SQLite, hops and large files explained; parallel download verified in source; iroh 1.2.0 pinned |
| **Final** | **No MVP: full v1.0 scope, staged build plan, all features decided. Syncthing dropped.** |
| Final, update 1 | Corrected iroh-blobs and iroh-gossip release dates (15 June 2026). Added iroh-blobs stability evidence and a release gate. Added p2panda, Meli and Bailiwick (§12.1). |
| Final, update 10 | SPEC **1.0-rc1** (2026-09-25): test vectors (S0.9), five pre-freeze reviews (S0.12), the **primary device** for shared state (S0.13, owner decision), device claims, chain-`origin` revocation, per-audience gossip topic keys, mDNS announcing only on trusted networks (D8), and libmpv (D4). |
| Final, update 9 | SPEC draft 0.4 (S0.7/S0.8): HPKE storage-node encryption with device KEM keys, friend confirmation code, mandatory anti-entropy, DHT bootstrap through friends, local API access control. `presets::Minimal` corrections. |
| Final, update 8 | Stage 0 results: V1, V4, V5, V7–V12 and V14 done (see docs/validation). D1: keep iroh-blobs (ADR-0009). V14: custom Material 3 theme (ADR-0013). |
| Final, update 7 | Added DESIGN.md (Material 3 GUI design), ADR-0011 and ADR-0012 (media engine pending V13), and the design-system and media rows in the technology stack. |
| Final, update 6 | Plugin license decided: GPL-3.0-or-later for the SDK and API, so plugins must be GPL (§9.1). |
| Final, update 5 | Out-of-process C# plugins in v1.0 (§9.1), with a scope row, a risk and a plugin-sandboxing check. Effort raised to 13–20 months (solo). `AGENTS.md` is the working-rules root (DOX). The Stage 0 list points to TODO.md. The spec is at draft 0.3. |
| Final, update 4 | UI framework: Avalonia kept over .NET MAUI (MAUI has no Linux), with a mobile-ready structure: a shared `BitBook.App`, platform heads, platform-service interfaces, and layouts that adapt to window width (§10.1). |
| Final, update 3 | Multi-device: the same identity on several devices at once, QR pairing, the self feed for private state, recovery, move-vs-copy and duplicate detection (§7.10, SPEC draft 0.2). A future Android app (§8.1). `friends.json` is now derived from the self feed. |
| Final, update 2 | Aligned with SPEC.md draft 0.1: device signing keys (the identity key signs only `devices.json`), a 24-word recovery phrase, `friends.json` moved out of `.local/`, folder names (`feeds/main`, `aud-*`, `peers/`), `authors/` for comment verification, and the crypto library caveat. Added the companion documents. |
