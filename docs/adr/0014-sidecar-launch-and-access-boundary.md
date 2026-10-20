# ADR-0014: The sidecar is a token-authenticated child that holds no access state

- **Status:** Accepted
- **Date:** 2026-10-07
- **TODO:** 2.1, 2.2

## Context

The daemon drives the Rust sidecar (ADR-0002) over a local gRPC API (`sidecar.proto`). The sidecar needs the device's endpoint key to run TLS, and it enforces who may connect and what they may fetch. SPEC §11.5 limits local APIs to the same OS user, but plugins run as that user too, and on macOS without a sandbox (ADR-0010), so file permissions alone don't keep a plugin away from the sidecar's socket. Received media should live in the folder without a second copy (V7), while the daemon is the folder's only writer and nothing unverified may enter the folder (invariants 1 and 5).

## Decision

1. **Launch:** the daemon starts the sidecar as a child and writes one `Bootstrap` message to its stdin: a per-launch 32-byte session token, the endpoint key (never the identity or signing keys) and its directories. Stdin stays open; end of file means the daemon is gone and the sidecar exits.
2. **Authentication:** every RPC carries the token as metadata, checked in constant time. The socket lives in a 0700 directory owned by the user, and is 0600.
3. **No access state across restarts:** the allowlist and the feed-grouped blob grants live only in memory. After a restart everything is denied until the daemon replays them.
4. **Writes:** the sidecar writes its store, a staging directory, and in exactly one case the folder: a fetched raw blob is moved to a new file the daemon names, inside the folder, never overwriting. Its hash is its file hash, already verified while streaming. Hash sequences are reassembled in staging, and the daemon checks `file_hash` and moves them.
5. **Unfriending** closes the peer's open connections at once, not only new ones.

## Alternatives considered

- **Key over the socket in `Start`:** simpler, but the key would cross the socket that a same-user process can reach.
- **Socket permissions only:** don't stop a same-user, unsandboxed plugin.
- **Persisting ACLs in the sidecar:** a stale ACL after a crash could serve a removed friend; replaying from the daemon fails closed.
- **All downloads through staging:** keeps the daemon the sole folder writer, but moving a referenced file breaks the store's reference and forces a second copy of every received photo and video (V7).

## Consequences

- A changed endpoint key (re-keying after a copied folder, SPEC §3.7) means restarting the sidecar.
- The daemon's supervisor (TODO 2.3) must replay peers, grants, topics and relays after every sidecar start.
- The folder has a second, narrow writer; the rule and its checks live in `node.rs` and are covered by mutation-tested end-to-end tests.
- Windows uses a named pipe with the same token rule (TODO 2.2b).

## References

- `src/BitBook.Contracts/Protos/sidecar.proto` (LAUNCH, STATE, WRITES)
- SPEC §9.3, §11, §11.5; THREAT_MODEL A10; docs/validation/V7.md
- `native/bitbook-net/tests/sidecar_api.rs`, `tests/process.rs`, `tests/storage.rs`
