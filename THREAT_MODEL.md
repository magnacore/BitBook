# BitBook Threat Model

**Status:** draft 0.1 (TODO S0.4, 2026-09-24). It's finalized in TODO 5.5, reviewed externally in 5.6, and updated whenever SPEC.md or the architecture changes.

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
| **A2** | **Stranger with a photo of an invite QR** sends a `FRIEND_REQUEST` first, using a friend's display name | The single-use token (SPEC §9.2), and manual approval. **Gap: the approver may not notice a look-alike name.** | **Open: add a friend confirmation code (§6, item 2)** |
| **A3** | **Stranger with a photo of a pairing QR** pairs the new device into *their own* account, or races the real device | The 6-digit confirmation code is compared on both screens, and it binds the identity, the new device's keys and the token (SPEC §3.5). There's a 10-minute token lifetime, and it's single-use. | The code's encoding must really be 6 digits (§6, item 1) |
| **A4** | **Network observer** (Wi-Fi, ISP) | QUIC and TLS 1.3 everywhere. Relays see only ciphertext. | Observers see IPs, timing and volume (traffic analysis). **Out of scope** (no Tor). |
| **A5** | **DHT observer or poisoner** | Records are signed by the endpoint key (unforgeable) and hold the relay URL only, never IPs (SPEC §10). `no_publish` and "DHT off" are options. | Anyone who knows an endpoint ID sees its relay and online status. Rotatable device keys. |
| **A6** | **Relay operator** (a friend in the circle) | End-to-end TLS, so the payload is unreadable | Sees endpoint IDs and timing, and can drop traffic (availability). Run relays within the circle. |
| **A7** | **Malicious friend** | Every batch, record and blob is verified. Forgeries are quarantined, and forks are detected (SPEC §8.4). Audiences limit what they receive, and the mesh serves only audience members (SPEC §11.3). | Can **leak** content they received (unpreventable). Can **spam** their own feed, so add **per-friend storage quotas and rate limits** (§6, item 3). Can **withhold** or serve stale data, which affects availability only, because heads are monotonic and other friends supply fresh data. |
| **A8** | **Semi-trusted storage node** (role `storage`) | Ciphertext only, with epoch keys held by members (SPEC §12) | Sees blob sizes and timing, and can delete (availability) |
| **A9** | **Lost or stolen device** | Keys are encrypted with an Argon2id-derived key, the device is revoked with `last_seq` (SPEC §3.2), and the identity key can be kept offline (ADR-0006) | **The folder is plaintext.** Without full-disk encryption, the thief reads your content and friends' content. Headless nodes may keep plaintext keys, but they never hold the identity key, and a stolen node is revoked. |
| **A10** | **Malicious or compromised plugin** | Out of process, permissioned API, no keys, no folder writes (ADR-0008) | As an OS process it can read the plaintext folder and use the network, until OS sandboxing (V12) |
| **A11** | **Another local user or process** calls the daemon API | **Requirement:** the local IPC is restricted to the same OS user (a Unix socket with 0600 permissions inside the user's directory, and a named-pipe ACL for the current user). Plugins authenticate with per-plugin tokens. | Malware running as the same user is out of scope (A12) |
| **A12** | **Malware with the user's privileges** | Out of scope. Keys are decrypted only in daemon memory. | Full compromise |
| **A13** | **Supply chain** (dependencies, build) | Exact pins, lock files, locked restores, NuGet source mapping, `cargo --locked`, GPL-compatible dependencies only, owner approval for new dependencies | Compromised upstream releases. Mitigated by deliberate upgrades, and later by signed releases and reproducible-build checks (TODO 5.7–5.8). |
| **A14** | **Replay** of messages or batches | Batches are idempotent and hash-chained. Invite and pairing tokens are single-use. | none identified |
| **A15** | **Future quantum adversary** (harvest now, decrypt later) | none in v1.0 (classical X25519 and Ed25519) | Recorded traffic could be decrypted later. Revisit when Iroh or rustls offer post-quantum hybrid key exchange. |

## 5. Security invariants (enforced by design and tests)

These restate the AGENTS.md invariants 4–12 and SPEC §11 from the security angle:
- **Fail closed:** unknown means rejected.
- **Verify before writing:** nothing unverified reaches the folder.
- **No n0 services and no telemetry:** nothing leaves the machine outside the protocol.
- **IP addresses only to friends.**
- **Keys never leave the daemon**, and no plugin ever sees them.
- **Crypto only through vetted libraries**, with domain-separated signatures.

## 6. Open items (feed into TODO S0.8)

1. **Pairing code encoding (SPEC §3.5):** "the first 20 bits in decimal" can reach 1,048,575, which is **7 digits**. **Fix:** `code = (big-endian uint32 of the first 4 bytes of the BLAKE3 hash) mod 1,000,000`, shown as 6 zero-padded digits. That's about 19.9 bits: a single online guess has a 1-in-a-million chance within a 10-minute single-use window, which is adequate against A3.
2. **Friend confirmation code (new):** at approval, both devices show a 6-digit code derived from `BLAKE3(inviter_identity || invitee_identity || token)`, and the inviter confirms that they match before approving. This closes A2.
3. **Per-friend quotas (new):** limits on stored bytes and on batches per hour per friend feed. Anything over the limit is paused and the user is told. This limits A7 spam. The defaults are tuned in the scale test (TODO 5.4).
4. **Local IPC access control (new requirement, A11):** add it to SPEC or the daemon design (TODO 2.4), and to the security review scope.
5. **Identity-key transfer in `DEVICE_PAIR`:** acceptable over the authenticated channel after the code has been confirmed. It needs a passphrase on the new device, and the default is not to transfer (SPEC §3.5).
6. **Full-disk encryption guidance:** onboarding should check the OS's disk-encryption status where it can, and recommend enabling it (A9).
