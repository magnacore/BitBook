# native/bitbook-net/AGENTS.md

## Purpose

`bitbook-net`, the Rust networking sidecar. It hosts Iroh (connections, hole punching), `iroh-blobs`, `iroh-gossip`, DHT and mDNS address lookup, and friends-only access control, and it exposes a narrow gRPC API to the daemon (analysis §5.3, ADR-0002).

## Ownership

Everything under `native/bitbook-net/`. The Iroh configuration rules themselves are root invariants 6–9 and SPEC §10–11.

## Local Contracts

- **Thin:** no social or sync logic here. Only networking, access-control enforcement and blob and gossip plumbing.
- **Dependencies:** exact `=` pins for the Iroh crates (root invariant 9). `Cargo.lock` is committed, and builds use `--locked`. A new crate must be GPL-3.0-compatible and needs the owner's approval.
- **Lints (`Cargo.toml`):** `unsafe_code = forbid`, `missing_docs`, clippy `all` + `pedantic`. Everything must be clean under `-D warnings`. `clippy.toml` lists "BitBook" as a valid doc word.
- **Toolchain:** Rust 1.97.1 from `/opt/anaconda3/envs/rustvenv/bin`. There's no `rustup`, so the minimum version is `rust-version = "1.97"` in `Cargo.toml`. Don't add `rust-toolchain.toml`.
- **Targets:** `x86_64-unknown-linux-gnu` and `aarch64-unknown-linux-gnu` build locally (arm64 via the conda cross linker, see the `bitbook-build` skill). macOS and Windows are built in CI.
- The protocol constants (`BITBOOK_ALPN`, `FORMAT_VERSION`) must match `BitBook.Core.ProtocolConstants`.
- **Modules:**
  - `endpoint.rs`: builds the endpoint from `presets::Minimal`, with no n0 services
  - `access.rs`: the `after_handshake` friends-only hook and the `Allowlist`
  - `blob_access.rs`: blob connect and per-hash interception, and the `BlobAcl`
- **Lifecycle:** shut the node down with `Router::shutdown()` only. It already shuts down the blob store (through `BlobsProtocol::shutdown`), and a second `store.shutdown()` fails with "Sender closed" (V5).
- **Storage:** import own media with `ImportMode::TryReference`, and place verified downloads with `ExportMode::TryReference`, so the folder holds the only copy (V7).
- **Soak suite** (`tests/soak.rs`, ignored by default): `./build.sh soak`. **It must pass on every iroh or iroh-blobs upgrade** (ADR-0009).
- **No-n0 check** (`tests/v2_trace.sh [seconds]`, needs strace and python3): **rerun it whenever endpoint, relay or address-lookup configuration changes, or iroh is upgraded**. Exit 0 = PASS, 1 = n0 contacted, 2 = capture invalid. `ANALYZE_ONLY=1` re-analyses the last trace (docs/validation/V2.md).
- **Every negative access test has a control** (grant the permission, then the same action must succeed). See `tests/access_control.rs`.

## Work Guidance

- Async code uses `tokio`. gRPC uses `tonic` and `prost` (TODO 2.2, pending approval D12).
- **The API is `src/BitBook.Contracts/Protos/sidecar.proto`** (shared with the daemon). Follow its launch rules: read one `Bootstrap` from stdin before listening, require the session token on every call, write only to `staging_dir` and `store_dir`, and keep no access state across restarts.
- Every `.rs` and `.toml` file starts with the SPDX header.

## Verification

```bash
./build.sh rust     # fmt --check, clippy -D warnings, tests, build (all --locked)
```

## Child DOX Index

None.
