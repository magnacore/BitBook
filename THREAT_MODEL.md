# BitBook Threat Model

**Status:** draft 0.4 (2026-09-25; updated for SPEC 1.0 on 2026-10-31: errata E1–E18, and the access fixes of the 1.0 review in A7–A9). It's finalized in TODO 5.5, reviewed externally in 5.6, and updated whenever SPEC.md or the architecture changes.

**Companion documents:**
- [SPEC.md](SPEC.md): the protocol, and the authority on mechanisms
- [feasability_analysis.md](feasability_analysis.md) §7.4 and §9.1
- [AGENTS.md](AGENTS.md): the invariants

## 1. What BitBook promises

1. **Only people you approved can read your content.** That's friends in the chosen audience, and your own devices.
2. **Nobody can forge or alter content** in your name, or in any friend's name.
3. **No central party** learns your social graph, content or IP address.
4. **Your data stays yours**: in your folder, under your control, deletable on your devices.

**What it doesn't promise** (stated honestly in user docs):
- anonymity from friends or network observers
- protection after a friend has seen something (unfriending isn't retroactive)
- security on an already-compromised device

## 2. Assets

| Asset | Where it lives | Why it matters |
|---|---|---|
| **Identity key** | `identity/identity.key.enc` (optional), the 24-word recovery phrase | Controls the device list, which is the whole account |
| **Device keys** (endpoint and signing) | `identity/device-key.enc`, and daemon/sidecar memory | Impersonating a device, posting as the user |
| Passphrase | The user's memory, and briefly daemon memory | Unlocks the keys |
| **Content**: posts, media, chats, comments | The BitBook folder (plaintext on disk), transfers, storage nodes (ciphertext) | Privacy |
| **Metadata**: friend graph, audience lists, device list, IP addresses, online times, post timing and sizes | Feeds (`audience.json`, `devices.json`, presence), the network, relays, the DHT | Privacy and safety |
| Private state (self feed) | `feeds/self/` on own devices | Friends list, blocks, read markers |
| Integrity and availability of feeds | Everywhere | Trust in what you see, and being able to see it |

## 3. Trust boundaries

```
 ┌───────────────── user's device (OS user account) ─────────────────┐
 │ GUI / CLI ──local IPC──► daemon ──local IPC──► sidecar ──QUIC──┐  │
 │ plugins ────local IPC──►   │                                   │  │
 │                          folder (plaintext) + keys (encrypted)  │  │
 └─────────────────────────────────────────────────────────────────┼──┘
     friends' devices ◄──── TLS 1.3 (authenticated by endpoint keys) ┤
     friend-run relay (forwards ciphertext)  ◄───────────────────────┤
     Mainline DHT (public)  ◄── signed records: endpoint + relay URL ┤
     own nodes / storage nodes (ciphertext only)  ◄──────────────────┘
```

## 4. Adversaries, threats and protections

| # | Adversary / threat | Protection (reference) | Residual risk |
|---|---|---|---|
| **A1** | **Stranger on the internet** tries to connect, fetch blobs or join gossip | Friends-only allowlist at three levels, failing closed on `None` (SPEC §11, analysis §5.4). Unknown endpoints may send only one of a few `bitbook/1` messages, rate-limited (SPEC §9.3). | CPU cost of rejected handshakes (a DoS attempt), mitigated by cheap checks before `Incoming::decrypt` |
| **A2** | **Stranger with a photo of an invite QR** sends a `FRIEND_REQUEST` first, using a friend's display name | The single-use token (SPEC §9.2), manual approval, and the **friend confirmation code** compared face to face before approving (SPEC §9.3) | A user who approves without comparing codes |
| **A3** | **Stranger with a photo of a pairing QR** pairs the new device into *their own* account, or races the real device | The 6-digit confirmation code is compared on both screens, and it binds the identity, the new device's keys and the token (SPEC §3.5). There's a 10-minute token lifetime, and it's single-use. The new device binds the token to the first identity that asks, shows that account with the code, and gives its claim only after its user confirmed; a mismatch withdraws the token (TODO 2.16a). | The code's encoding must really be 6 digits (§6, item 1) |
| **A4** | **Network observer** (Wi-Fi, ISP) | QUIC and TLS 1.3 everywhere. Relays see only ciphertext. | Observers see IPs, timing and volume (traffic analysis). **Out of scope** (no Tor). |
| **A4b** | **Observer on the same LAN** (café, office, campus Wi-Fi) | mDNS announcements carry the node's **stable endpoint ID** and local addresses (V2). **Default `network.mdns = "trusted"`** (SPEC §10.1): the node only *browses* (queries carry no ID) and **announces only on networks the user marked as trusted**, recognised by a hashed gateway MAC address. Face-to-face invites and pairing carry addresses in the QR, so they don't need mDNS. | On trusted networks, everyone on that LAN sees the ID. On untrusted networks, the node reveals nothing through mDNS (it does still send queries). A spoofed gateway MAC could make a hostile network look trusted: accepted, because the ID alone gives access to nothing (A1). Users who choose `"always"` accept the tracking risk. |
| **A5** | **DHT observer or poisoner** | Records are signed by the endpoint key (unforgeable). Under `relay_only` they hold the relay URL only: **IPs are never published, and nothing is published without a relay** (verified live, V4). `no_publish` and "DHT off" are options. The DHT bootstraps from friends' and own devices' DHT nodes (their presence `dht`, E10); the public bootstrap servers are added only while `network.dht_public_bootstrap` is on (the default), and then learn the node's IP address. | Anyone who knows an endpoint ID sees its relay and online status. Rotatable device keys. |
| **A5b** | **Public DHT bootstrap servers** (`router.bittorrent.com`, `dht.transmissionbt.com`, `dht.libtorrent.org`, `relay.pkarr.org`) | Bootstrap from friends' nodes first, with the public servers as an optional fallback (`dht_public_bootstrap`, SPEC §10.1, TODO D6) | While the fallback is used, those servers learn the node's IP and that it runs a DHT client. They don't learn its identity or its friends. |
| **A6** | **Relay operator** (a friend in the circle) | End-to-end TLS, so the payload is unreadable | Sees endpoint IDs and timing, and can drop traffic (availability). Run relays within the circle. |
| **A7** | **Malicious friend** | Every batch, record and blob is verified. Forgeries are quarantined, and forks are detected (SPEC §8.4). Audiences limit what they receive, and the mesh serves only audience members (SPEC §11.3). Since SPEC 0.5 (pre-freeze review):<br>• **Relabelling** content of one feed as another's is rejected (feed binding §8.4, audience binding §6.7).<br>• **Claiming someone else's device** or **faking its presence** to trigger the "keys in use elsewhere" shutdown is rejected (key uniqueness §3.2, presence binding §10.3, duplicate detection only for one's own identity §3.7).<br>• **Re-encoding signatures** to fake forks fails (strict Ed25519 and base64url §2.1–§2.2, forks by payload §7.1).<br>• **Watching a feed's gossip** without being in its audience fails (per-audience `topic_key` §9.4).<br>• **Resurrecting removed files** through snapshots fails (tombstones §8.3). A reader that starts from a snapshot (§8.4 step 2) verifies the snapshot batch, its manifest and the role rights of every listed file, but not the pruned history before it: a fork hidden there shows only if an older copy turns up.<br>• **Serving an old `devices.json`** (validly signed, from before a revocation) to a device that doesn't know the owner's devices yet is avoided: such a device takes the first list only from the user's own devices (TODO 2.16c), and afterwards only a **valid successor** replaces a held one (no entry dropped or un-revoked, SPEC §3.2), wherever it arrives from.<br>• **Passing off shared state** signed by a device that isn't the primary fails: receivers resolve state documents as SPEC §7.1, §3.2.1 and §8.3 say. A copied comment is verified against its author's newest list before it's written (§6.4). | Can **leak** content they received (unpreventable). Can **spam** their own feed, so add **per-friend storage quotas and rate limits** (§6, item 3). Can **withhold** or serve stale data, which affects availability only, because heads are monotonic and other friends supply fresh data. Can **serve slowly**: a download moving less than 1 MiB in 2 minutes is stopped and tried again next round (TODO 3.8), and a large file's parts are spread over every provider, so one slow friend holds up only the parts it serves. |
| **A8** | **Semi-trusted storage node** (role `storage`) | Ciphertext only, with epoch keys held by members (SPEC §12). **Implemented (TODO 5.1):** a storage device is never an epoch-key recipient and can't be paired with the identity key; it signs nothing but its presence and keeps its device list locally; it runs only the storage node, fetches nothing but mirror feeds (whatever it's offered) and serves each only to its `readers.json` and the owner's reading devices. Tests scan a storage device's whole folder for a post's text, and a friend reads the owner's post through it while the owner is offline, verified as the owner's. **A `storage` device, the owner's or a friend's, is served only its owner's mirror feeds** (SPEC §11.2), and may sign only its own presence (§3.2), so a compromised VPS can neither read plaintext nor publish content. That includes heads: a friend's storage device is answered like a stranger (fixed in the 1.0 review, TODO 2.18). Mirror feeds are accepted only from the current or a former primary (E4), so no other device can plant ciphertext in them either. | Sees blob sizes and timing, and can delete (availability) |
| **A9** | **Lost or stolen device** | A copy of a device's keys running elsewhere (a stolen disk image, a restored snapshot) is found when its batches reach an own device or a friend: the device stops, stays stopped and re-keys (TODO 2.16f). Keys are encrypted with an Argon2id-derived key, the device is revoked with `last_seq` (SPEC §3.2), and the identity key can be kept offline (ADR-0006) | **The folder is plaintext.** Without full-disk encryption, the thief reads your content and friends' content. Headless nodes may keep their device key unencrypted (0600) or in the OS keyring, but they never hold the identity key (the daemon refuses an unattended mode on a device that does, TODO 4.10), and a stolen node is revoked. A revoked device can't get back on a friend's allowlist with an older, validly signed device list: a stranger's `FRIEND_ACCEPT` counts only for a pending request (SPEC §9.3, fixed in the 1.0 review). Its records and self events count only from its own chain up to `last_seq` (SPEC §3.2). A stolen device's friend and audience requests are undone once it's revoked (the primary re-folds the self feed without its post-loss events, SPEC §3.2). Changes made on a non-primary device reach friends only when the primary is online, but every own device stops serving a removed friend at once (§3.2.1). Files removed or changed by hand stay on the device in `.local/trash/`, `.local/quarantine/` and `.local/originals/` until emptied (TODO 2.8: never lose data). A backup (`ExportBackup`) holds no key: a stolen backup gives the folder's plaintext, not the ability to sign. |
| **A10** | **Malicious or compromised plugin** | Out of process, permissioned API, no keys, no folder writes (ADR-0008). A plugin can't drive the networking sidecar either: its socket requires a per-launch token the daemon passes on the sidecar's stdin (SPEC §11.5). **Implemented (TODO 4.14, ADR-0015):** each plugin has its own server and socket (0600) and a 32-byte token on its stdin, checked in constant time on every call; every call is checked against the grants; it may edit or delete only posts it created (`generator`); rate limits stop floods; upload names and handles can't leave its staging folder; only declared, schema-valid UI is shown. Supervision restarts a crashed or silent plugin and turns it off after 3 crashes in 10 minutes; the daemon is unaffected. Clients show a record's `generator` only when it's a well-formed `<id>/<version>`, so a friend can't put terminal escapes or a fake label in it. **OS confinement:** Linux bubblewrap (no network, no user files, read-only code), verified by a test plugin that tries to read a file, write its code and connect. Each check is shown necessary by a mutation run (`HostSecurityTests`, `SupervisionTests`). | On **macOS**, plugins run **unsandboxed** (owner decision, ADR-0010), and on **Windows** too until AppContainer is built (TODO 5.3), as on Linux without bubblewrap: such a plugin could read the plaintext folder and use the network. Mitigated by a prominent install warning with extra confirmation, and by author signatures. A plugin's posts go out as the user's (marked "via" it), within its rate limits. |
| **A11** | **Another local user or process** calls the daemon API | Normative in **SPEC §11.5**: local APIs only for the same OS user (a Unix socket at 0600 in a 0700 directory, or a named-pipe ACL), with per-plugin tokens | Malware running as the same user is out of scope (A12) |
| **A12** | **Malware with the user's privileges** | Out of scope. Keys are decrypted only in daemon memory. | Full compromise |
| **A13** | **Supply chain** (dependencies, build) | Exact pins, lock files, locked restores, NuGet source mapping, `cargo --locked`, GPL-compatible dependencies only, owner approval for new dependencies | Compromised upstream releases. Mitigated by deliberate upgrades, and later by signed releases and reproducible-build checks (TODO 5.7–5.8). |
| **A14** | **Replay** of messages or batches | Batches are idempotent and hash-chained. Invite and pairing tokens are single-use. A stale own device can't re-add a removed friend: only the **primary device** publishes audiences and epoch keys (SPEC §3.2.1), and a revoked device's requests are undone when the primary re-folds (§3.2). | none identified |
| **A15** | **Future quantum adversary** (harvest now, decrypt later) | none in v1.0 (classical X25519 and Ed25519) | Recorded traffic could be decrypted later. Revisit when Iroh or rustls offer post-quantum hybrid key exchange. |
| **A16** | **Stolen recovery phrase**: someone restores the account onto their own machine (SPEC §3.6) | A restored device reaches nobody by itself: each friend's user must **approve** its announced device list (`DEVICE_ANNOUNCE`), seeing which devices it adds, and only then does that friend let it connect or fetch the account's feeds back. The announcement must come from a device the list names, and a list that drops entries is refused. Without a backup, the device can't even sign a list until a friend's invite is scanned face to face. (TODO 2.16d) | With the phrase, the thief signs valid device lists; a friend who approves without asking the user gives the thief their copies of the account's feeds. Revoking the thief's device (TODO 2.16g) and asking friends to decline are the remedies. |

## 5. Security invariants (enforced by design and tests)

These restate the AGENTS.md invariants 4–12 and SPEC §11 from the security angle:
- **Fail closed:** unknown means rejected.
- **Verify before writing:** nothing unverified reaches the folder.
- **Verify again when reading back:** a rebuild or reconciliation re-verifies every chain, hash and signature from disk (`FeedLoader`), and never follows symbolic links, so a file planted in the folder (by hand, another program, or a synced copy) isn't trusted because it's local.
- **No n0 services and no telemetry:** nothing leaves the machine outside the protocol.
- **IP addresses only to friends.**
- **Keys never leave the daemon**, and no plugin ever sees them.
- **Crypto only through vetted libraries**, with domain-separated signatures.

## 6. Open items (resolved in SPEC draft 0.4 unless noted)

1. ✅ **Pairing code encoding** (SPEC §2.3, §3.5), now in the spec: "the first 20 bits in decimal" can reach 1,048,575, which is **7 digits**. **Fix:** `code = (big-endian uint32 of the first 4 bytes of the BLAKE3 hash) mod 1,000,000`, shown as 6 zero-padded digits. That's about 19.9 bits: a single online guess has a 1-in-a-million chance within a 10-minute single-use window, which is adequate against A3.
2. ✅ **Friend confirmation code** (SPEC §9.3), now in the spec: at approval, both devices show a 6-digit code derived from `BLAKE3(inviter_identity || invitee_identity || token)`, and the inviter confirms that they match before approving. This closes A2.
3. ✅ **Per-friend quotas** (SPEC §16), in the spec and in the daemon since TODO 3.5 (`FriendQuotas`): 10 GiB stored per friend feed, not counting media the user asked for, and 600 new batches per friend per hour. Past either, fetching from that feed pauses and the user is told. This limits A7 spam. The defaults are tuned in the scale test (TODO 5.4).
4. ✅ **Local IPC access control** (SPEC §11.5), now in the spec: add it to SPEC or the daemon design (TODO 2.4), and to the security review scope.
5. ✅ **Identity-key transfer in `DEVICE_PAIR`:** acceptable over the authenticated channel after the code has been confirmed. It needs a passphrase on the new device, and the default is not to transfer (SPEC §3.5).
6. 🟡 **Full-disk encryption guidance** (DESIGN.md onboarding, TODO 4.4): onboarding should check the OS's disk-encryption status where it can, and recommend enabling it (A9).
