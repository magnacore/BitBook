---
name: bitbook-encryption
description: How BitBook's storage-node encryption (SPEC §12) is built and tested — HPKE epoch keys, BBE1 encrypted blobs, mirror feeds, storage devices and reading through them — and the traps already hit (epoch 0, hash-sequence naming, storage devices' signing rights, the independent Python reference). Use before changing epoch keys, mirrors, storage devices, or anything in Core's Crypto/Mirrors.
---

# BitBook encryption for storage nodes (SPEC §12)

Contracts: SPEC §7.3, §11.2, §11.4, §12 (1.2), [src/BitBook.Core/AGENTS.md](../../../src/BitBook.Core/AGENTS.md), [src/BitBook.Daemon/AGENTS.md](../../../src/BitBook.Daemon/AGENTS.md), THREAT_MODEL A8.

## Where things are

- Core: `Crypto/Hpke` (RFC 9180 base mode, composed from NSec), `Crypto/EncryptedBlob` (BBE1 over Geralt's `secretstream`), `State/EpochKeysDocument.Create/TryOpen`, `ReadersDocument.Create`, `Mirrors/MirrorIndex`.
- Daemon `Encryption/`: `EpochKeys` (primary writes `keys/<epoch>.json`; any recipient opens), `Mirrors` (primary writes `mirror-<feed>-<epoch>` while a storage device exists), `StorageNode` (all a storage device runs), `MirrorReader` (reading a friend's feed through their storage device; it remembers what it read, and gives a `MirrorSource`).

## Testing

- HPKE: RFC 9180 A.2.1 values are in `EncryptionTests` (the RFC text: rfc-editor.org/rfc/rfc9180.txt, Appendix A.2).
- Everything else against `tests/BitBook.Core.Tests/Encryption/reference.py` (Python `cryptography` + PyNaCl, independent of .NET). Run it with `python3 -I`; `secretstream` headers are random, so it writes new ciphertexts every run (tests decrypt whatever is there): rerun only to add cases. `*.bin` is `binary` in `.gitattributes`.
- Daemon flows: `EpochKeyFlowTests`, `MirrorFeedTests` (drives `Mirrors.MaintainAsync` with keys from `KeyStore.TryUnlock(World.Passphrase)`), `StorageNodeTests` (`World.PairAsync(..., role: Storage)` returns at Running: no main feed ever comes; `StorageNode.FetchNowAsync` skips the interval, and a call from an owner's device does too).

## Traps already hit

- **Epoch 0 means "never mirrored, no keys"** (`keys/<epoch>.json` needs ≥ 1). Audience feeds start at 1; tests that asserted epoch numbers after a takeover moved by one.
- **Name a file by the hash its batch records**: for a hash sequence (> 256 MiB) that's the sequence hash, not BLAKE3 of the file. The mirror index, the blob key and the reader's check all use `BlobHasher.HashFileAsync(...).Hash`.
- **A storage device may sign only its presence** (SPEC §3.2): it can't publish `devices.json`, so it keeps `.local/devices.json` (`OwnDevices.KeepLocalCopy`, `TryRead` falls back to it). Never give it the identity key or make it an epoch-key recipient.
- **A friend's `Contact.Endpoints` include their storage devices**: normal head queries must skip them (`SyncService.AskAsync`), or a mirror-only answer counts as "answered".
- **A storage device learns about its owner's devices only from the mirrors** (TODO 5.44): any rule there that reads `OwnDevices.Current` works with the list of its last fetch. A chain by a signer it doesn't know yet needs the list first (`StorageNode.LearnNewPrimaryAsync`).
- **Two primaries may write the same mirror for a while** (TODO 5.41): different bytes at one path are a conflict that loses both, so a new primary's first `index/<seq>` skips far ahead. And "no index here" in an earlier epoch doesn't mean "never mirrored": ask `MirrorTakeover.Awaits` first.
- **Reading through a storage device reuses the engine**: `MirrorReader.Through(source, network)` is an `INetworkTransport` (a `DelegatingTransport`) whose fetches look up the plaintext hash in the index, fetch the ciphertext from the storage device, decrypt and check the hash; `FeedSync` verifies everything else as from the owner. Don't build a second verification path. Dispose it after the sync: `FetchBytes` leaves every blob in the store, tagged, so what's only read on the way (ciphertexts, indexes) must be dropped or it piles up for good (TODO 5.35).
- **A test that restarts both the friend and the storage device needs `World.KeepPorts`**: by default the test world gives every restarted device a new port, and with the owner offline nobody can tell the friend where the storage device went. And try what a *user* does, not only the sync: `FetchMedia` never asked storage devices until a 300 MB test called it (TODO 5.32).
- **Nothing leaves a mirror because its plaintext is missing** (TODO 5.32): a recovered account has the chains long before the files. `MirrorContent.Deleted` needs an explicit `remove` of every path with those bytes, `Superseded` a newer version that's really on disk. Superseded files and heads leave only the current epoch's mirror: taken from an earlier one, a member who was away since finds files and no head (`AFriendWhoMissedANewEpochStillGetsWhatCameBeforeIt`). Encrypting the same plaintext again gives another `c/<hex>` (random header), so a mirror's tombstones never block a file that comes back.
- The secretstream reader must look one chunk ahead even after a short chunk, and a `FINAL` with anything after it is refused (a test appends a chunk after a full final one).
- **A revoked recipient means a new epoch, not a rewrite** (SPEC §12.1, TODO 5.2): `EpochKeys.ReconcileAsync` would happily drop the revoked device and write the next `seq` with the same key, which it already knows. It refuses to while `HoldsRevoked`, and the audience reconcile (`FriendService`, via `KeyHeldByRevoked`) bumps the epoch. Detection reads the current keys' recipients, so a friend's device-list update must run the **audience** reconcile, not only the keys one.
- **A friend's contact is what reading through storage uses** (devices and peers), not their `devices.json` in the held `main`: a daemon stopped between the two kept a stale contact. Each round now takes the held list first (`SyncService.TakeDevicesAsync`).
- **Tests: don't poll `World.MainAudienceAsync` while the primary writes keys.** It verifies the whole feed, and a file written just before its batch shows up as "no valid chain carries this file". Read `audience.json` alone (`World.MainEpoch`).
- **The in-memory network needs no addresses, so it hides that two devices can't find each other.** A storage device got no copies at all without a relay until it published its presence and noted where its owner calls from (TODO 5.10a). Anything about who reaches whom needs a `RealNetworkTests` test that restarts both sides (a real sidecar gets a new port at each start).
- **`feeds/main` exists on a storage device** since then, holding only `presence/<itself>.json` and its chain: tests that list its `feeds/` must allow it, and no code may take `main` there for a feed to read.
- **Adversarial tests impersonate a device with a bare transport** (`StorageAdversaryTests`): stop the paired daemon, then `World.Network.CreateTransport(root, staging, itsEndpoint)`; on the in-memory network whoever holds the endpoint is that device. Serve forged answers with `SetRequestHandler` and `SyncService.FittingReply`, blobs with `AddFileAsync` (files under the transport's root) and `SetFeedAccessAsync`. Its signing key comes from `KeyStore(options).TryUnlock(World.Passphrase, …)`. Pin each defence by removing it and watching its test fail.
- A test that hangs or slows the longer own devices run: look at the self feed's batch count first (the progress ping-pong fixed in 5.2 made every call slower, minute by minute).
