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
  - `main.rs`: `bitbook-net serve --socket <path>` (Unix) or `serve --pipe \\.\pipe\<name>` (Windows, TODO 2.2b); reads the `Bootstrap` from stdin and exits when stdin closes
  - `server.rs`: the Unix-socket server (directory 0700 and owned by the user, socket 0600, only a stale socket is ever removed) and the Windows named-pipe server (local clients only, `first_pipe_instance` so no other program's pipe is used, the default access list, which lets only its creator and administrators write), both on one `run` with the token interceptor and a bounded graceful shutdown. Windows code is linted by CI's Windows job.
  - `service.rs`: the `Sidecar` gRPC service and the constant-time token check
  - `node.rs`: the running node: endpoint (at the port of the last run if it's free, else any; reported as `Addresses.port`), router, blob store (GC on, `bb/<hash>` tags), gossip, downloader, address lookups (hints, DHT on a port it picks and reports as `Addresses.dht_port`, mDNS by mode), relays, path rules
  - `endpoint.rs`: the endpoint's ALPNs and relay mode (`presets::Minimal`, no n0 services); its `builder` is the Stage 0 test helper
  - `access.rs`: the `after_handshake` friends-only hook and the `Allowlist`
  - `blob_access.rs`: blob connect and per-request interception, and the feed-grouped `BlobAcl`
  - `fetcher.rs`: downloads, one provider after another (`Pace`: 64 KiB in 30 seconds, 16 KiB for a part of a large file; who's slower is left for the next and asked last for 10 minutes), never more than the size the feed declares, and what's on its way or half done protected from the store's collector. Progress counts what's here already, whoever sent it and whenever (`progress_goes_on_from_what_is_here`)
  - `requests.rs`: `bitbook/1` handler (peers: many streams; strangers: one message, rate-limited), the `RequestHub` and outgoing requests
  - `events.rs`: the `EventBus` and the `ConnectionTracker` (per-peer counts, path type, closing on unfriend)
  - `vendor/`: changed copies of iroh, noq-proto and iroh-gossip (ADR-0016; [vendor/README.md](vendor/README.md) says what differs and what to do at an upgrade). Change nothing else there, and keep `changes.patch` in step.
  - `bootstrap.rs`, `framing.rs`: the launch message and `bitbook/1` framing
  - `lan.rs`: the network fingerprint, from the default gateway's MAC: `/proc` on Linux, `netdev` on macOS and Windows (at the versions iroh's netwatch already uses there; move them with iroh). Its test asks the system's own tools for the same router, on CI's Mac and Windows. No gateway or no MAC: no fingerprint, so nothing is announced (fail closed).
- **Never iroh-blobs' own downloader** (TODO 5.43): it waits for a provider as long as the connection lives. And a file being fetched needs a temporary tag for its whole time, or the collector removes its finished parts after 5 minutes (`tests/fetching.rs`, with `Tuning` to shorten the times).
- **What a friend wrote can't be trusted to be usable:** an address, relay or hint that can't be used, or is n0's, is left out without an error; only the daemon's own start-up settings are refused. Relay names are looked up with the system's name servers only, never iroh's public fallback.
- **Only peers learn this device's addresses** (`Builder::tell_addresses_to`, invariant 8): anything new that sends them somewhere needs a test in `tests/address_privacy.rs`, with a friend as the control.
- **Only what was added as a large file opens its parts** (`BlobAcl`): any other blob made of hashes would otherwise open those.
- **Blob store rules:** after every download the blob, and each part of a hash sequence, is checked to be complete before use (`complete_size`): what's missing is `NOT_FOUND`, never an internal error. Every success is durable: `keep` commits the store (`sync_db`) before an RPC reports a blob as added or fetched, because the store batches its database writes (a kill right after would lose the record; `tests/BitBook.Net.Tests/RealRestartTests.cs` guards it). Import with `.temp_tag()` and then set the `bb/<hash>` tag. A plain `.await` adds a second, persistent tag, and the blob could never be dropped. `ListBlobs` names what has such a tag. `Drop` deletes the tag; the store's GC removes only its own files (`tests/storage.rs` proves a referenced folder file survives).
- **Paths:** reads only regular files inside `folder_root` (symbolic links refused); writes only new files (`create_new`, existence checked), only in `staging_dir`, or (raw blobs) inside `folder_root`. A raw blob's directory must already exist (it's canonicalized to check where it really is); the daemon makes it.
- **Providers:** a raw fetch asks the providers in the daemon's order (its preference). A split fetch (hash sequences) starts each part with another provider (`Fetcher::sequence`), so the parts spread over all of them (V5d, TODO 3.8 soak).
- **Lifecycle:** shut the node down with `Router::shutdown()` only. It already shuts down the blob store (through `BlobsProtocol::shutdown`), and a second `store.shutdown()` fails with "Sender closed" (V5).
- **Storage:** import own media with `ImportMode::TryReference`, and place verified downloads with `ExportMode::TryReference`, so the folder holds the only copy (V7).
- **Soak suite** (`tests/soak.rs`, ignored by default): `./build.sh soak`. **It must pass on every iroh or iroh-blobs upgrade** (ADR-0009), and after every change to `fetcher.rs` or `blob_access.rs`: the daemon half found a regression nothing else did (TODO 5.43).
- **No-n0 check** (`tests/v2_trace.sh [seconds]`, needs strace and python3): it runs the production node idle (`examples/v2_idle_node.rs`) and also fails if mDNS **announces** in the default `trusted` mode on an untrusted network; `BITBOOK_V2_MDNS=always` is that check's control run. **Rerun it whenever endpoint, relay or address-lookup configuration changes, or iroh is upgraded**. Exit 0 = PASS, 1 = n0 contacted or announced, 2 = capture invalid. `ANALYZE_ONLY=1` re-analyses the last trace (docs/validation/V2.md).
- **Every negative access test has a control** (grant the permission, then the same action must succeed). See `tests/access_control.rs` and `tests/sidecar_api.rs`.
- **End to end:** `tests/sidecar_api.rs` drives real sidecars over their sockets with the generated client; `tests/process.rs` launches the binary the way the daemon does.

## Work Guidance

- Async code uses `tokio`. gRPC uses `tonic` and `prost` (D12); `build.rs` generates them from the shared proto and needs `protoc` (`PROTOC` or `PATH`; `/opt/anaconda3/bin/protoc` here).
- Integration tests take their scratch directories from `tests/common::Scratch` (under `CARGO_TARGET_TMPDIR`, deleted when the test passes, kept and printed when it fails), so test data never piles up.
- Debug builds stay small (`Cargo.toml` profiles): dependencies get no debug info and `opt-level = 1`, this crate keeps line tables only (backtraces show file and line), and there's no incremental cache. Together they took a full build's `target/` from ~3.6 GB to ~1.5 GB.
- Tests that spawn the sidecar binary wrap the child in a guard that kills it on failure; an orphaned sidecar holds the test's output pipe and hangs the run.
- **The API is `src/BitBook.Contracts/Protos/sidecar.proto`** (shared with the daemon). Follow its launch rules: read one `Bootstrap` from stdin before listening, require the session token on every call, write only to `staging_dir` and `store_dir`, and keep no access state across restarts. Every change to it raises `API_VERSION` (`src/api.rs`) together with the daemon's `Supervision.ApiVersion`.
- **Seen addresses** (SPEC 1.3 §9.5): the sidecar only reports where a request came from (`seen_at`, the connection's selected direct path) and advertises the external addresses the daemon sets (`SetExternalAddresses`, at most 16); deciding which to trust and advertise stays in C#.
- Every `.rs` and `.toml` file starts with the SPDX header.

## Verification

```bash
./build.sh rust     # fmt --check, clippy -D warnings, tests, build (all --locked)
```

## Child DOX Index

None.
