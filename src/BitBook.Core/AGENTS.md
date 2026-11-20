# src/BitBook.Core/AGENTS.md

## Purpose

The protocol core: encodings, cryptography, signed formats, keys, and (from TODO 1.5 on) the device list, records, state documents, folder layout and manifests. Everything here implements SPEC.md exactly and has no project references.

## Ownership

`src/BitBook.Core/` and its tests in `tests/BitBook.Core.Tests/`. The formats themselves are owned by SPEC.md (root), and the golden vectors by `docs/test-vectors/`.

## Local Contracts

- **Namespaces:**
  - `Encodings`: `Key32`, typed keys, bech32m, base64url, hash and signature strings, ULID, RFC 3339
  - `Crypto`: `DomainTags`, hashing (`BlobHasher`: a file's `file_hash` and hash-sequence hash in one pass), Ed25519, X25519, codes, Argon2id, XChaCha20-Poly1305, `Hpke` (RFC 9180 base mode, SPEC §12.2, composed from NSec's X25519, HKDF and ChaCha20-Poly1305) and `EncryptedBlob` (`BBE1` blobs, SPEC §12.3, streaming through Geralt's `secretstream`)
  - `Formats`: the JSON model, `StrictJson`, `Jcs`, `SignedJson`, `FrontMatter`, `SignedRecord`
  - `Keys`: the recovery phrase, machine binding, key files
  - `Devices`: `devices.json`, claims, succession and merge rules, the key-uniqueness registry
  - `Records`: record models, the reader, contextual validation and the writer
  - `State`: state documents and their resolution (single writer, forks, primary selection)
  - `SelfFeed`: self events, the fold, compaction and `.local/friends.json`
  - `Layout`: feed names and IDs, the path and kind rules, the folder layout
  - `Manifests`: batches, heads, snapshot manifests, `ChainState` (linking and forks) and `BatchRules` (role rights, revocation, feed binding)
  - `Settings`: `bitbook.toml` (`BitBookSettings` with the defaults, and `SettingsFile`: strict parse, shared overrides and comment-preserving write-back)
  - `Invites`: the face-to-face invite (SPEC §9.2): create, strict URI parse, canonical JSON
  - `Messages`: `bitbook/1` messages (SPEC §9.1, §9.3): the envelope, error codes, the stranger-allowed list, the friend messages (verifying their embedded `devices.json` and `profile.md`), and `AddressRules` shared with invites; gossip (`GossipTopic.Id`, `HEAD_ANNOUNCE`)
  - `Mirrors`: the mirror index (SPEC §12.4: encrypted, canonical, sorted entries)
  - `Feeds`: `FeedMerge` (the union of chains: content, tombstones, conflicts, origin revocation), `StateResolver` (current state versions), `FeedRecords` (edits and deletes applied) and `FeedLoader` (rebuild a feed from its folder, verifying everything again; `FeedFile`, `FeedFiles.Scan`)

  (The folder isn't called `Encoding`, because a `BitBook.Core.Encoding` namespace would shadow `System.Text.Encoding`.)
- **Packages:** NSec, Geralt (only for `secretstream`, which NSec lacks) and Blake3 (crypto, D5), and Tomlyn (TOML syntax tree for `bitbook.toml`, D10). Nothing else without the owner's approval.
- **Crypto only through NSec and Geralt (both libsodium) and the Blake3 package** (invariant 10). HPKE is the RFC 9180 composition of NSec primitives (V10), never a new primitive; secret intermediates (DH output, HPKE secrets, plaintext buffers) are zeroed. Every signing tag and `derive_key` context comes from `DomainTags`: `SigningInput.Build` and `Hashing.DeriveKey` refuse unregistered ones, so adding a label means adding it to SPEC §2.3 and `DomainTags` together.
- **Strict by default.** Parsers accept only the canonical form: bech32m lowercase with zero padding, base64url without padding or trailing bits, uppercase ULIDs, second-precision `Z` timestamps, canonical stored JSON, and the exact YAML subset. Parsing returns `TryX(…, out error)`. Parsers never throw on hostile input, and the randomized tests check that.
- **Materialization is order-independent.** `FeedMerge`, `StateResolver` and `FeedRecords` depend only on the set of inputs, never on arrival order, so every node derives the same feed. Where the spec says "keep the first seen", pick a deterministic winner instead (the lowest hash), and pin it with a shuffled-order property test.
- **Disk is untrusted input.** `FeedLoader` re-verifies chains, hashes (streamed, `Hashing.Blake3FileAsync`), records and signatures, never follows symbolic links, and checks sizes before reading. Reading is allowed in Core; writing the folder never is.
- **Verification results, not side effects.** Core returns outcomes and reasons (`ChainResult`, `string? error`) and never writes the folder or quarantine; the daemon's single writer queue does (invariants 1 and 5).
- **Secrets:** key material stays in NSec `Key` objects or in `DeviceSecrets`, which zeroes itself on dispose. Passphrase bytes are zeroed after use, and passphrases are NFC-normalized UTF-8 (SPEC §3.4).
- **Test vectors first:** every format type is tested against `docs/test-vectors/v1` (through `tests/BitBook.Core.Tests/TestVectors.cs`), or, where the Rust generator has no crate (Argon2id, XChaCha20-Poly1305), against an independent reference value computed outside .NET and recorded in the test with its source. SPEC §12 is checked against RFC 9180 Appendix A.2 and `tests/BitBook.Core.Tests/Encryption/reference.py` (Python `cryptography` for HPKE, PyNaCl's libsodium for `secretstream`), whose outputs (`reference.json`, `bbe1-*.bin`) are committed beside it.
- **A defect in SPEC found here becomes a versioned change** (SPEC §17.1; the errata list, §17.4, closed with 1.0), fixed in SPEC, the code and the vectors together.

## Work Guidance

- `Resources/Bip39/english.txt` is the official BIP39 word list (SHA-256 `2f5eed53a4727b4bf8880d8f3f199efc90e58503646d9ff8eff3a2ed3b24dbda`, checked when it's loaded), shared with the test-vector generator. Never edit it.
- Deterministic `internal` overloads (fixed salt and nonce) exist only for test vectors. The public APIs always draw from `RandomNumberGenerator`.
- The writer may be stricter than the reader (for example, `FrontMatter` quotes values that YAML 1.1 libraries misread), but the reader follows the SPEC exactly, so other implementations' files are accepted.

## Verification

`./build.sh dotnet`: `tests/BitBook.Core.Tests` (vectors, subset rules, randomized parser robustness).

## Child DOX Index

None.
