# BitBook: Execution Plan and Progress

This is the step-by-step plan to BitBook v1.0 (one complete release, no MVP). It follows the build plan in [feasability_analysis.md §14](feasability_analysis.md) and implements [SPEC.md](SPEC.md).

**How to use this file**
- Status marks: `[ ]` not started · `[~]` in progress · `[x]` done · `[-]` dropped (say why) · `[!]` blocked (say on what).
- When a task finishes, tick it, add the date (`— done 2026-09-24`), and add a line to the **Progress log** at the bottom.
- Tasks are ordered. Don't start a stage until its predecessor's **exit criterion** is met, unless the task says it can run in parallel.
- Decisions go in the **Decisions log**. Any spec change goes into SPEC.md first, then here.

**Current focus:** **Stage 4** (applications): 4.1–4.9 are done; next are 4.11–4.12 (accessibility, UI tests), 4.10 (headless node), 4.6a/b (media player) and the plugins (4.13–4.19). Stage 3 is done (2026-11-03): its exit criterion is met ([docs/validation/stage-3-soak.md](docs/validation/stage-3-soak.md)). **SPEC 1.0 is final** (2026-10-31, errata E1–E18), and 1.1 (2026-11-05) adds the shared `ui.theme` setting: every change follows SPEC §17.1 (a minor version for compatible additions, a major one otherwise). Stage 2 is complete except 2.2b and 2.4b (Windows and macOS, with the 5.3 matrix). The infrastructure tests are deferred to before Stage 6.

---

## Software the owner needs to install

Agents don't install software (AGENTS.md, Working agreements). Use **conda where possible**, and Debian 13 apt otherwise. Tick each item when it's installed. Checked against conda-forge on 2026-09-25.

| # | Needed for | Software | How to install | Status |
|---|---|---|---|---|
| 1 | **V2** (prove no traffic reaches n0) | `strace` (records every network send at syscall level, replacing `tcpdump`, which isn't on conda-forge) | `conda create -n bitbook-tools -c conda-forge strace=7.2` | ✅ installed 2026-09-25 |
| 2 | **V13** (media engine: mpv) | `mpv` 0.41 (conda-forge builds it with `-Dlibmpv=true`, so it **ships `libmpv`**) | `conda install -n bitbook-tools -c conda-forge mpv=0.41.0` | ✅ installed 2026-09-25 |
| 3 | **V13** (media engine: VLC) | libVLC (**not on conda-forge**) | Debian 13: `sudo apt install libvlc5 libvlccore9 vlc-plugin-base` | ✅ installed 2026-09-25 |
| 4 | V3 Pi builds (*optional*, or build on the Pi) | arm64 Rust std library (matching rustc **1.97.1**) and a cross linker | `conda install -n rustvenv -c conda-forge rust-std-aarch64-unknown-linux-gnu=1.97.1 gcc_linux-aarch64` | ✅ installed 2026-09-25 |
| 5 | Cross builds (*optional*, CI can do it) | `zig` + `cargo-zigbuild` | `conda install -n bitbook-tools -c conda-forge zig cargo-zigbuild` | ✅ installed 2026-09-25 |
| – | All .NET work | .NET 10 SDK | – | ✅ SDK 10.0.403, installed with apt (`/usr/bin/dotnet`, since 2026-10-30; before: the conda environment `/opt/anaconda3/envs/dotnet`) |
| – | All sidecar work | Rust 1.97.1 | – | ✅ at `/opt/anaconda3/envs/rustvenv/bin` (no `rustup`; targets linux-x64 and linux-arm64) |
| – | Rust gRPC codegen | `protoc` | – | ✅ `/opt/anaconda3/bin/protoc` |
| – | 3.1–3.2 thumbnails and downscaling | `ffmpeg` | – | ✅ `/usr/bin/ffmpeg` |
| – | 5.9 relay Docker recipe (later) | Docker or Podman | Debian 13: `sudo apt install podman` | later |
| – | 5.7 installers (later) | WiX (Windows), Xcode (Mac), `flatpak-builder` (Linux) | per platform | later |

**Not installs, but also needed from the owner:** only infrastructure now, deferred to the end (see below): a VPS with a domain name, a 64-bit Raspberry Pi, and ideally Windows and macOS machines. All approvals (D3, D5, D6, D7) were given on 2026-09-25.

---

## Deferred to the end (owner decision, 2026-09-25)

The owner doesn't have this infrastructure yet, and getting it will take time, so these move to **just before Stage 6** (pre-release testing). **None of them blocks the spec freeze or Stages 1–5**, because they validate deployment and real-world connectivity, not formats.

| Task | Needs | Planned |
|---|---|---|
| S0.5 test `iroh-relay`, and the relay part of S0.6 | a VPS with a domain name | before Stage 6, together with TODO 5.9 (relay recipe) |
| V6 hole punching across real networks | S0.5 plus several real home and mobile networks | before Stage 6 |
| V2 **24-hour run** of `tests/v2_trace.sh 86400` on the release build (V2 passed at 600 s) | only time | before Stage 6 |
| V3 **running** on a Raspberry Pi, Windows and macOS | the hardware or machines (arm64 **cross-building** is done here, see V3) | before Stage 6, together with TODO 5.3 (end-to-end matrix) |
| Windows AppContainer check (V12) | a Windows machine | with TODO 4.14 or 5.3 |
| V13 media spike on Windows (ANGLE) and macOS (OpenGL) | Windows and macOS machines | with TODO 4.6b |

---

## Stage P: Project setup

- [x] P0.1 Feasibility analysis and final approach, in `feasability_analysis.md` — done 2026-09-24
- [x] P0.2 Draft specification, `SPEC.md` draft 0.1 — done 2026-09-24
- [x] P0.3 `CLAUDE.md` and `TODO.md` — done 2026-09-24
- [x] P0.4 `AGENTS.md` as the DOX root (all working rules, working agreements, DOX framework, Child DOX Index). `CLAUDE.md` now only imports it. — done 2026-09-24
- [x] P0.5 Pre-development verification: cross-references, consistency, environment. SPEC draft 0.3 fixes the friend-acceptance gap. — done 2026-09-24
- [x] P1 Decide the license: **GPL-3.0-or-later**. `LICENSE` holds the official GNU text, and the SPDX header convention is in `AGENTS.md`. — done 2026-09-24
- [x] P2 Create the git repository (GitFlow, AGENTS.md → Git workflow). — done 2026-09-24
  - [x] `git init -b main`, `.gitignore` (.NET, Rust, OS files, dev data, key files), and `.gitattributes` (LF everywhere, test vectors byte-exact)
  - [x] the initial commit on `main` (the docs only)
  - [x] `develop` created from `main`. From now on, all work is on `feature/<todo-id>-<slug>` branches from `develop`.
- [!] P3 Hosting and CI. **Waiting on the owner** to create the public repository. Until then, development is local only (AGENTS.md → Git workflow). Once it exists: add the remote, push `main` and `develop`, and enable CI (P7).
- [x] P4 `README.md`: what BitBook is, status ("pre-release, in development"), and links to the analysis, spec, plan and agent rules. — done 2026-09-24
- [x] P5 .NET solution skeleton. — done 2026-09-24
  - `BitBook.slnx` with 12 `src/` projects (analysis §9 layout, including `BitBook.App` and the `BitBook.Desktop` head) and 2 test projects
  - `global.json`: SDK 10.0.302, and **Microsoft.Testing.Platform** as the test runner (needed by xUnit v3 4.x on .NET 10)
  - `Directory.Build.props`:
    - `net10.0`, nullable enabled, warnings as errors, latest language version, `AnalysisLevel` latest-recommended, deterministic builds
    - `GenerateDocumentationFile` and `EnforceCodeStyleInBuild`
    - **package lock files** (locked mode in CI)
  - `Directory.Packages.props`: Avalonia 12.1.3, CommunityToolkit.Mvvm 8.4.2, Microsoft.Extensions.Hosting 10.0.12, System.CommandLine 2.0.12, xunit.v3 4.0.1
  - `nuget.config` limited to nuget.org
  - `.editorconfig`:
    - **no `var`** (IDE0008), file-scoped namespaces, accessibility modifiers, braces and unnecessary usings, all as build errors
    - naming rules (IDE1006): `_camelCase` for instance fields, PascalCase for constants and static readonly fields
  - `tests/Directory.Build.props`: xUnit v3 test projects
  - `BitBook.Architecture.Tests` turn repository rules into tests:
    - SPDX headers on every source file
    - Core and plugin abstractions have no dependencies
    - the shared UI never references a platform head or `Avalonia.Desktop`
    - libraries never reference UI projects or executables
    - every project is listed in the solution
  - Verified: the build has 0 warnings, 10 of 10 tests pass, and `dotnet format --verify-no-changes` is clean. Deliberate `var`, naming and missing-header violations each failed the build or tests, and the probes were removed. `bitbook --version` and `bitbookd` run.
  - `BitBook.Sync.Tests` and `BitBook.Integration.Tests` are created when their first tests exist (Stages 1–2). Empty test projects add nothing.
- [x] P6a The owner installed Rust 1.97.1 in `/opt/anaconda3/envs/rustvenv`. — done 2026-09-24
- [x] P6 Rust workspace `native/bitbook-net`. — done 2026-09-24
  - `Cargo.toml`: edition 2024, `rust-version = "1.97"` (no `rustup`, no `rust-toolchain.toml`), GPL-3.0-or-later
  - **exact pins**, resolved in `Cargo.lock` exactly as pinned: `iroh =1.2.0`, `iroh-blobs =0.103.0`, `iroh-gossip =0.101.0`, `iroh-mainline-address-lookup =0.5.0`, `iroh-mdns-address-lookup =0.5.0`, plus `tokio` 1.53
  - `tonic`/`prost` are deferred to the sidecar API (2.1–2.2), because they aren't needed until there's a `.proto`
  - lints: `unsafe_code = forbid`, `missing_docs`, clippy `all` + `pedantic`. `clippy.toml` lists "BitBook" as a valid doc word, and `rustfmt.toml` sets style edition 2024.
  - `lib.rs` with protocol constants and `main.rs`, which prints the version
  - **Verified:**
    - `cargo build` (1m19s cold), 4 of 4 tests pass, `cargo clippy --all-targets -D warnings` is clean, `cargo fmt --check` is clean, and the binary runs
    - a compile-time test confirms that iroh 1.2.0 has `iroh::endpoint::Builder::empty()` (SPEC §10.1)
- [~] P7 Build and CI:
  - [x] P7a **`./build.sh [all|dotnet|rust]`**, which runs the same checks CI will: .NET locked restore, build (warnings as errors), `dotnet format --verify-no-changes` and tests, then Rust `fmt --check`, `clippy -D warnings`, tests and build (all `--locked`). Telemetry is off, the toolchain paths come from AGENTS.md, and they can be overridden with `DOTNET` and `RUST_BIN`. Verified green, and verified that it fails on a missing toolchain, a bad argument and a formatting violation. — done 2026-09-24
  - [!] P7b CI workflow (waiting on P3, since the syntax depends on the host). It runs `build.sh` on Linux, plus native Windows and macOS jobs, and Rust builds for linux-arm64, macos-x64, macos-arm64 and win-x64. A Windows equivalent of `build.sh` (`build.ps1`) is written with it.
- [x] P8 DOX pass. — done 2026-09-24
  - real commands in `AGENTS.md` (`./build.sh` plus the individual commands)
  - child `AGENTS.md` files for `src/`, `src/BitBook.App/` (the UI rules moved there from the root), `tests/`, `native/bitbook-net/` and `docs/`
  - the Child DOX Index refreshed
  - the build section in the README
  - the **`bitbook-build` skill** (`.claude/skills/bitbook-build/SKILL.md`) with the toolchain gotchas solved in P5–P7
- [x] P9 `docs/adr/`: the template, a README index, and ADR-0001–0008 for the decisions already made. — done 2026-09-24
  1. Iroh, not BitTorrent or Syncthing
  2. Rust sidecar
  3. BitBook's own single-writer sync protocol
  4. friend-run relays and no n0 services
  5. SQLite as a cache
  6. device signing keys, with the identity key signing only the device list
  7. Avalonia, not MAUI, with a mobile-ready UI structure
  8. out-of-process GPL plugins
- [x] P10 **`DESIGN.md`** (GUI design, draft 0.1): Material 3 principles, design tokens (seed `#00696B`, type, shape, spacing, motion), adaptive layout, components, in-app media playback, sync and privacy UX, screens, accessibility, plugin UI. Plus ADR-0011 (Material 3 design system) and ADR-0012 (in-app media playback, engine pending V13). — done 2026-09-24

**Exit criterion:** the license is chosen, `develop` exists, the empty skeleton builds, tests and lints green **locally** with the build script, and `AGENTS.md` has real commands. CI going green follows once P3 unblocks, and doesn't block Stage 0.

---

## Stage 0: Foundation and validation

Goal: prove the risky assumptions in running code, resolve SPEC §17.2, and freeze the spec at `format: 1`.

### Research (can run in parallel with the experiments)
- [x] S0.1 p2panda research: [docs/research/p2panda.md](docs/research/p2panda.md). Header and body separation and pruning match our design. For S0.7: keep the epoch-key ("data encryption") model, wrap keys with HPKE if available, and use a streaming AEAD. — done 2026-09-24
- [x] S0.2 Bailiwick research: [docs/research/bailiwick.md](docs/research/bailiwick.md). **iroh-docs sync is broken for them** (issues #51 and #56), which validates ADR-0003. Their workarounds equal our manifests, gossip and `HEADS_QUERY`. iroh-blobs worked on 0.28/0.35. — done 2026-09-24
- [x] S0.3 SSB research: [docs/research/ssb.md](docs/research/ssb.md). The lessons (fatal forks, append-only growth, second-class blobs, the 7-recipient cap, spam, onboarding) are already addressed by the design. — done 2026-09-24
- [x] S0.4 [THREAT_MODEL.md](THREAT_MODEL.md) draft 0.1: 15 adversaries (A1–A15). **Found:** the pairing code encoding gives 7 digits, not 6; friend requests need a confirmation code; per-friend quotas; a local IPC access-control requirement. These go into S0.8. — done 2026-09-24

### Infrastructure
- [ ] S0.5 Deploy one test `iroh-relay` 1.2.0 (a VPS with a domain and Let's Encrypt). Document the steps as the first draft of `deploy/relay/README.md`.
- [~] S0.6 Prototype `bitbook-net`:
  - [x] endpoint from **`presets::Minimal`** (`Builder::empty()` plus the mandatory TLS provider; `empty()` alone can't bind), with no n0 DNS and no n0 relays, `RelayMode::Custom` or `Disabled`, and optional DHT (relay-only) and mDNS: `src/endpoint.rs`
  - [x] friends-only access at 3 levels: the `after_handshake` hook (`src/access.rs`), and blob connect plus per-hash interception (`src/blob_access.rs`)
  - [x] two or more endpoints connecting by key on localhost, exchanging `bitbook/1` messages and blobs (`tests/access_control.rs`)
  - [!] against a self-hosted `iroh-relay`, **waiting on S0.5** (the owner's VPS and domain)
  — 2026-09-24

### Validation experiments (each produces a short report in `docs/validation/Vn.md`)
- [x] V1 **Access control** — ✅ PASS, [docs/validation/V1.md](docs/validation/V1.md). The `after_handshake` hook resolves SPEC §17.2 item 1, and the 3 levels are proven independent by a mutation test. — done 2026-09-24
  - non-friends and `endpoint_id = None` are rejected by `incoming_filter`, blobs `ConnectMode::Intercept` and `RequestMode::Intercept`
  - per-feed ACLs work through the `connection_id → endpoint` map
  - **unknown endpoints can reach `bitbook/1` only** (SPEC §17.2 item 1)
- [x] V2 **No n0 traffic** — ✅ PASS, [docs/validation/V2.md](docs/validation/V2.md): 600 s under strace, **0 n0 addresses and 0 n0 DNS names**. The positive control (public DHT bootstrap) and a mutation test (an injected n0 query → FAIL) prove the harness works. Harness DNS-decoding bug fixed. ⚠️ New: mDNS announces the endpoint ID to the LAN about every 0.76 s (THREAT_MODEL A4b, D8). The 24-hour run moves to the pre-release checks. — done 2026-09-25
- [~] V3 **Platforms:** the sidecar builds in CI for all targets, and runs on a real Raspberry Pi (arm64) and on Windows, macOS and Linux desktops. **Partial (2026-09-25):** the sidecar and the full-stack example (endpoint, DHT, mDNS) cross-compile locally for `aarch64-unknown-linux-gnu` with the conda cross linker. They need glibc ≥ 2.34 (Raspberry Pi OS Bookworm and Ubuntu 22.04+ qualify), and the recipe is in the `bitbook-build` skill. **The runs on real hardware are deferred to the end** (owner decision). CI for all targets comes with P7.
- [x] V4 **DHT** — ✅ PASS, [docs/validation/V4.md](docs/validation/V4.md): live publish → resolve in 8–9 s, record carries the relay URL only (IP stripped), nothing is published without a relay. ⚠️ **The default bootstrap uses 4 public servers** (D6). — done 2026-09-24. Original plan:
  - inspect a published record: it contains only the relay URL
  - measure lookup time, cold and warm
  - `no_publish` works
- [x] V5 **iroh-blobs soak test** — ✅ PASS at 4 GB, [docs/validation/V5.md](docs/validation/V5.md): fallback between dying providers, 10× resume, **2× SIGKILL recovered byte-exact**, 128 parts from 3 providers. — done 2026-09-24. Original plan:
  - a 4 GB raw blob interrupted and resumed at least 10 times, with fallback between 3 providers
  - a 4 GB hash sequence of 32 MiB parts fetched from 3 providers with `SplitStrategy::Split` + `Shuffled`
  - verify progress events, final hashes, and memory and disk use
  - repeat with the machine killed mid-write (durability)
  - (SPEC §17.2 item 3)
- [ ] V6 **Hole punching:** measure the direct-connection success rate through the friend relay across at least 5 real network pairs (home–home, home–mobile, mobile–mobile, corporate), and record what works with no relay.
- [x] V7 **In-place storage** — ✅ PASS, [docs/validation/V7.md](docs/validation/V7.md): `TryReference` keeps only a 0.39% outboard, move-export has no copy, tampering is detected. Parts still need a copy during the seeding window. — done 2026-09-24
- [x] V8 **Gossip scale** — ✅ PASS as a fast path, [docs/validation/V8.md](docs/validation/V8.md): 150 peers, median about 1.5 ms, about 4 MiB per peer. **Best effort** (12 of 15 runs 100%, 1 run 78.5%), so periodic `HEADS_QUERY` anti-entropy becomes a requirement (S0.8). — done 2026-09-24
- [x] V9 **Keys** — ✅ PASS, [docs/validation/V9.md](docs/validation/V9.md). The sidecar holds only the endpoint key, and signing stays in C# (SPEC §17.2 item 5). — done 2026-09-24
- [x] V10 **Libraries** — ✅ PASS, [docs/validation/V10.md](docs/validation/V10.md): NSec + Geralt + Blake3 cover everything (verified by a spike and official BLAKE3 vectors). bech32m, BIP39 and JCS are implemented in-house with official vectors. Key wrapping uses **HPKE (RFC 9180)**. — done 2026-09-24. Original plan:
  - NSec: Ed25519, X25519, Argon2id, XChaCha20-Poly1305
  - a BLAKE3 package
  - sealed box (`crypto_box_seal` isn't in NSec, so choose a libsodium binding or build it from X25519 + XChaCha)
  - bech32m and BIP39 libraries
  - RFC 8785 JCS
  - Record the choices (SPEC §17.2 item 4).
- [x] V11 **Machine binding** — ✅ PASS, [docs/validation/V11.md](docs/validation/V11.md): the binding becomes `BLAKE3(os_machine_id ‖ installation_id)` with the installation ID stored in the OS profile (catches copies to another user or a container). The prompt never locks anyone out. — done 2026-09-24. Original plan: confirm that a stable machine ID can be read on Windows, macOS and Linux (and note the options for a future Android). Check that the move-vs-copy prompt can't lock out a legitimate move, for example after an OS reinstall (SPEC §3.7, §17.2 item 10).

### Decisions and spec freeze
- [x] V12 **Plugin sandboxing** — [docs/validation/V12.md](docs/validation/V12.md): ✅ **Linux proven** (bwrap blocks folder and network, with controls), 🟡 Windows feasible (AppContainer), ⚠️ macOS uncertain (owner decision in D3). — done 2026-09-24. Original plan: can a plugin process be restricted at OS level (Linux bubblewrap or Flatpak, Windows AppContainer, macOS App Sandbox) so it can't read the BitBook folder or open its own network connections? Report what's feasible per OS, and the effort (analysis §9.1).
- [x] D1 **Keep iroh-blobs 0.103** (ADR-0009). The V5 soak suite (`./build.sh soak`) is the regression gate for every upgrade. — done 2026-09-24
- [x] D6 **Approved by the owner** 2026-09-25: `n0-mainline =0.6.0` as a direct dependency (added with TODO 2.2). Original request: approve `n0-mainline =0.6.0` (MIT/Apache-2.0, already an indirect dependency) as a direct dependency, so friends' nodes can bootstrap the DHT, with the public bootstrap servers as an optional fallback (V4).
- [x] D7 **Approved by the owner** 2026-09-25: Material.Icons.Avalonia 3.0.2 (runtime, icons), and MaterialColorUtilities 0.3.0 (design-time only). Original request: Material.Icons.Avalonia 3.0.2 (MIT, runtime, icons), and MaterialColorUtilities 0.3.0 (Apache-2.0, **design-time only**, to regenerate colour tokens) (V14).
- [x] D5 **Approved by the owner** 2026-09-25: NSec.Cryptography 26.4.0, Geralt 4.4.0 and Blake3 3.0.2 (added when Stage 1 uses them). Original request: NSec.Cryptography 26.4.0 (MIT), Geralt 4.4.0 (MIT) and Blake3 3.0.2 (BSD-2-Clause), needed from Stage 1 (V10).
- [x] D2 Plugin SDK license: **GPL-3.0-or-later**, so every plugin must be GPL. The manifest has a required `license` field (analysis §9.1). — done 2026-09-24
- [x] V13 **Media engine** — ✅ [docs/validation/V13.md](docs/validation/V13.md): both engines play in-app with our controls over the video. **libmpv recommended**: it renders on the GPU into Avalonia's surface, and uses about half of LibVLC 3's CPU (35% vs 61% at 1080p30, 102% vs 269% at 4K60 with `profile=fast`) and less memory. LibVLC 3's frame callbacks force software decoding plus CPU copies. Zero-copy hwdec is untested (conda's libmpv has no EGL). Pitfalls are in the `bitbook-media` skill. — done 2026-09-25. Original plan:
  - build a minimal Avalonia 12 video and audio player with **libmpv** (render API into our surface) and with **LibVLC** (frame callbacks)
  - measure Material-control overlays on the video, GPU and CPU use and smoothness at 1080p and 4K, A/V sync, memory, and startup time
  - evaluate packaging for Windows, macOS, Linux and Android, the binding maintenance burden, and licenses
- [x] V14 **Theme** — [docs/validation/V14.md](docs/validation/V14.md): ✅ colours pass WCAG AA (26/26) and high contrast passes AAA. ❌ Material.Avalonia is Material 2, so we build a **custom Material 3 theme** (ADR-0013). Tokens are in [docs/design/color-tokens.md](docs/design/color-tokens.md). — done 2026-09-24. Original plan:
  - does Material.Avalonia 3.20 on Avalonia 12 reach Material 3 fidelity, and can our generated colour roles drive it?
  - generate the light, dark and high-contrast schemes from `#00696B` with MaterialColorUtilities, and check WCAG AA contrast
  - Report in `docs/validation/V14.md`. If it falls short, the fallback is our tokens on a custom theme (ADR-0011).
- [x] D8 **mDNS default** (the owner delegated the choice, 2026-09-25): `network.mdns = "trusted"`, meaning **browse on every network, and announce only on networks the user marked as trusted** (a hashed gateway MAC), with `"always"` and `"off"` as alternatives. Invites and pairing carry addresses, so face-to-face flows don't need mDNS. SPEC §10.1 and §15, THREAT_MODEL A4b, DESIGN onboarding and settings. The cadence (τ = 0.7 s, hard-coded in `iroh-mdns-address-lookup` 0.5.0) stays for now. — done 2026-09-25
- [x] D4 **Media engine: libmpv** (owner confirmed 2026-09-25, following V13). ADR-0012 Accepted. — done 2026-09-25
- [x] D12 **gRPC libraries: approved by the owner** 2026-10-07 (TODO 2.2–2.4): Rust `tonic =0.14.6`, `tonic-prost =0.14.6`, `prost =0.14.4` and the build-time `tonic-prost-build =0.14.6` (MIT/Apache-2.0; `h2`, `hyper` and `tower` are already in the tree through iroh); C# `Grpc.AspNetCore` 2.84.0 (daemon server), `Grpc.Net.Client` 2.84.0 (sidecar and CLI clients), `Google.Protobuf` 3.36.2 and the build-time `Grpc.Tools` 2.84.0 (Apache-2.0 and BSD-3-Clause). Code generation uses the installed `protoc` 29.3 for Rust and Grpc.Tools' bundled one for C#. Their own dependency trees come along (for tonic: `axum` as its server router, and build-time `prost-build`, `petgraph` and others; all MIT or Apache-2.0). Already-present crates (`blake3`, `bytes`, `tokio-stream`, and the D6 `n0-mainline`) became direct dependencies at their exact locked versions, so no new code ships. — done 2026-10-07
- [x] D3 **Plugin API design**: [docs/design/plugin-api.md](docs/design/plugin-api.md), ADR-0010 Accepted. **macOS: unsandboxed, with a clear warning and an extra confirmation** (owner decision). — done 2026-09-25. Original scope:
  - `plugin.proto` (versioned `bitbook.plugin.v1`)
  - the `plugin.toml` manifest format
  - the permission scopes
  - the declarative UI contribution schema
  - package format and author signing
  - Informed by V12. ADR-0010.
- [x] S0.7 Per-audience encryption finalized in **SPEC §12** (draft 0.4): HPKE (RFC 9180) to per-device **KEM keys** (new, SPEC §3.3), `secretstream` blobs, and storage nodes holding only **encrypted mirror feeds**. — done 2026-09-24
- [x] S0.8 SPEC §17.2 items 1–6 and 8–11 resolved (draft 0.4). THREAT_MODEL §6 items 1–5 resolved. **Still open:** item 7 (the V2 network capture) and threat item 6 (onboarding copy, TODO 4.4). — done 2026-09-24. Original scope: resolve the remaining SPEC §17.2 items **and THREAT_MODEL.md §6 items 1–6** (pairing-code encoding, friend confirmation code, per-friend quotas, local IPC access control, identity-key transfer, full-disk-encryption guidance):
  - 6: merge tie-break
  - 8: limits
  - 9: review pairing and identity-key transfer against the threat model
  - 11: self-feed merge rules and compaction acknowledgement
- [x] S0.9 **Test vectors** — [docs/test-vectors/v1/](docs/test-vectors/v1/) (SPEC §17.3): 30 files from test-only seeds. They cover keys and bech32m (valid and invalid), BIP39, ULID, base64url, timestamps, every `derive_key` context (feed and topic IDs, pair and friend codes including zero padding, machine binding, key wraps, HPKE `info`), a hash sequence, JCS, 18 exact-byte signed documents (device lists, audience, presence, self event, records, three chains with heads), and 7 documents that MUST be rejected. They come from an independent Rust generator (`docs/test-vectors/generator`) that checks itself against RFC 8032, RFC 7748, BLAKE3, BIP-350 and BIP39, plus an OpenSSL cross-check (14 key pairs, 17 signatures). `./build.sh` fails if they drift. SPEC clarified: the bech32m rule, raw-byte inputs, canonical storage of signed JSON, the integer range, `last_snapshot: null`. — done 2026-09-25
- [~] S0.12 **Pre-freeze spec review fixes (SPEC draft 0.5)**: all items fixed in SPEC draft 0.5, the test vectors regenerated (42 files, 12 invalid cases, OpenSSL cross-check of 23 signatures) and THREAT_MODEL 0.3 updated. **A confirming re-review of draft 0.5 is pending.** An independent full read of SPEC 0.4 against the test vectors (2026-09-25) found these problems. S0.10 waits for all of them. Findings 1, 3, 5, 13 and 16 were re-checked against the text.
  - **Security:**
    - [x] 1. Role `storage` (own or a friend's) must get only mirror-feed data. §11.2 currently serves any blob to any own device.
    - [x] 2. Which roles may sign what: only `full` signs batches, heads, records, `audience.json` and epoch keys. Also define how a `node` device's presence gets into the feed.
    - [x] 3. Presence binding: `signer`, `endpoint` and the path must be the same `devices.json` entry of `owner`. The duplicate check applies to one's own identity only. Reject a `devices.json` that lists a key already bound to another identity. Otherwise a malicious friend can stop a victim's device.
    - [x] 4. Signature malleability: strict Ed25519 (S < L, no small-order points), reject non-zero base64url padding bits, and define a fork by payload, not by bytes.
    - [x] 5. §8.4 and §6.7: a batch's or head's `feed` and `owner` must equal the feed being synced, and a post's `audience` must equal its feed name. That stops `aud-*` content from leaking through mesh.
    - [x] 6. Gossip: never accept or forward a topic neighbour whose identity may not read the feed.
    - [x] 7. Removals: tombstone removed content paths, apply ops in list order, and define the merge order for paths without a ULID.
    - [x] 8. Revocation: a feed missing from `last_seq` means no batches are valid. Define dropping vs revoking, state documents and heads signed by revoked keys, and records carried in snapshots.
    - [x] 9. YAML subset: YAML 1.2 JSON schema, reject duplicate keys, single-line scalars only, and the exact `sig:` line form.
    - [x] 10. Comment verification: `authors/<id>.json` must bind to the file name and the `author`, plus which `devices.json` wins, and edits, deletes and un-reactions by the commenter.
    - [x] 11. A stale device must not re-add a removed friend: `audience.json` records the self-event ULID it was folded from.
  - **Contradictions:**
    - [x] 12. Tie-break for `devices.json` (no `signer`, several identity-holding devices) and `profile.md`.
    - [x] 13. Snapshots exceed the batch limits (4096 ops, 1 MiB): multi-batch snapshots or a snapshot manifest blob.
    - [x] 14. Chats: the recipient's own devices may serve the friend's outbox to each other (§7.4 vs §11.3).
    - [x] 15. `setting.set` values vs the array-valued `network.relays`.
    - [x] 16. Make the raw/hash-sequence threshold (256 MiB) and the part size (32 MiB) format constants, not settings. Label the 64 MiB hash-sequence vector "construction only".
    - [x] 17. Layout: the self feed's `devices.json`, `keys/<epoch>.json`, where mirror feeds live, and `head.audience` for self and mirror feeds.
  - **Missing definitions:**
    - [x] 18. `bitbook/1` messages: the `type` discriminator, every response body, how signed documents are embedded, `identity_key` encoding, `HEADS` per chain, and a `DEVICE_PAIR.role` mismatch.
    - [x] 19. How friends learn about feeds added later (`aud-*`).
    - [x] 20. Friend handshake: the invitee's `relay` and `addrs` in `FRIEND_REQUEST`, answers from the inviter's other devices, and `FRIEND_REJECT` binding.
    - [x] 21. Define `state.json` fully. Move `self_upto` out of the friend-visible presence, because it reveals the timing of private actions.
    - [x] 22. §17.3 "byte for byte": either define canonical record and batch serialization (front-matter order and quoting, op order, omitted fields), or limit the requirement to verification and hash reproduction.
  - **Lower severity:**
    - [x] §12.3 chunking of empty and exact-multiple plaintexts, and the mirror index encoding.
    - [x] Register every label in §2.3: `bitbook/v1/epoch-key` (HPKE info), the AD strings, and `bitbook/v1/lan`.
    - [x] Key files: the fields for `kdf.alg` `none` and `identity`, fully pinned Argon2 parameters, and consistent `unlock.mode` and `kdf.alg` names.
    - [x] Paths: case-insensitive collisions, Windows reserved names, a kind↔path mapping, protect `.manifest/`, and declare media immutable.
    - [x] Examples: full ULIDs in §6.8 and §8.1, and an example attachment within §14's limit.
- [x] S0.13 **Multi-writer shared state**: the owner chose a **primary device** (2026-09-25). SPEC §3.2.1: only the primary signs `audience.json`, epoch keys and `state.json`, other devices request changes through self events, and removals apply locally at once. The merged-document model was dropped. In the same pass:
  - revocation is checked by chain `origin`, not by clocks
  - device claims stop others listing your device keys
  - self-event ULIDs are monotonic
  - pruning uses version vectors (`held`)

  Vectors: 47 files, 17 invalid, 10 device claims verified by OpenSSL. — done 2026-09-25
- [x] S0.10 **SPEC frozen as 1.0-rc1** (owner decision): a release candidate. Formats are fixed, and implementation-found defects become errata (SPEC §17.4) with test vectors. The final 1.0 comes after TODO 2.18. — done 2026-09-25. Original plan: freeze as 1.0, with later changes needing a version bump.
- [x] S0.11 Effort re-estimated: **14–22 months solo, or 8–11 months for a team of 2–3** (about +1–2 months: theme and sandboxing added, transfer contingency removed). Analysis §14. — done 2026-09-24

**Exit criterion:** V1–V10 all pass or are resolved, D1 is decided, SPEC 1.0-rc1 is frozen with test vectors (the final 1.0 comes after 2.18), and the threat model draft exists.

---

## Stage 1: Core (C#)

- [x] 1.1 `BitBook.Core.Encodings`: `Key32`, bech32m with typed keys (`IdentityKey` `bb`, `SigningKey` `bbs`, `EndpointKey` `bbe`, `KemKey` `bbk`), strict base64url, `HashValue`, `SignatureValue`, canonical `Ulid`, `Rfc3339`. Tested against `encodings.json` and `keys.json`, valid and invalid cases. — done 2026-09-25
- [x] 1.2 `BitBook.Core.Crypto`: `DomainTags` (every tag and context, and signing or deriving refuses unregistered ones), `SigningInput`, `Hashing` (BLAKE3 and derive_key), `Ed25519KeyPair` and strict `Ed25519Verifier` (libsodium), `X25519`, `ConfirmationCode`, `PassphraseKdf` (Argon2id pinned) and `XChaCha20Poly1305`. Every key, all 20 derive cases, the codes, every document signature and both strict-signature traps match the vectors, plus the RFC 8032, RFC 7748 and IETF XChaCha vectors. Found erratum **E1** (a missing `readers.json` tag). HPKE and `secretstream` come with TODO 5.1. — done 2026-09-25
- [x] 1.3 `BitBook.Core.Formats`: an immutable `JsonValue` model, `StrictJson` (integers only, no duplicates, depth limit), `Jcs`, `SignedJson` (canonical storage enforced), `FrontMatter` (the exact YAML subset; the writer also quotes what YAML 1.1 and core-schema libraries misread) and `SignedRecord`. Every JSON document verifies and is canonical, every record verifies and **re-serializes byte for byte through the C# writer**, every invalid file is rejected for its stated reason (the claim case follows with 1.5), and 8,000 randomized mutations never crash either parser. — done 2026-09-25
- [x] 1.4 `BitBook.Core.Keys`: `RecoveryPhrase` (with the word list's hash checked at load), `MachineBinding` (OS machine ID per platform, installation-ID file), `KeyFiles` (identity key; device key under `argon2id`, `identity`, `keyring` or `none`; header read without unlocking; `WithMachine` for moves) and `DeviceSecrets` (zeroed on dispose). The key-file vectors come from **argon2-cffi and PyNaCl** instead of the Rust generator (no new crates). **They caught a real bug: NSec's string overload hashes passphrases as UTF-16.** Fixed to UTF-8. Erratum **E2**: NFC passphrases and the installation-ID file format. 90 Core tests. — done 2026-09-25
- [x] 1.5 `BitBook.Core.Devices`: `DeviceList` (identity signature, both device claims per entry, key uniqueness in the list, primary and `former_primaries` rules, fail-closed `IsChainSeqValid`), `DeviceListRules` (successor checks: nothing dropped or re-keyed, revocations only tighten, append-only primaries; the payload-hash tie-break; the signer's tightest merge) and `DeviceKeyRegistry` (cross-identity uniqueness). All device vectors and their invalid cases pass, including the copied foreign device. 104 Core tests. — done 2026-09-25
- [x] 1.6 `BitBook.Core.Records`: typed records for every kind, plus `UnknownRecord` (kept, only under `x/<kind>/`), `Attachment` and `RecordTarget`. `RecordReader` checks structure and the §16 limits (body, bio, name, reaction, attachment count, raw vs hashseq rules). `RecordValidator` checks the kind↔path and `YYYY/MM` rules, the feed context (author = owner, `audience` = feed, chat in `chat-<to>`, copied comments and their edits and deletes) and the attachment media folders. `RecordWriter` writes every kind, and `Limits` holds the format-1 constants. 116 Core tests. — done 2026-09-25
- [x] 1.7 `BitBook.Core.State`: `SignedState` (device-signed, verified), `AudienceDocument` (sorted members, self and chat rules, `topic_key`), `PresenceDocument` and `ProgressDocument` (device binding), `SelfStateDocument` (`held` and events with their origins), `EpochKeysDocument` and `ReadersDocument`. `StateRules`: single-writer compare (`seq`, then signer, then fork), shared-state selection from the current or most recent former primary per path, and device binding. The vectors and invalid cases pass, including a real primary handover. 129 Core tests. — done 2026-09-25
- [x] 1.7a **Self feed** (`BitBook.Core.SelfFeed`, SPEC §7.5): `SelfEvent` (every event type's data checked, unknown ones kept, embedded-event verification), `SelfFold` (last-writer-wins per merge key over one total order, the audience-membership rule with virtual adds and removes, the maximum read marker, far-future events held back) and `Compact` for `state.json`, plus `FriendsView` (canonical `.local/friends.json`). **Property tests:** 200 rounds of order and duplicate independence, and 300 rounds of "compact, then later events (including earlier ULIDs from offline devices) = fold everything". Two compaction traps were found in design and pinned by tests that mutation testing proved necessary: a block covers audiences created later, and an older accept still adds its audiences. 139 Core tests. — done 2026-09-25
- [x] 1.8 `BitBook.Core.Layout`: `FeedName` (strict names for main, self, `aud-*`, `chat-<id>` and `mirror-<feed>-<epoch>`, plus feed IDs), `FeedPaths` (path syntax, the full kind↔path↔feed table, file-name sanitizing, media paths, case-insensitive uniqueness key, `YYYY/MM`), `FileNames` and `FolderLayout` (own, peer and chat in/out folders; nothing can escape the root). Every op in the vector batches passes. Erratum **E3**: `c/<hex>` instead of a colon-bearing hash in a path. 171 Core tests. — done 2026-09-25
- [x] 1.9 `BitBook.Core.Manifests`: `Batch` (strict parse, sign, feed binding, payload hash), `Head`, `SnapshotManifest` (canonical, sorted, unique, disjoint), `ChainState` (links batches in any order through either neighbour, may start at a snapshot, reports duplicates, gaps and forks by payload, checks heads) and `BatchRules` (owner's device, fail-closed revocation, role rights for ops and snapshot files, primary-only mirror feeds). Every vector batch, head and the manifest re-sign byte for byte, and both invalid batches are caught. Eight mutations of the rules each fail a test. Quarantine reasons are returned; the daemon writes them. Erratum **E4**. 183 Core tests. — done 2026-09-25
- [x] 1.10 `BitBook.Core.Feeds`: `FeedMerge` (the order-independent union of chains and snapshots: content set, permanent tombstones, state removals by `seq`, conflicts for two versions or an ASCII-case clash, revocation per origin, and `ToSnapshot`), `StateResolver` (single writer, identity-signed and shared rules; forks dropped so the best remaining version stays; removed versions skipped) and `FeedRecords` (latest edit by ULID, deletes, un-reacting, comments and reactions by target, pending edits and deletes, duplicate IDs withheld). The vector main feed merges into its own snapshot byte for byte. 200 rounds of random chains merge the same in any order and survive a snapshot. 11 mutations each fail a test. Removals now carry `seq` exactly for state paths. Erratum **E5**. 197 Core tests. — done 2026-09-25
- [x] 1.11 `BitBook.Core.Settings` on **Tomlyn 2.10.1** (D10): `BitBookSettings` (every default; no relay by default, invariant 7) and `SettingsFile` (strict parse over Tomlyn's syntax tree with 1-based line numbers, ranges and types per key, unknown keys kept as warnings, `ApplyShared` for `setting.set` values, and `WriteShared`, which rewrites only the shared values and keeps comments and layout). The SPEC example and `DefaultText` both parse. Five mutations each fail a test. Erratum **E6**. 221 Core tests. — done 2026-09-25
- [x] 1.12 `BitBook.Index` on **Microsoft.Data.Sqlite 10.0.12** (D9): one `records` table (posts, chats, comments, reactions) with FTS5 external content kept by triggers, plus attachments with media state, deletions, profiles, friends, read markers, chains and files. `SqliteIndex` (one writer connection, read-only readers in parallel under WAL, whole-feed replacement in one transaction, rebuild on another schema version or a failed quick check), queries for the timeline (ULID paging, counts), comments, reactions, chats, search (plain words only), unread and friends, and `FolderReconciler` (scan without `.manifest/` or symlinks, then added, removed and changed files). A comment in two feeds shows once, with its latest edit, and a delete in any feed hides it. Seven mutations each fail a test. 9 Index tests, 238 in all. — done 2026-09-25
- [x] 1.13 **Chain properties** (`ChainPropertyTests`): random chains link completely in any arrival order with retries, pruned chains start at their snapshot and backfill later (a forged backfill is a fork), an injected fork is always reported and never held beside the original, and garbage (another signer, another feed, a random prev) never breaks the chain. The linking invariant is checked after every offer. **Structure-aware fuzzing** (`StructuredFuzzTests`): documents and records are mutated as trees with values harvested from every vector, **re-signed with the vector keys** so they get past the signature, and fed to every typed parser and the rules behind them (3,000 rounds each, with a floor on how many get accepted); plus snapshot manifests, `bitbook.toml` text (what parses writes back stably), and 20,000 random names and paths that never escape the folder. No crash found. Mutations of the chain rules each fail a property test. 247 tests in all. — done 2026-09-25
- [x] 1.14 **Rebuild from the folder**: `FeedLoader` (Core) reads a feed directory and verifies everything again: batch file names, every chain (with gap retries, so pruned chains start at their snapshot), snapshot manifests, heads (including one ahead of the verified chain), role rights, revocation by origin (copied comments through the verified `authors/` lists), every file's size and **streamed** BLAKE3 (in parallel), and every record's validation and signature by a `full` device of its author. Stray, tampered, missing, symlinked and misnamed files are reported, never trusted. `FeedSnapshot.From` feeds the index, which now recreates `.local/`. **An index deleted from a vector folder rebuilds to identical content**, and reconciliation finds the strays. Coverage with **coverlet.MTP 10.0.1** (D11) is a `build.sh` gate: **Core line coverage 92.6%** (minimum 90%). 259 tests in all. — done 2026-09-25

**Exit criterion:** every format round-trips and verifies against the test vectors, the index rebuilds from a folder, and there's 90%+ line coverage on Core. ✅ **Met 2026-09-25:** vectors re-sign byte for byte, `RebuildFromFolderTests` rebuilds a deleted index to identical content, and Core line coverage is 92.6% (a `build.sh` gate).

---

## Stage 2: Networking and sync

- [x] 2.1 `src/BitBook.Contracts/Protos/sidecar.proto` (`bitbook.sidecar.v1`): lifecycle and version handshake, peers and feed-grouped blob access, address hints, relays, mDNS modes, `bitbook/1` request and a bidirectional `Serve` stream, blobs (add by reference, chunked, fetch to staging with progress, fetch small bytes, drop), gossip, and one event stream. Launch: a stdin `Bootstrap` carries a session token and the endpoint key, and every call needs the token. The sidecar holds no access state across restarts (fail closed). Validated with `protoc` 29.3; code generation comes with 2.2 and 2.3 (needs D12). — done 2026-10-07
- [x] 2.2 `bitbook-net` production sidecar (ADR-0014): `serve --socket`, stdin `Bootstrap` and exit on end of file, the session-token interceptor, a 0700/0600 socket, the friends-only hook with per-peer connection tracking (unfriending closes open connections), `bitbook/1` framing with peers' many streams and strangers' one rate-limited message, feed-grouped blob ACLs, `AddFile` by reference, `AddChunked` (32 MiB parts, whole-file hash), `Fetch` (raw blobs placed as new files inside the folder, hash sequences reassembled in staging, progress, size limits), `FetchBytes`, `Drop` with tags and store GC, gossip join, leave, broadcast and events, relays changed at runtime, the DHT with friends' bootstrap (D6), mDNS modes switched on network change, and a bounded clean shutdown. **Tests:** 28 unit tests, 5 end-to-end tests over real sockets, 2 tests of the launched binary, and a GC test proving a referenced folder file survives. 10 security mutations each fail a test. **`v2_trace.sh` rerun against the production node:** no n0 traffic, and no mDNS announcement on an untrusted network (its control run sees them) (docs/validation/V2.md). — done 2026-10-20
- [ ] 2.2b **Sidecar on Windows and macOS** (can't be built or tested on the Linux dev machine; with the 5.3 matrix): the Windows named-pipe server (`--pipe`, ACL for the current user only, the same token rule), and the default gateway's MAC on macOS and Windows for the LAN fingerprint. Until then those networks count as untrusted, so mDNS browses but never announces there (fail closed).
- [x] 2.3 `BitBook.Net` (`src/BitBook.Net/AGENTS.md`): `INetworkTransport` in Core types only (`NetworkException` kinds instead of gRPC codes), the generated sidecar client in `BitBook.Contracts` (D12), `ProcessSidecarLauncher` (0700 runtime directory, stdin bootstrap with zeroed key bytes, token interceptor over the Unix socket), and `SidecarTransport` with the **supervisor**: version handshake (a mismatch stops for good), health checks, restart with doubling jittered backoff, and **replay of the wanted state** into every new sidecar (`NetworkRestarted`, `NetworkFailed`). Plus `InMemoryNetwork`/`InMemoryTransport` with gossip loss and offline devices. **The same contract tests run against the real sidecar and the fake** (they caught the fake missing gossip connections). Supervisor tests use a scripted fake gRPC endpoint; a real-binary test kills the sidecar and fetches a granted photo after the restart. **That test found a durability bug in the sidecar:** a blob added just before a crash was lost, because the store batches its writes; `keep` now commits (`sync_db`) before reporting success. Seven mutations each fail a test. 16 Net tests. — done 2026-10-20
- [x] 2.4 `BitBook.Daemon` (`src/BitBook.Daemon/AGENTS.md`): `daemon.proto` v1 (`GetStatus`, `Init`, `Unlock`, `Lock`, `Shutdown`, `WatchEvents`; completed in 4.1) served by Kestrel gRPC (Grpc.AspNetCore, D12) on the folder's private Unix socket (`DaemonEndpoint`: `<runtime>/d-<hash>/api.sock`, 0700/0600). `FolderLock` (one daemon per folder, released last), `KeyStore` (new identity with recovery phrase, never overwriting; unlock with machine-binding check), and the `DaemonCore` state machine (no identity, locked, starting, running, moved or copied, failed) with events. An invalid `bitbook.toml` keeps the network off (erratum **E7**). Tests run the real host on its socket, with the in-memory network and once with the real sidecar (unlock starts it, lock stops it). **The new shared contract test found a real-transport bug:** a disposed `SidecarTransport` failed with `ObjectDisposedException` and a second dispose crashed; both fixed. 9 daemon tests. — done 2026-10-21
- [ ] 2.4b **Daemon on Windows** (with 2.2b and the 5.3 matrix): the API on a named pipe whose ACL grants only the current user, and the runtime directory.
- [x] 2.5 Invites (SPEC §9.2): `BitBook.Core.Invites.Invite` (create with a random 16-byte token, strict URI parse, canonical JSON; the URI is the QR payload, drawn by the GUI in 4.x) and the daemon's `InviteStore` (`.local/invites.json`, 0600, atomic replace: single-use tokens, expiry, revoke, kept across restarts, a damaged file set aside). `daemon.proto` gains `CreateInvite` (needs `RUNNING`: it carries this device's endpoint, its direct addresses and a relay), `ListInvites` and `RevokeInvite`. **Erratum E8:** the invite's field rules (sizes, counts, `ip:port`, https relay, unknown fields ignored, URIs over 4096 characters may be refused), with a valid and 12 invalid vectors. **The shared contract tests now require `ip:port` direct addresses**; the fake had returned `memory:` ones. 6 Core, 3 store and 1 API test. — done 2026-10-21
- [x] 2.6 Friend flow (SPEC §9.3): `BitBook.Core.Messages` (the `bitbook/1` envelope, error codes, the stranger-allowed list, and `FRIEND_REQUEST`/`ACCEPT`/`ACK`/`REJECT`, verifying the embedded `devices.json` and profile) and the friend code helper. In the daemon: `FeedWriter` (the folder's single writer: files, batch, head, crash-safe, never replacing content), **Init now publishes the first batches** (`devices.json`, `main` and `self` audiences, the profile) before writing the keys, `SelfFeedLog` (verified load, monotonic ULIDs, `friends.json`), `ContactStore` (`.local/contacts/`), and `FriendService`: requests from scanned invites, pending approvals with the code, accept with retried delivery, reject, mutual removal, block and unblock, the primary's audience reconciliation (a removal rotates the topic key and epoch), and peers and relays following the friend list. API: `SetProfile`, `SendFriendRequest`, `ListFriends`, `AcceptFriend`, `RejectFriend`, `RemoveFriend`, `BlockIdentity`, `UnblockIdentity`, and `FriendChange` events. **Found and fixed:** friends' feeds were placed at `peers/` instead of `feeds/peers/` (SPEC §4.1). New `BitBook.Integration.Tests`: daemons on one in-memory network become friends, and their folders load back through `FeedLoader` cleanly. 7 security mutations (sender binding on request, accept and reject, the stranger filter, single-use tokens, blocking, topic rotation) each fail a test. 30 Core, 16 daemon and integration tests added (344 .NET tests). — done 2026-10-21
- [x] 2.7 Publishing pipeline: create a record → sign it → add blobs → batch → head → `HEAD_ANNOUNCE` gossip. `CreatePost` (main or an own `aud-*`; Markdown up to 64 KiB; up to 32 attachments, copied into `media/YYYY/MM/<ULID>/` while hashed, raw up to 256 MiB and hash sequences above, same names numbered, MIME from the extension). `FeedWriter` takes staged files and tells observers of every batch; `Publisher` adds each new file and the batch to the blob store under its feed, follows topic-key changes, and announces every own batch (posts, friend events, audiences); at unlock it joins own topics and seeds own feeds in the background. Core: `BlobHasher` (one pass for `file_hash` and the sequence hash, against the `hash_sequence` vector), `GossipTopic.Id` (against the topic vectors) and `HEAD_ANNOUNCE`. **Found and fixed:** `FeedLoader` compared a hash-sequence file's BLAKE3 with the op's sequence hash, so every file over 256 MiB would have been refused. 6 mutations (file blobs, feed grant, announcement, topic move, seeding, the loader fix) each fail a test. Thumbnails stay with 3.1, the index of own posts with 2.9. — done 2026-10-21
- [x] 2.8 File watcher: manual edits in own feeds become edit or delete intents, and changes in received feeds become local purges (SPEC §4.2). `FolderWatcher`: file-system events after a quiet period, plus a full verifying check at unlock and every 10 minutes. Own `main`/`aud-*`: edited records become `edit`s with the signed original put back, deleted records `delete`s (media to `.local/trash/`), deleted or changed attachments edits of their post, an edited profile the next version; everything else is put back from `.local/originals/` with the changed copy in quarantine. Friends' feeds: local purges in `.local/purged.json`. `FeedWriter` gains removals (to trash), restore and the originals cache. Also enforced the author-side attachment limit (`media.max_attachment_mb`, SPEC §14), missed in 2.7. **A stress run found a real race:** a file deleted while another change was being handled was missed for good; the feed is now checked again in full after every action (6 of 6 runs green, from 2 failures in 5). 6 mutations each fail a test. — done 2026-10-21
- [x] 2.9 Fetch pipeline: gossip or `HEADS_QUERY` → batches → verification → blobs by policy → write to the folder → index → events. Plus **periodic anti-entropy**: `HEADS_QUERY` to a few friends every 5 minutes (with jitter) and on every reconnect, because gossip is best effort (V8). `FeedSync`: missing batches fetched backwards along `prev` and verified forwards (head binding, chain, forks, role rights), files by media policy (records and state always, media up to `auto_download_mb`, more for `aud-close`), records and state documents checked before they're stored, hash sequences reassembled and checked in staging, the owner's removals followed, local purges never fetched. `SyncService`: answers `HEADS_QUERY` with only the feeds the asker may read, asks friends right after friendship, on connect, after a network restart and every 5 min ± 60 s, follows friends' topics. `FeedIndexer` keeps `.local/index.db` current (own feeds on publish, friends' after sync), `Timeline` and `SyncNow` in the API, `FeedUpdated` events. `RequestRouter` routes `bitbook/1` messages to the services. `DaemonTimings` in one place. **Found and fixed:** received files were first written into the own feed (a wrong folder owner; caught by the tests, now refused outright); the 2.8 watcher would have purged a friend's media that simply wasn't downloaded yet (now only files the index saw count), and could act on a half-written batch (`FeedWriter.Version`). 7 mutations each fail a test, 5 of 5 stress runs green. Snapshot catch-up comes with author snapshots (3.6), comment authors' lists with 2.14, mesh with 2.12. — done 2026-10-21
- [x] 2.10 Access control: audiences drive the sidecar ACLs, and ACLs update on friend and audience changes (SPEC §11). Done with 2.9, because fetching can't work without it: `AccessControl` grants each own feed to the devices of its `audience.json` members (never `storage` devices) and the self feed to own `full` and `node` devices, at unlock and whenever an `audience.json` or `devices.json` is published. A removed friend is no longer a peer and loses every grant with the new audience. Mirror-feed grants for storage nodes come with 2.17. — done 2026-10-21
- [x] 2.11 Presence: publish, consume, pass address hints to the sidecar, and relay-map updates (SPEC §10). `PresenceService` publishes `presence/<endpoint>.json` in the own main feed (friends only, invariant 8) at every start with a new random `instance`, and when the addresses change, at most once per 5 minutes; friends' presence documents are checked against their device lists (endpoint and signer of one non-revoked device) and become address hints and relays. `RelayRegistry` merges relays from every source (own, friend flow, presence), so no component overwrites another's. The in-memory network can move a device (`ChangeAddresses`). 4 mutations each fail a test. — done 2026-10-21
- [x] 2.11b (done 2026-10-30: erratum E10, presence `dht`; the sidecar picks and reports its DHT port; the daemon publishes the IPv4 DHT nodes in presence and passes held friends' and own devices' ones as bootstrap nodes at network start; 3 mutations each fail a test; new friends' nodes are used from the next start, because the DHT takes its bootstrap list when it's built) **DHT bootstrap from friends** (SPEC §10.1, D6): the sidecar wants friends' Mainline DHT node addresses, but presence carries only their Iroh addresses (another port), so friends can't be used as bootstrap nodes yet. Needs an erratum (a `dht` address in presence) or a sidecar change; until then the public bootstrap fallback applies when enabled.
- [x] 2.11c (done with 2.16f, 2026-10-30) **Duplicate-device detection** (SPEC §3.7): compare `instance` and `time` of a presence for this device's own endpoint, and refuse batches in its own chain it didn't write. It needs own-device sync (2.16b) to ever see such a document.
- [x] 2.12 Mutual-friend mesh serving, respecting the `mesh` flag (SPEC §11.3). `MeshRules`: a friend's feed is served through this device only to a friend of this user who is in that feed's verified `audience.json` with `mesh: true` (never the self feed or chat outboxes). `SyncService` answers `HEADS_QUERY` about held friends' feeds by those rules, asks mutual friends in the audience when the owner can't be reached, and fetches from them too; received files and batches are seeded in the blob store under their feed, and `AccessControl` grants them to the same readers, again after every sync and friend change. Integration: Carol gets Alice's post from Bob while Alice is offline, verified as Alice's; Dave, Bob's friend outside Alice's audience, gets neither heads nor blobs. 5 mutations each fail a test. — done 2026-10-21
- [x] 2.12b **Audience management** (done 2026-10-30, erratum E11): `ListAudiences`, `CreateAudience`, `DeleteAudience`, `SetAudienceMember`, `SetAudienceMesh` write self events (`audience.created`/`deleted`, `member_added`/`removed`, and the new `audience.mesh`) on any device; the primary turns the fold into each feed's `audience.json` (an `aud-*` feed starts with its first creation; a deleted one is closed: no members, a new epoch and topic key; mesh as chosen, on by default). Posting goes only to live audiences. Copied comments in `aud-*` feeds verify against `main`'s `authors/` lists (the loader reads them), and the copier's audience guard is tested. 5 mutations each fail a test.
- [x] 2.13 Chats: two outbox feeds per friend, merged into a conversation view (SPEC §7.4). `SendChat` writes a chat record in the own outbox `chat-<friend>` (`chats/<friend>/out`), creating it with its `audience.json` (only the friend, no mesh, epoch 0) on the first message; the friend's outbox to this user is fetched into `chats/<friend>/in` like any feed. `Chat` shows both directions, newest first, from the index. Outboxes are granted, announced, answered for (`HEADS_QUERY`) and indexed through one feed list (`FolderFeeds`), and never mesh-served. Messages go to friends only. 4 mutations each fail a test (the chat mesh guard by the unit test: an outbox's audience is its recipient alone, so the integration test can't tell). Own devices replicating both outboxes comes with 2.16c, editing and deleting messages with 2.15. — done 2026-10-21
- [x] 2.14 Comments and reactions: delivered via the chat outbox, then copied into the author's feed, along with `authors/<identity>.json` (SPEC §6.4). `Comment` and `React` (on own posts straight into the post's feed; on a friend's post into the outbox to them); `CommentCopier` copies a friend's comments and reactions on own posts, and their edits and deletes of those, unchanged into the feed holding the post with `origin` (outbox feed, chain, batch), plus their `devices.json` as `authors/<friend>.json` in `main`; it runs after each sync of their outbox and at unlock, only from friends in the feed's audience, never over a removal. `Comments` lists a post's comments and reactions. **Found and fixed:** fetching refused every copied record (their origin is the commenter's outbox), so friends would never have seen comments; and the index kept showing a comment the post's author had removed, from the commenter's outbox copy (`removals`, index schema 2). Carol, who isn't Bob's friend, sees and verifies Bob's comment on Alice's post. 5 mutations each fail a test; the audience and own-post guards can't be exercised until audiences exist (2.12b). — done 2026-10-21
- [x] 2.15 Edits and deletes (SPEC §6.6). `EditRecord` (own post, chat message or comment: new text, the attachments to keep by path, files to add; the edit lists the full set, E5) and `DeleteRecord` (own post, chat message, comment or reaction; deleting a reaction un-reacts), each written into the feed that holds the record, found from the own feeds' batches. Dropped attachments and a deleted record's media leave the feed (to `.local/trash/`), and friends' copies follow; a comment's edit or delete reaches everyone through the post's author like the comment did. Only own live records can be changed ("already deleted" is said so). 3 mutations each fail a test. Hand edits (2.8) keep their own path. — done 2026-10-21
- [x] 2.16 Multi-device (SPEC §3.5–3.7), all parts done 2026-10-30:
  - [x] 2.16a **Pairing** (SPEC §3.5, erratum E9 for the pairing offer's fields): `StartJoin` on the new device (keys in memory, network open, a 10-minute `bitbook:pair?d=` offer), `PreviewDevice` and `AddDevice` on an existing device, `ConfirmJoin`/`CancelJoin`, `ListDevices`. Both screens show the 6-digit code; the new device binds the token to the first identity that asks and gives its claim only after its user confirmed (a photographed QR code shows the impostor's account and a code that doesn't match). The existing device opens the identity key with the passphrase, signs `devices.json` at `seq + 1`, delivers it in `DEVICE_PAIR` (role `full` or `node`; `storage` waits for mirror feeds, Stage 3; the identity key only on request), and publishes it in `main` after `PAIR_ACK`; the new device publishes the same list in its own `main` chain before writing its keys (the self feed carries no `devices.json`). `OwnDevices` gives every service the current own list, so the peers follow a new device at once. The CLI's `init --join` and `devices pair` come with 4.2. 8 mutations each fail a test. **Found and fixed under load:** an index rebuild between a hand removal in a friend's feed and the watcher's check erased the evidence that the file was there, so it wasn't purged and the next sync fetched it back; the index now keeps a friend's missing file listed until it's purged (a deterministic test, and the mutation fails it). Also under triple load: the chat edit/delete test read Alice's own index before it caught up (now waits). One failure of `TwoPeopleBecomeFriendsFaceToFace` in about 40 stressed runs couldn't be reproduced to see its cause; watch for it in 2.17. — done 2026-10-21
  - [x] 2.16b **Self-feed sync** between own devices: served only to own `full` and `node` devices (SPEC §11.4), with the new device bootstrapping friends, audiences, read markers and settings. Own devices ask each other for every own feed (each round, on connect, on their announcements); the self feed is folded again when another device's events arrive, and the primary turns a friend accepted on another device into `audience.json`. — done 2026-10-21
  - [x] 2.16c Own devices replicate each other's chains in every feed and chat outbox, so conversations continue across devices. Every chain but a device's own is taken; friends' feeds (chat outboxes to this user included) are served to own devices, and a new device learns a friend's devices from their `main` held on another own device (bootstrapped from the identity-signed `devices.json`). Friends take a newer `devices.json` into their contact and peers, so the new device and the friend reach each other directly. Tests: a laptop paired while the friend is offline gets friends, posts and both sides of the chat from the desktop; with the desktop off, laptop and friend exchange posts and messages directly; the desktop catches up; a friend accepted on the laptop gets into the audience the desktop signs; an own device's post arrives by its announcement alone. 8 mutations each fail a test. **Found and fixed:** stored own batches reported state documents a later version had replaced (wrong blob hashes); an unreachable superseded state-document version was reported as a sync problem on every round; a hand-change test wrote its edit non-atomically. — done 2026-10-21
  - [x] 2.16d **Recovery** (SPEC §3.6): `Restore` (recovery phrase, new device keys, this device the primary) and `RecoverWithFriend` (a re-met friend's invite); `DEVICE_ANNOUNCE`/`DEVICES_CURRENT`; `ListDeviceRequests`/`DecideDeviceRequest` for the friend's manual approval. With a folder backup the device starts at once and announces to friends; without one it waits (`RESTORING`) until a friend's held list is learned, never signing at a guessed `seq`. Approved, the friend serves the account's own feeds back; the device restores `main`, chat outboxes and history from friends' copies, rebuilds the friend list from `main`'s audience when there's no self feed, continues every audience with a new epoch as primary, and learns the friend's device list from the friend's own devices; `self` comes from an own node through the normal own-device sync (2.16b). The CLI's `init --restore` comes with 4.2. 11 mutations each fail a test. **Found and fixed:** the self feed's audience must keep epoch 0 (SPEC §7.3); a restored device couldn't fetch from the re-met friend, who wasn't among its peers. — done 2026-10-21
  - [x] 2.16d2 After a recovery, reach friends nobody scanned (SPEC §3.6 step 4): each round, an accepted friend with no contact and no recovery source is looked up in a mutual friend's copy of their `main` (a hint only: the devices it names, never stored or trusted), and the device announces itself to them; once they approve, they're reached like a scanned friend and their own devices tell their device list. Approving a friend's new devices now re-grants every held feed, not only theirs (the mesh grants depend on friends' device lists: found by this test). Lost devices stop being asked for once revoked (2.16g: revoked entries are skipped). 2 mutations each fail a test. — done 2026-10-30
  - [x] 2.16e **Move vs copy:** the machine-binding check at startup, with the "moved" or "copied" prompt, and re-keying for copies. `ResolveMoveOrCopy` in `MOVED_OR_COPIED`, the passphrase proving the folder is the user's: "moved" rebinds the device key to this machine and unlocks as the same device; "copied" sets the original device's keys and the copied invite tokens aside (quarantine, never deleted) and pairs the folder as a new device (2.16a), keeping its copied history. 5 mutations each fail a test. — done 2026-10-21
  - [x] 2.16e2 ~~"Copied" without another running own device: self-sign the new `devices.json`~~ **Dropped for v1.0** (2026-10-30, decisions log): pairing already handles a copied folder, and a self-signed list would need an erratum before other own devices could learn it.
  - [x] 2.16f **Duplicate-device detection at runtime:** a head of the device's own chain it didn't write (ahead of its tip, or another batch at a held `seq`), from another own device or from a friend (each round friends are asked for this identity's `main` heads), stops the network and every service at once; `.local/duplicate.json` keeps the device in `DUPLICATE_DEVICE` across restarts; `ResolveDuplicate` (passphrase) sets the keys aside and pairs again, keeping the folder. A presence document for the device's own endpoint can only travel in its own chain (its binding, SPEC §10.3), so the same check covers the presence `instance` case. "Revoke the other copy" comes with 2.16g. 4 mutations each fail a test. — done 2026-10-30
  - [x] 2.16g Revocation with `last_seq`, and rejecting later batches. `RevokeDevice` (identity-key holder, passphrase, "the last time you had this device"): `last_seq` per feed from this device's own receive times; revoking the primary hands it to this device. Own devices and friends re-index every feed of the owner when the list changes, so the lost device's later posts and messages disappear while its earlier ones stay; its endpoint leaves peers and grants, and its heads beyond `last_seq` are refused. This also completes "revoke the other copy" after a duplicate (re-key, then revoke the old entry). **Found and fixed:** a device paired a moment ago refused to post with "'' isn't one of your feeds" until its first sync; it now says it's still waiting for the main feed. **Found under double load and fixed:** since 2.16f asks friends for own `main` every round, a file this device's own chain added and the user then removed by hand (a copied comment) could be fetched back from a friend's copy before the watcher turned it into a removal: own feeds never fetch what their own chain added (deterministic test; the mutation fails it). A device paired a moment ago whose first query came before the other device published the list naming it waited for the next full round (5 min): while own chains are missing, rounds come every 3 s for the first 2 minutes (no deterministic test: the race can't be forced without a hook; the stress runs showed it). 6 mutations each fail a test. — done 2026-10-30
- [x] 2.17 Integration tests with 3–5 real daemons and sidecars on localhost (done 2026-10-30): `RealNetworkTests` runs real daemons with real `bitbook-net` sidecars on loopback (no relays, DHT or mDNS): the five-node script (friend flow, posting and fetching, chat, a copied comment, a stranger who sees nothing, and mesh delivery to a reader who was away while the author is offline: the exit criterion), two devices of one user posting, chatting and changing audiences at once, recovery through a friend then revoking the lost device, and the copied-folder duplicate. `Stage2ScenarioTests` (in-memory) adds anti-entropy with every gossip message dropped (V8), a removal on the laptop while the primary is offline, a stolen device's removal undone by revocation, a primary handover (new `MakePrimary` API), and a fork kept out by a friend. **Found and fixed:** with real QUIC an offline friend was waited on twice per round, 20 s each, before the mutual friend was asked: a device that didn't answer is now skipped for the rest of the round, and the query timeout is 10 s (a reader back online gets a post through mesh about 30 s sooner); a stopped device's refusal to post now says why. 3 mutations each fail a test. Items covered by earlier tests: pairing (2.16a), recovery without any own device (2.16d), revocation (2.16g), fork detection by the device itself (2.16f).
  - friend flow
  - posting and fetching
  - mesh delivery while the author is offline
  - multi-device posting (2 devices of one user posting and chatting at the same time)
  - pairing, and self-feed convergence under concurrent changes
  - **anti-entropy completeness**: with gossip deliberately dropping messages, every node still learns every head (V8)
  - recovery without any own device
  - the copied-folder duplicate case
  - revocation, including undoing a stolen device's requests (SPEC §3.2)
  - unfriending, including a removal made on a non-primary device while the primary is offline (§3.2.1)
  - a primary handover (make primary, and promotion after the primary is lost)
  - fork detection
- [x] 2.18 **Final SPEC 1.0 freeze** (after 2.17 passes): review the errata (SPEC §17.4), re-run the review against the implementation, freeze 1.0, and from then on require a version bump for changes (SPEC §17.1). Four independent reviews of §2–§17 against the code (report: `docs/validation/spec-1.0-review.md`). Seven spec defects became errata E12–E18 (no bytes changed, vectors unchanged). §17.1 now defines PATCH, MINOR (compatible additions under `format: 1`) and MAJOR versions. **Code fixes:**
  - **Access:**
    - a friend's storage device was told heads
    - a stranger's `FRIEND_ACCEPT` for an existing friend could put a revoked device back on the allowlist
    - contacts took device lists that weren't valid successors
  - **Receiving:**
    - state documents now resolve by the spec (primary-only shared state, tie-breaks, removals, successor rule)
    - a revoked device's records and events count only from its own chain
    - self events need a full signer
    - copied comments are verified before they're written
  - **Self feed:** invalid settings, unblock as a decider, compaction of deciders, per-key ULIDs.
  - **Sync and limits:**
    - anti-entropy asks two readers
    - DHT bootstrap is bound to current devices
    - `HEADS` stays within one message
    - device-list and feed caps
  **Found under double load and fixed:** a sync that ran between a state document's file write and the batch carrying it put the older version back (the stricter resolution no longer kept "never older than held"). The primary's next audience change then reused a `seq`, which receivers rightly refuse as a fork. The held version now always takes part in the resolution (deterministic test).
  The remaining code gaps are 3.0. 14 mutations each fail a test. — done 2026-10-31

**Exit criterion:** a scripted scenario with 5 nodes passes in CI, including an offline author with mesh delivery.

---

## Stage 3: Media

- [x] 3.0 **Code follow-ups of the SPEC 1.0 review** (`docs/validation/spec-1.0-review.md`, "planned"). The spec is right and the code lags; none of these is reachable without a misbehaving peer or a rare race:
  - [x] quarantine forks and conflicts, and warn the user (SPEC §7.1, §8.3, §8.4). `Sync/SyncQuarantine` keeps the evidence once under `.local/quarantine/sync/<owner>/<feed>/<kind>-<hash>/` with an `alarm.json`, and raises a `sync_warning` event the first time only. It covers:
    - a chain fork (a batch after another history, or a signed head of another batch at a held seq)
    - a state document forked at one seq (the held version stays)
    - a content conflict (neither version kept; a held copy moves to the quarantine)

    6 mutations each fail a test. — done 2026-11-02
  - [x] compare a hash sequence's `file_hash` with the record (§6.8): a reassembled file is written only if the post, chat or edit named by its media folder lists it with that sequence hash, `file_hash` and size. — done 2026-11-02
  - [x] check that a foreign edit or delete targets a copied comment of its author, and remove copied comments on a copied delete (§6.6, §6.7). `FeedLoader.CheckCopiedTarget`, used by the loader and before writing, checks against the merged batches (a tombstone counts):
    - a copied comment or reaction needs its post in the same feed
    - a copied edit or delete needs a copied comment or reaction of its author there

    `CommentCopier` removes the copied comment or reaction in the batch that copies its delete. 4 mutations each fail a test. — done 2026-11-02
  - [x] device lists (§3.2) — done 2026-11-02:
    - **Each version checked in order:** every newer version received must succeed the last one taken, walking up from the held list, so a version that skips one is checked against it. Versions at the held `seq` all stay, for the tie-break.
    - **Key uniqueness:** `DeviceListRules.KeyClash` replaces the unused `DeviceKeyRegistry`. A list naming another person's device is refused, in sync (set aside, `sync_warning` `KEY_CLASH`) and in friend requests, accepts, device updates and `DEVICE_ANNOUNCE`.
    - **Merge before signing:** pairing, revoking and `MakePrimary` first sync the own `main` from own devices (`SyncService.RefreshOwnDevicesAsync`) and sign the merge of every version at the held `seq` (`OwnDevices.ToSign`).
    - **Convergence:** sync warns when a version the tie-break hides holds something the winner lacks (`DEVICES_DIVERGED`). The new `MergeDevices` call (passphrase) signs the merge.
    - **Receive times:** `last_seq` comes from `.local/receipts.log`, written by `FeedWriter` for other own devices' batches. File dates are used only for batches from before the log.
    - Tests use the new `InMemoryNetwork.Separate`. 6 mutations each fail a test.
  - [x] duplicate detection by the presence `instance` (§3.7): no new code. A presence document for this device's endpoint is bound to that device's own signature (§10.3), so any copy of it travels in this device's own chain. 2.16f's own-chain check already stops the device when it sees that chain written elsewhere, from an own device or a friend's copy, so the presence case can't arise apart from it. — done 2026-11-02
  - [x] gossip and `HEADS` (§9.4, §16) — done 2026-11-02:
    - **Topic bootstrap:** a friend's topic is joined with the owner's devices and the known mesh peers (friends of this user in the audience, when mesh is on).
    - **Feeds left out of an answer:** an own device asks by feed ID for every own feed it knows by name (held, audiences in the self feed, chats it has a folder for) that an answer left out. The asker can't tell a cut answer for sure, so it doesn't try.
    - The answer limit is a per-daemon setting (`DaemonTimings.HeadsReplyBytes`, default 1 MiB) so a test can reach it. The in-memory network records topic bootstraps.
    - 2 mutations each fail a test.
  - [-] offer to revoke lost devices on a restore from a backup (§3.6 step 2, a SHOULD): moved to 4.9. Revoking at the moment of restore would cut off what the lost devices wrote after the backup, which friends may still hold. So the GUI offers `RevokeDevice` once the restored device has fetched its feeds from friends.
  - [x] **flake under double load (also on `develop`):** `HandChangeTests.EditingAPostByHand…` sometimes timed out waiting for the edit of an edit file. Not a watcher race: the log shows the edit handled correctly, late. Two suites at once exhaust the user's 128 inotify instances (77 daemon starts in that run had no file events), so those daemons find changes only by the full check, which the load slows. With file events off entirely, all 9 hand-change tests pass. The tests' watcher waits are now 60 s (30 s still ran out once under 98 such daemons). — done 2026-11-02
- [x] 3.1 Thumbnails: images and video by FFmpeg (owner decision 2026-11-02, see the decisions log), WebP at most 256 KiB. — done 2026-11-02
  - **Making them:** `Media/FfmpegThumbnails` (behind `IThumbnails`) runs FFmpeg as a process:
    - no shell, local files only (`-protocol_whitelist file`), and a 60 s limit
    - a video's frame 1 s in, or its first frame if it's shorter
    - longest side 512 px, smaller again only if the result is over 256 KiB
    - the output is checked to be non-empty WebP
  - **Posting:** `Publisher` makes them in parallel from the staged copies of a post's, chat's or edit's images and videos, beside them as `thumb-<name>.webp`, named in each attachment's `thumb`. Without FFmpeg, or for a file it can't read, the attachment goes out without one (logged once).
  - **Receiving:** a thumbnail over 256 KiB is refused before it's fetched, and one that isn't WebP after. That enforces the limit the 1.0 review found unenforced.
  - The tests use the real FFmpeg and are skipped where it's missing. 3 mutations each fail a test.
- [x] 3.2 Optional 1080p video downscaling before posting (FFmpeg), with the original kept locally. — done 2026-11-02
  - **What it does:** with `media.downscale_video_1080p` on, a posted video larger than 1920×1080 (1080×1920 upright) goes out as a 1080p copy (H.264 and AAC in MP4, `faststart`) under its name with `.mp4`.
  - **Making the copy:** `Media/FfmpegDownscaler` (behind `IVideoDownscaler`) probes the size with `ffprobe` beside FFmpeg, and runs without a shell on local files only.
  - **The original:** the user's file is never touched: it stays where it is, outside the folder.
  - **Fallbacks:** a video that already fits, or a copy that fails, is posted as it is. The attachment limit applies to what's posted.
  - Tests use the real FFmpeg and skip without it. 1 mutation fails a test.
- [x] 3.3 Large files — done 2026-11-02:
  - [x] hash-sequence creation for files over 256 MiB (in 2.7)
  - [x] `Split` fetch: providers are tried in order of preference, not `Shuffled` (E18)
  - [x] reassembly
  - [x] `file_hash` verification before writing to the folder (SPEC §6.8, in 3.0)
  - *(D1 kept iroh-blobs, so no transfer of our own.)*
  - **New:** `RealNetworkTests.ALargeFileTravelsAsAHashSequenceBetweenRealSidecars` sends a 260 MiB attachment between two real daemons with real sidecars, end to end, in about 10 s: parts added, a split fetch into staging, reassembly, the check, the move. Several providers at once come with the 3.8 soak.
  - **Found and fixed:** a device restarted before its first sync couldn't reach its inviter where there's no DHT, mDNS or relay. Its contact had no addresses, because `FRIEND_ACCEPT` carries none. The scanned invite's addresses are now kept (`.local/contacts/invites/`) for the inviter's contact. 1 mutation fails a test.
- [x] 3.4 Seeding window: keep parts for 14 days, then drop them (SPEC §14). — done 2026-11-02
  - **The record:** `Sync/SeedingWindow` (`.local/seeding.json`) notes when each friend's large file arrived; a file held from before starts its window when first seen.
  - **While open:** within `media.seeding_window_days` (device-local, default 14) its parts are seeded for mutual friends, as before.
  - **After:** each round drops them from the store (`DropAsync`; the store's GC frees them within 5 minutes), and they're never chunked again, not even at unlock. The reassembled file in the folder stays.
  - **Scope:** own feeds aren't windowed: own devices keep serving own content.
  - 3 mutations each fail a test.
- [x] 3.5 Media policy: auto-download thresholds (friends and close friends), on-demand fetch, and a free-space check. — done 2026-11-02
  - **Thresholds** were in place (2.9).
  - **On request:** the new `FetchMedia` downloads an attachment the policy left, verified as a sync would. A raw file is placed directly; a large file is staged and checked against its record's `file_hash`. It comes from the owner's devices, then mutual friends in the audience, then own devices. A local purge of it is lifted.
  - **Attachment details:** timeline posts and chat messages now list each attachment's path, thumbnail, type, size and state (missing, present, downloading, failed). The indexer, the index's only writer, records the states.
  - **Free space:** a download never leaves less than 1 GiB free on the folder's disk (`IDiskSpace`). An automatic one waits; a requested one is refused in plain words.
  - **Per-friend quotas (SPEC §16), mapped here by the 1.0 review:** `Sync/FriendQuotas` caps a friend's feed at 10 GiB stored (media asked for not counted, `.local/requested-media.json`) and a friend at 600 new batches an hour. Past either, fetching from that feed pauses until it's under again, and a `sync_warning` of kind `QUOTA` tells the user once.
  - 9 mutations each fail a test.
- [x] 3.6 Retention job, disk-cap eviction, and author snapshots with pruning (SPEC §13, §8.1). Receivers then start a far-behind chain from `last_snapshot` (SPEC §8.4 step 2). — done 2026-11-03
  - [x] **Retention and the disk cap** (`Sync/Retention`), run at unlock and every 6 h (`DaemonTimings.RetentionInterval`), in friends' feeds only (their outboxes to this user included) — done 2026-11-03:
    - records and their media and thumbnails older than `retention.months` (by ULID time) are deleted
    - then, while friends' media take more than `storage.disk_cap_gb`, the oldest media go; records stay
    - each removal is a local purge first (never fetched again, a tombstone here only, SPEC §8.3), deleted through `FeedWriter.PruneReceivedAsync`; `FetchMedia` can bring a file back
    - batches and state documents stay; own feeds are never touched
    - 4 mutations each fail a test
  - [x] **Author snapshots with pruning, and readers starting from them** (`Publishing/AuthorSnapshots`, `FeedSync`) — done 2026-11-03:
    - at unlock and every 6 h (`DaemonTimings.SnapshotCheckInterval`), a `full` device snapshots each own feed it writes whose last snapshot (or first batch) is older than `retention.snapshot_interval_days` and has batches after it: the whole merged feed, every file with its origin and every removal (SPEC §8.1)
    - it's checked as a reader would check it, never written over a batch published meanwhile, and never made of a chain that doesn't load cleanly
    - then the device's own chain is pruned below its previous snapshot, from the folder and the blob store: one interval of history stays
    - a reader with nothing of a chain starts at its newest snapshot; one further behind than the author keeps continues from the snapshot. The manifest is fetched, checked with its batch and stored before it; manifests are seeded with their batches
    - device-list bootstrap and "this device added it" (hand removals) look into snapshots too
    - a snapshot batch may now start a chain above held batches (`ChainState`), but the loader counts nothing above a refused batch (a snapshot may skip pruned history, never a fork or a refusal; found by an existing fork test)
    - 14 mutations each fail a test
- [x] 3.7 End-to-end progress events: per blob, per post and per friend, including the source and connection type. — done 2026-11-03
  - `Sync/Transfers`: each media file, hash sequence and `FetchMedia` download is a transfer, reported as a `transfer` event (`daemon.proto`) when it starts, moves on (at most every 250 ms), changes provider and ends (done or failed, with the reason)
  - each report has the record's (post or chat message) and the friend's totals, the providing device, whose device it is (this user's, the friend's or a mutual friend's) and whether it's direct or relayed
  - `ListTransfers` lists the running ones for a client that starts watching mid-download
  - checked with real sidecars: the 260 MiB file's reports come from Alice's device, directly
  - 10 mutations each fail a test
- [x] 3.8 Soak tests: large files with several providers, churn (nodes joining and leaving), and killing processes during transfers. — done 2026-11-03, [docs/validation/stage-3-soak.md](docs/validation/stage-3-soak.md)
  - `SoakTests` (opt-in, `./build.sh soak` after V5): four real daemons with real sidecars. A 4 GB post reaches two friends while one of them stops and starts again. With the author offline, a third friend fetches it from both at once, through a SIGKILL of his sidecar and a provider leaving and coming back. A raw file resumes after a stop. Every copy is byte for byte the author's, in 6 min 55 s.
  - **Found and fixed:**
    - photos never arrived between real daemons: the sidecar needs the raw file's directory to exist, the daemon didn't make it, and the in-memory fake hid it. The fake is now as strict, with a contract test, and the real-sidecar test carries a photo.
    - every part of a large file came from one provider: split fetches now ask each part in a random order (`Shuffled`)
    - a 10-minute cap on a whole large download: now only a stall stops one (less than 1 MiB in 2 minutes, which also stops a trickling provider)
    - a false hash-mismatch error at every start (two presences in a row)
  - 6 mutations each fail a test

**Exit criterion:** 4 GB files transfer reliably with resume and parallel parts, retention and eviction are correct, and the soak tests are green. ✅ **Met 2026-11-03:**
- V5 at 4 GB again: fallback, resume, SIGKILL recovery, 128 parts from 3 providers
- the daemon soak at 4 GB: several providers, churn, a SIGKILL, resume after a stop
- retention and the disk cap are covered by `RetentionTests` and the sync flow test (3.6)

---

## Stage 4: Applications

- [x] 4.1 Complete `daemon.proto`: every command and a unified event stream. Version it. — done 2026-11-04
  - every command the CLI (4.2) and the GUI screens (4.4–4.9, DESIGN §9) need is in the API; `WatchEvents` is the one event stream (states, peers, friends, posts, indexing, hand changes, device requests, sync warnings, downloads, settings)
  - [x] 4.1a **Reading** — done 2026-11-04:
    - `GetRecord` (one post, chat message or comment: CLI `show`, the post detail), `Search` (the index's full-text search), `GetProfile`
    - `MarkRead` (a `read.marker` self event; a marker never moves back) and `Unread` per friend's feed: the folded self feed now reaches the index, so markers from every own device count
    - `Friend.last_synced`: the index's `chains` table is now filled after every sync of a friend's feed
    - `ListSyncWarnings`: the kept alarms read back, newest first, with the quota pauses in effect; `SyncWarning.time`
    - `TimelinePost.kind`; a `NOT_FOUND` refusal
    - 7 mutations each fail a test
  - [x] 4.1b **Settings, passphrase and export** — done 2026-11-04:
    - `GetSettings` (every key, its effective value, whether it's shared, its rule, whether a change applies at once) and `SetSetting` (one key, the file's comments kept; a shared key also as `setting.set`, needing RUNNING); a `settings` event
    - SPEC §15 is now complete: the self feed's shared values override `bitbook.toml` from the moment of unlock and are written back; a change on another own device follows while running
    - retention, storage and media settings apply at once; network and unlock ones at the next unlock
    - `ChangePassphrase` (locked or running; the new file is checked to open before it replaces the old one)
    - `ExportBackup`: feeds, settings and contacts, no keys; the restore test now restores from it
    - 9 mutations each fail a test
  - [x] 4.1c **Versioning** — done 2026-11-04: `api_version` 2, with each revision's contents in `daemon.proto` (VERSIONS). `ApiVersionTests` records each revision's shape (the hash of the compiled descriptor, so comments don't count) and fails when the shape changes without a new version
- [x] 4.2 CLI (`bitbook`), all commands — done 2026-11-05 (`CliTests`: two people, from `init` to a new passphrase, and a second device paired with `init --join` and `devices pair`; QR codes drawn in the terminal; 3 mutations each fail a test):
  - `init`, `unlock`, `status`
  - `invite`, `accept`, `approve`, `reject`, `friends`, `unfriend`, `block`
  - `post`, `edit`, `delete`, `timeline`, `show`, `comment`, `react`
  - `chat`
  - `audience`, `devices` (`pair`, `join`, `list`, `revoke`, `rekey`), `init --join`, `init --restore`
  - `media` (fetch, policy), `sync` (progress)
  - `config`, `export`
- [x] 4.3 GUI foundation, mobile-ready (analysis §10.1) — done 2026-11-05 (`BitBook.App.Tests`: 35 tests, every key screen rendered headless at three widths; 4 mutations of the UI rules each fail a test):
  - [x] 4.3a `BitBook.App` (shared UI): app shell, MVVM (CommunityToolkit.Mvvm), navigation, theming (light and dark), with **no platform-specific code**. `ShellViewModel` follows the daemon's state to a screen (connecting, no daemon, onboarding, unlock, the §3.7 prompts, the app) and keeps each destination's page; `ViewLocator` maps view models to views
  - [x] 4.3b Platform-service interfaces in `BitBook.App`: `IQrScanner`, `IFilePicker`, `INotifications`, `IBackgroundSync`, `IFolderLocation`, `ILauncher`, `IClipboard`, `IDaemonConnection` (gRPC with reconnection on desktop). File pickers, launcher and clipboard are shared (Avalonia's own services), as is `QrDecoder` (ZXing.Net)
  - [x] 4.3c `BitBook.Desktop` head: entry point (`BitBook [--folder]`), starting `bitbookd` when none answers, webcam QR through FFmpeg frames (never on disk), native file dialogs, notifications (`notify-send`, `osascript`; Windows toasts need a packaged app, so the Windows build shows the in-app snackbar), and a tray icon (open, quit)
  - [x] 4.3d Adaptive layout system: compact <600, medium <840, expanded <1200, large; a rail from medium up, list and detail side by side from expanded up. `LayoutTests` renders the key screens at 400, 720 and 1280 px and saves each frame
  - [x] 4.3e A CI check that `BitBook.App` doesn't reference desktop-only APIs (`UiRulesTests`: the source and the package list)
  - [x] 4.3f **Design tokens and theme** (DESIGN.md §3–§4):
    - `Theme/Colors.axaml` (the generated schemes: light, dark, high-contrast light and dark; a test compares it with color-tokens.md), `Theme/Metrics.axaml` (type scale, shape, spacing, motion), `Theme/Icons.axaml`
    - BitBook's Material 3 components as styles over Fluent's templates, Fluent's palette mapped to the tokens (ADR-0013 update)
    - theme mode System, Light or Dark (`ui.theme`, a shared setting: **SPEC 1.1**, §17.5), following the OS's mode and contrast live
  - [x] 4.3g Architecture test: `.axaml` views contain **no hard-coded colours or font sizes** outside `Theme/` (`UiRulesTests`)
- [x] 4.4 GUI onboarding — done 2026-11-05 (`GuiFlowTests`: the real view models and `DaemonConnection` on real daemons, from an empty folder to the timeline; a second device paired from the first one's Devices page; a restore brought back by a friend's invite). The onboarding keeps the screen while the identity is created and while the daemon starts, so the phrase and the person's place are never skipped:
  - three paths: **create a new identity**, **add this device to an existing account** (pairing QR with the confirmation code), or **restore from the recovery phrase**
  - the recovery phrase is shown once, then confirmed
  - passphrase
  - **relay setup or selection (required)**
  - the first invite
- [x] 4.5 GUI friends — done 2026-11-05 (two people meet through the GUI: the invite copied and pasted, the code compared, the request approved; audiences with a switch per friend and the mesh switch; block and unblock):
  - show an invite QR code
  - **scan it with the webcam, paste an invite link, or open a QR image**
  - pending requests and approval
  - friend list, audiences, block and unfriend
- [x] 4.6 GUI timeline and posts: the timeline, compose with attachments and the **audience selector**, post detail, comments, reactions, edit and delete, and media placeholders with progress (DESIGN.md §6, §9). — done 2026-11-05 (a photo posted to an audience, fetched, commented on and reacted to by the friend, edited and deleted by its author; the open detail follows comments and edits as they're indexed)
  - [ ] 4.6a **Media UI** (DESIGN.md §7):
    - the attachment state machine (not downloaded, downloading, verifying, ready, failed)
    - the image viewer
    - the inline **video player** with Material controls over the video, and fullscreen
    - the inline **audio bar**, and the mini player
    - one player at a time, no autoplay, keyboard shortcuts
  - [ ] 4.6b **Media engine integration** (per D4; follow the `bitbook-media` skill):
    - `IMediaEngine` / `IMediaPlayer` in `BitBook.App`
    - the `BitBook.Media.Mpv` project (D4), registered by the desktop head
    - native libraries bundled per platform (feeds into 5.7). For libmpv: a **CI build per platform** with EGL (Linux) or ANGLE (Windows) and a minimal, self-consistent dependency set, then verify **zero-copy** hardware decoding (V13 could only test `vaapi-copy`)
    - adaptive render profile (`profile=fast` on integrated GPUs and for 4K60), and property observation on an event thread, never synchronous reads on the UI thread
- [x] 4.7 GUI chats: the conversation list and conversation view, with attachments. — done 2026-11-05 (a message with a picture, unread until opened; attachments in the bubbles with their download state)
- [x] 4.8 GUI sync and status — done 2026-11-05 (daemon API 3 adds the free space and `disk_low`; downloads show their source and whether they're relayed): overall sync status, "last synced" per friend, transfers (with sources and direct or relayed), and warnings (no relay, disk nearly full, and the `sync_warning`s kept under `.local/quarantine/sync/`, quota pauses included).
- [x] 4.9 GUI settings and devices — done 2026-11-05 (settings with their rules, choices as pick lists, backup, passphrase; devices with role and last seen, from API 3's `last_seen`; after a restore the app opens Devices and asks to revoke the lost ones):
  - retention, disk cap, media policy, network (relays, DHT), and export
  - device management:
    - list devices with their roles and last seen
    - pair a new device (scan its QR)
    - revoke
    - re-key
    - the duplicate-device warning, and the move-or-copy prompt
    - after a restore from a backup, offer to revoke the other devices once friends' copies are fetched (SPEC §3.6 step 2, from 3.0)
    - the `DEVICES_DIVERGED` warning with `MergeDevices`
- [ ] 4.10 Headless node mode (`bitbookd --headless`) with unattended unlock (SPEC §3.4).
- [ ] 4.10a Self-feed compaction (SPEC §7.5, all MAYs; listed under 3.6 in the 1.0 review, moved here 2026-11-03): each `full` and `node` device's progress document, the primary's `state.json` (Core's `SelfFold.Compact` exists), and pruning events every device holds, never ones younger than 30 days. Pruning depends on every node's progress, so it comes with headless nodes.
- [ ] 4.11 Accessibility (keyboard navigation, screen-reader labels) and localization-ready strings.
- [ ] 4.12 UI tests (Avalonia headless testing) for the main flows, **at phone, tablet and desktop widths**.

### Plugins (analysis §9.1, design from D3)
- [ ] 4.13 `BitBook.Plugins.Abstractions`: `plugin.proto`, manifest model and parser, permission scopes. Tests first.
- [ ] 4.14 `BitBook.Plugins.Host` in the daemon:
  - install from a file or URL, showing the hash, author and permissions
  - launch, supervise and stop, with a per-plugin auth token over a local socket
  - enforce permissions on **every** call
  - the event fan-out
  - plugin actions go through the normal publish pipeline, so content is signed by the device key and the plugin never sees keys
  - apply OS sandboxing per V12 where feasible
- [ ] 4.15 `BitBook.Plugins.Sdk` NuGet package: a typed client, event subscriptions, command registration, declarative UI builders, docs and templates. License per D2.
- [ ] 4.16 Declarative UI contributions rendered in `BitBook.App` (panels, settings pages, post context actions). They must work at all three layout widths.
- [ ] 4.17 Plugin management in the GUI and CLI: `bitbook plugin install|list|enable|disable|remove|grant|revoke`, plus the consent dialog and the permissions view.
- [ ] 4.18 Sample plugins in `plugins/samples/`:
  - a social-media export importer
  - a reminder or bot plugin using events and actions
  - a UI-contribution example
- [ ] 4.19 Plugin tests:
  - permission enforcement (denied calls fail)
  - a crashing plugin doesn't affect the daemon
  - a malicious-plugin test suite against the API

**Exit criterion:** every v1.0 feature (analysis §8) is usable from both the GUI and the CLI on all three desktop OSes, and the sample plugins run with permission enforcement verified.

---

## Stage 5: Hardening and release preparation

- [ ] 5.1 Per-audience encryption and `storage`-role nodes (SPEC §12, as frozen in S0.7).
- [ ] 5.2 Key rotation flows: a new epoch on unfriend, device revocation, and rotating an identity-offline device.
- [ ] 5.3 End-to-end test matrix: Windows, macOS (x64 and arm64), Linux (x64 and arm64), and Pi nodes.
- [ ] 5.4 Scale test: 150 friends and 6 months of synthetic data. Measure timeline latency, index size, memory and startup time.
- [ ] 5.5 Finalize `THREAT_MODEL.md` and write `SECURITY.md` (vulnerability reporting).
- [ ] 5.6 **External security review** (crypto, protocol, sidecar and **plugin API and host**). Fix every finding.
- [ ] 5.7 Installers and background service:
  - MSI (WiX) with a Windows service or login item
  - a signed and notarized macOS DMG with a launchd agent
  - Flatpak, AppImage and .deb with a systemd user service
  - the sidecar bundled for each platform
  - the media engine's native libraries bundled for each platform (D4)
  - FFmpeg and `ffprobe` for thumbnails and downscaling (3.1, 3.2), found by the daemon through `DaemonOptions.Ffmpeg`: a GPL build with libx264, which BitBook's own GPL allows
- [ ] 5.8 Code-signing certificates (Windows, macOS).
- [ ] 5.9 `deploy/relay/`: a one-command relay (Docker Compose, plus the Pi binary with a systemd unit, dynamic DNS and Let's Encrypt), **tested by a non-developer**.
- [ ] 5.10 **One-click friend-group node** (`deploy/node/`, owner decision 2026-09-26): one always-on box (a spare PC, Raspberry Pi, NAS or VPS) that a friend group shares, so posts keep flowing while people's computers are off. **Tested by a non-developer.**
  - It's the installer's own `node` device, paired from the desktop app, which finds the box on the local network.
  - Friends in the group who opt in can each pair a `storage` device hosted on it: it holds only encrypted copies of their posts (SPEC §12), with separate device keys per friend, never shared (invariant 4).
  - It can run the group's relay (5.9) when it's reachable from the internet.
  - Setup is a desktop wizard ("Set up a node for my friends"), with one command or a ready-made Pi image for the box itself. The wizard's screens go into DESIGN.md with this task.
  - To settle in its design first: confirming pairing on a box with no screen, hosting several friends' `storage` devices in one process within invariant 4 (no protocol change expected), and how a home box gets a relay address and certificate without any central service (invariant 7).
- [ ] 5.11 User documentation: getting started, face-to-face invites, relays for friend circles, backups and recovery, privacy limits, and troubleshooting.
- [ ] 5.12 `CONTRIBUTING.md` and `CODE_OF_CONDUCT.md`.

**Exit criterion:** the security review is closed, installers work on all platforms, and the recipes have been verified by non-developers.

---

## Stage 6: Pre-release testing

- [ ] 6.1 Recruit at least 3 real friend circles (5–15 people each, a mix of OSes and networks, and at least one Pi node).
- [ ] 6.2 Ship release candidates (`v1.0.0-rc.N`) to them. Feedback is collected manually (BitBook has **no telemetry**).
- [ ] 6.3 Triage and fix. Repeat RCs until there are no known data-loss bugs and sync over the internet is reliable.
- [ ] 6.4 Check the release criteria (analysis §14).

---

## Release

- [ ] R1 `CHANGELOG.md` for v1.0.0.
- [ ] R2 Tag `v1.0.0`, build signed artifacts, publish the release.
- [ ] R3 Publish the docs and an announcement.

---

## Decisions log

| Date | Decision | Where |
|---|---|---|
| 2026-09-24 | Networking: Iroh 1.2.0 (pinned), run in a Rust sidecar. No n0 services. | analysis §5 |
| 2026-09-24 | Folder sync: BitBook's own single-writer protocol (batches, heads, snapshots) | analysis §6, SPEC §8 |
| 2026-09-24 | No BitTorrent, no Syncthing | analysis §3, §11 |
| 2026-09-24 | Full v1.0 product, no MVP | analysis §8, §14 |
| 2026-09-24 | Large files over 256 MiB become hash sequences of 32 MiB parts, fetched in parallel | analysis §7.12, SPEC §6.8 |
| 2026-09-24 | iroh-blobs 0.103 behind the Blobs API, with a release gate and our own transfer as fallback | analysis §5.4 |
| 2026-09-24 | Device signing keys sign content. The identity key signs only `devices.json`. | SPEC §3 |
| 2026-09-24 | p2panda, Bailiwick and Meli are references, not dependencies | analysis §12.1 |
| 2026-09-24 | License: GPL-3.0-or-later. Dependencies must be GPL-3.0-compatible. GPL-3.0 code (e.g. Bailiwick) may be reused with attribution. | LICENSE, AGENTS.md |
| 2026-09-24 | One identity on any number of devices at once, each with its own keys. Pairing by QR with a confirmation code. Private state syncs through a `self` feed (an event log). Move-vs-copy detection. | SPEC §3.5–3.7, §7.5 |
| 2026-09-24 | A future Android app is just another device, with the same protocol and Iroh linked in-process. It's not in v1.0 scope. | analysis §8.1 |
| 2026-09-24 | UI framework: **Avalonia, not MAUI** (MAUI has no Linux desktop or Pi). Mobile-ready structure: shared `BitBook.App`, thin platform heads, platform-service interfaces, adaptive layouts. | analysis §10.1, AGENTS.md |
| 2026-09-24 | **Plugins:** C#, out of process, in v1.0, through a permissioned plugin API. No keys, no direct folder writes, declarative UI only. | analysis §9.1, AGENTS.md invariant 12 |
| 2026-09-24 | **Docs structure:** `AGENTS.md` is the DOX root, and `CLAUDE.md` = `@AGENTS.md`. | AGENTS.md |
| 2026-09-24 | **Caches:** build tools may use the default home caches (`~/.nuget`, `~/.dotnet`, `~/.cargo`). | AGENTS.md → User Preferences |
| 2026-09-24 | **Git:** GitFlow (`main`, `develop`, `feature/*`, `release/*`, `hotfix/*`), **local only** until the owner creates the public repository. | AGENTS.md → Git workflow |
| 2026-09-24 | **Plugin license:** SDK, abstractions and `plugin.proto` are GPL-3.0-or-later, so plugins must be GPL. | analysis §9.1 |
| 2026-09-24 | **Storage-node encryption:** HPKE to per-device KEM keys, `secretstream` blobs, mirror feeds. Devices get a third key (KEM). | SPEC §3.3, §12 |
| 2026-09-24 | **Anti-entropy is mandatory** (`HEADS_QUERY` every 5 min ± 60 s, and on reconnect), because gossip is best effort (V8). | SPEC §9.4 |
| 2026-09-24 | **Friend confirmation code**, and a corrected 6-digit pairing code. | SPEC §2.3, §3.5, §9.3 |
| 2026-09-25 | **macOS plugins:** unsandboxed, with a clear warning and extra confirmation. | ADR-0010, plugin-api.md §8 |
| 2026-09-25 | **Dependencies approved:** D5 (NSec, Geralt, Blake3), D6 (`n0-mainline`), D7 (Material.Icons.Avalonia, MaterialColorUtilities). | TODO D5–D7 |
| 2026-09-25 | **Relay, real-network and hardware tests deferred to the end** (before Stage 6). They don't block the spec freeze or Stages 1–5. | TODO "Deferred to the end" |
| 2026-09-25 | **D4: media engine libmpv** (V13: GPU rendering into our surface, about half of LibVLC 3's CPU). We build and ship libmpv ourselves. | ADR-0012 |
| 2026-09-25 | **D8: mDNS `"trusted"` by default:** browse everywhere, announce only on networks the user trusts (hashed gateway MAC). Face-to-face flows carry addresses in the QR. | SPEC §10.1, THREAT_MODEL A4b |
| 2026-09-25 | **Signed JSON is stored in JCS canonical form** (including `sig`, no trailing newline), and receivers reject anything else, so every hash is reproducible. | SPEC §2.4 |
| 2026-09-25 | **Test vectors come from an independent Rust generator** using iroh's crypto crates (owner-approved direct dependencies). The C# code is tested against them. | SPEC §17.3 |
| 2026-09-25 | **Gossip topics are keyed by a per-audience `topic_key`** in `audience.json`, rotated when members are removed, because iroh-gossip has no per-topic admission hook. Every feed, including chat outboxes and `self`, now has an `audience.json`. | SPEC §7.3, §9.4 |
| 2026-09-25 | **`node` and `storage` devices publish their presence through a presence-only chain of their own**, and `self_upto` moved into self-feed progress documents, so friends no longer see the timing of private actions. | SPEC §3.2, §7.5 |
| 2026-09-25 | **Snapshots reference a manifest blob** instead of listing ops, so they aren't bound by the batch limits. | SPEC §8.1 |
| 2026-09-25 | ~~Merged documents for multi-writer state~~: **superseded** the same day by the primary device (below), after a review found 4 blocking gaps. | — |
| 2026-09-25 | **Primary device** (owner decision): one device (`devices.json` `primary`) signs all shared state. The others request changes through self events and apply removals locally at once. A lost primary is replaced by promotion. | SPEC §3.2.1 |
| 2026-09-25 | **Device claims**: every `devices.json` entry is signed by the device's own signing and endpoint keys over the identity, so a malicious friend can't list someone else's device. | SPEC §3.2 |
| 2026-09-25 | **D9: Microsoft.Data.Sqlite** (MIT) with SQLitePCLRaw (Apache-2.0) for the index, and **D10: Tomlyn** (BSD-2-Clause) for `bitbook.toml`. Owner approved. | TODO 1.11, 1.12 |
| 2026-09-25 | **Freeze as 1.0-rc1, final 1.0 after the Stage 2 integration tests** (owner decision): until then, formats change only to fix implementation-found defects, as errata with test vectors. | SPEC §17.4, TODO 2.18 |
| 2026-09-25 | **Erratum E4:** the primary writes mirror feeds whatever its role (`full` or `node`), and they're accepted from the current or a former primary. Snapshot manifests are held to their signer's role rights, so `node` and `storage` chains can still be snapshotted and pruned. Chains accept batches in any order, linked through either neighbour; the same payload with other bytes is a duplicate, not a fork. | SPEC §3.2, §12.4, §17.4; `BitBook.Core.Manifests` |
| 2026-09-25 | **Materialization choices (TODO 1.10):** a state fork drops both versions and the best remaining one stays in effect (SPEC §7.1: "the previously held document"). Where the spec says "keep the first seen" (equal payloads, different bytes), the lowest file hash is kept, so every node derives the same folder. A snapshot's `origin` is the lowest (feed, signer, seq) that carried the version. A snapshot leaves out a state removal when it lists that path's current version (a path can't be in both, and nothing is lost). **Erratum E5:** an edit's `attachments` are the record's attachments after it (absent means none). | SPEC §6.6, §7.1, §8.1; `BitBook.Core.Feeds` |
| 2026-09-25 | **Tomlyn 2.10.1** pinned (D10, BSD-2-Clause, no dependencies on net10.0), used through its syntax tree only. **Erratum E6:** `bitbook.toml` value ranges; an invalid file stops the daemon instead of being guessed at (a wrong retention value would delete data); unknown keys are kept with a warning; invalid `setting.set` values are ignored; `relays` defaults to none. | SPEC §15; `BitBook.Core.Settings` |
| 2026-09-25 | **Index design (TODO 1.12):** Microsoft.Data.Sqlite 10.0.12 pinned (D9). One `records` table by `kind` instead of one table per kind, so search and deletes have one path. Feeds are replaced whole in a transaction (rows are a pure function of the feed view). The schema is never migrated: another version means a rebuild. Records in two feeds are deduplicated by (author, id), keeping the latest edit, and a delete in any feed hides the record. | `src/BitBook.Index/AGENTS.md` |
| 2026-09-25 | **D11: coverlet.MTP 10.0.1** (MIT, test-only, owner approval) for line coverage; Microsoft's coverage extension was declined for its closed license. It can't enforce thresholds yet, so `build.sh` reads the Cobertura report and fails below 90% for Core. **Rebuild path (TODO 1.14):** `FeedLoader` lives in Core and re-verifies everything from disk, so a folder is never trusted just because it's local. | `build.sh`; `BitBook.Core.Feeds` |
| 2026-09-26 | **Desktop first** (owner decision): the desktop app (Windows, macOS, Linux) is stabilized and released before Android work starts. **One-click friend-group node** (owner decision): TODO 5.10 grows from a node recipe into a shared always-on box with a desktop setup wizard, because RetroShare's lack of offline delivery and hard setup kept it from ordinary users. | TODO 5.10; analysis §12 |
| 2026-10-07 | **Sidecar API shape (TODO 2.1):** the sidecar is the gRPC server and the daemon its parent and client. The endpoint key and a per-launch token go over **stdin**, not the socket, and every call carries the token, because plugins share the OS user (SPEC §11.5, THREAT_MODEL A10). The sidecar keeps no access state across restarts: the daemon replays peers and grants, and until then everything is denied. Blob access is grouped by feed. Downloads land in `.local/staging/`, and the daemon verifies and moves them, staying the folder's only writer. **IPFS** reviewed and not adopted (analysis §11); possible later as an opt-in public-publishing plugin. | `sidecar.proto`; SPEC §11.5 |
| 2026-10-20 | **Network layer (TODO 2.3):** `BitBook.Net` may reference `BitBook.Contracts` (for the generated client), and only its `Sidecar/` folder uses generated types. The transport remembers the wanted configuration and replays it into each new sidecar, rather than callers re-sending after a restart. The in-memory transport ships inside `BitBook.Net` (also useful for a demo mode) and is held to the real sidecar's behaviour by shared contract tests. `Microsoft.Extensions.Logging.Abstractions` 10.0.12 added (part of the approved Hosting family, same version). **Durability rule:** the sidecar commits its store before reporting a blob added or fetched. | `src/BitBook.Net/AGENTS.md` |
| 2026-10-21 | **Daemon (TODO 2.4):** the API socket has no token: GUI and CLI run as the user, and plugins never use it (their own sockets and tokens, plugin-api §5). Each folder's daemon has its own runtime directory (`d-<hash>`), so leftovers there are safely replaced without a portable "is this a socket" test. The core owns the folder lock and releases it after the network stops. `Init` writes `identity/identity.pub` (SPEC §4.1) and the default `bitbook.toml`; `devices.json` and the profile are published with the first batch (TODO 2.7). Unattended unlock (keyring, plaintext) stays with 4.10. **E7:** an invalid `bitbook.toml` leaves the daemon reachable in a failed state instead of exiting. | `src/BitBook.Daemon/AGENTS.md`, ADR-0014 |
| 2026-10-21 | **Invites (TODO 2.5):** outstanding tokens live in `.local/invites.json` (a cache: losing it only voids open invites), keyed by the token text, and a token is used up when presented, even if it has expired, so it can never be retried. Invites need `RUNNING` because they carry the device's current addresses. Lifetime 1 minute to 30 days, 24 hours by default. **E8:** SPEC §9.2 gains exact field rules so every reader accepts and refuses the same invites. | SPEC §9.2; `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-21 | **Friend flow (TODO 2.6):** the folder writer came with 2.6 rather than 2.7, because friend events are self-feed batches; 2.7 adds records, blobs and gossip on top. **Init publishes before it commits the keys**: `devices.json` needs the identity key, which may go offline right after Init, and a crash then leaves feeds without keys (set aside on the next Init) rather than keys without feeds. `main` starts with `mesh: true` (SPEC has no default; mesh only lets audience members fetch from each other what they may already read). **Receiving `UNFRIEND` ends the friendship on that side too** (friendship is mutual; SPEC calls the message a courtesy). An `ACCEPT` or `REQUEST` from someone already accepted is answered again instead of refused, so a friend who lost their state can recover. Friends' device lists are cached in `.local/contacts/` until their main feed is fetched (TODO 2.9); losing `.local/` before then loses the way to reach them, a residual risk. Owed accepts and rejects are retried every minute. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-21 | **Publishing (TODO 2.7):** every own batch is seeded and announced by one observer of the writer, so friend events and audience changes travel exactly like posts. Attachments are copied, never moved (the user's file stays theirs), and hashed while copied, so a file that changes mid-copy can't end up with the wrong hash. At unlock own feeds are re-seeded in the background by re-verifying them (correct but slow for large folders; 2.10 replays grants and can skip unchanged files). A blob store that hashes differently from the batch is logged as an error, never silently accepted. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-21 | **Hand changes (TODO 2.8):** the signed original of a hand-edited file is put back from `.local/originals/` (a content-addressed copy of every small file the daemon writes), because the blob store references files in place and loses them with the edit. Large media is never put back: a changed attachment becomes the new attachment, so nothing is lost. Removed files go to `.local/trash/`, not deleted ("never risk data"; a GUI "empty trash" comes later; THREAT_MODEL A9). Purges are device-local, as SPEC §4.2 says. File-system events are only a trigger: the full verifying check at unlock and every 10 minutes is the guarantee, and a system without inotify instances left still works. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-21 | **Fetching (TODO 2.9, 2.10):** 2.10's grants were built together with 2.9, since fetching can't be tested or used without them. Received data goes through the folder's single writer like own data, except raw media the sidecar places as new files (V7). Of several versions of a state document, the one with the highest `seq` is stored; the loader still resolves forks and tie-breaks when it reads. The index is a cache rebuilt per feed by `FeedLoader`, so every index update re-verifies the feed (correct, slow for big feeds; incremental indexing can come later). A friend's file counts as purged by hand only if the index saw it: media that was never downloaded isn't a purge. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-21 | **Presence (TODO 2.11):** a presence document is published at every start even if nothing moved, because SPEC §3.7 needs a fresh `instance` per run. Presence files are self-verifying (signed and bound to the owner's devices), so the consumer reads them straight from the folder after each indexing of the friend's main feed. Addresses and relays from a friend's presence pass the same rules as an invite's before reaching the network. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-21 | **Mesh (TODO 2.12):** mesh peers are found from the held copy of the friend's `audience.json` (verified again each time: owner, feed, a device's signature), so a device only ever asks or serves people that audience names. Received blobs are re-imported into the store under their feed, which costs a second hash per file; the store is a cache and this keeps grants and contents in step across restarts. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-21 | **Comments (TODO 2.14):** a comment on an own post is written straight into the post's feed (no outbox round trip). Copies are decided from a cheap merge of the own feed's batches (`FeedChains.MergeOwn`), so tombstones are honoured without hashing the feed. The index hides comments and reactions that the post's feed removed, even where the commenter's outbox still carries them: the post's author decides what appears under the post. | `src/BitBook.Daemon/AGENTS.md`, `src/BitBook.Index/AGENTS.md` |
| 2026-10-21 | **Hardening (2.15b):** file-system events stay a trigger only: full checks also wait out the quiet period, a friend's feed is fully checked on any difference from the index, and the record's current text comes from the verified originals cache, never from disk. Sync never fetches a file the index saw and that's now missing: that's a hand removal awaiting the watcher. The daemon host doesn't watch configuration files. | `src/BitBook.Daemon/AGENTS.md`, build skill 22–24 |
| 2026-10-21 | **Pairing (TODO 2.16a):** a claim request is held up to 40 s waiting for the new device's user (below the sidecar's 1-minute reply limit), then answered `not_allowed`, and the existing device asks again until the offer expires; a token bound to another identity or refused is `invalid_token`. The new device publishes the received `devices.json` in its own `main` chain before writing its keys, like Init, so a folder with keys always has its device list. **E9:** the pairing offer's fields were only an example in SPEC §3.5; they're now normative, with vectors. The own device list has one provider (`OwnDevices`) instead of copies cached at unlock. | `src/BitBook.Daemon/AGENTS.md`, SPEC §3.5 |
| 2026-10-21 | **Own-device sync (TODO 2.16b–c):** no protocol change: own devices use `HEADS_QUERY` about the own identity and about each friend. SPEC §3.5 step 7 says the new device then "fetches all feeds as usual", but the self feed's `friend.accepted` carries no device list, so a new device can't verify or reach a friend at first: it fetches the friend's `main` from an own device and takes the newest identity-signed `devices.json` found in its chains (trusted for that signature only), and the contact cache is rebuilt from it, as invariant 3 wants. Another own device's stored batches go through the writer's observers (`FromOtherDevice`), so every service follows them like own batches. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-21 | **Recovery (TODO 2.16d):** without a backup the restored device sends a probe `DEVICE_ANNOUNCE` it never publishes, and signs only after learning the friend's held list (`DEVICES_CURRENT`): a list at a guessed `seq` could win the same-`seq` tie-break and, failing the "keep every entry" rule, make the real history unverifiable. A re-met friend is reached through their invite (`.local/recovery.json`) until their own devices tell their device list. An approved friend serves the account its own held feeds back and grants them to the owner's devices. A new primary continues every audience with a new epoch even when nothing else changed (SPEC §3.2.1); the self feed's keeps epoch 0 (§7.3). The friend list is rebuilt from `main`'s audience only when the self feed has no events at all. | `src/BitBook.Daemon/AGENTS.md`, THREAT_MODEL A16 |
| 2026-10-21 | **Move vs copy (TODO 2.16e):** "copied" pairs the copy as a new device instead of self-signing, because pairing is the only path in the protocol by which the user's other devices learn the new device (the existing device publishes the list); self-signing is 2.16e2. Both answers require the passphrase, so nobody can rebind or discard keys without it. The copied keys and invite tokens are set aside, never deleted ("never risk data"), and never used again. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-30 | **Toolchain:** the owner replaced the conda .NET environment with the apt install (SDK 10.0.403, runtime 10.0.14, `dotnet` on `PATH`). `global.json` stays at 10.0.302 with `latestFeature`, which selects 10.0.403; `build.sh` defaults to `dotnet` on `PATH`. The newer SDK's analyzers accept the existing code. | AGENTS.md → Environment |
| 2026-10-30 | **Duplicate devices (TODO 2.16f):** detection is a head of the own chain this device didn't write, which is a signature by its own key, so only another copy of its keys can cause it. Friends are asked each round for this identity's `main` heads, because a copy that never reached an own device shows up there. On detection the whole network stops ("stop publishing" with nothing half-running), and a marker in `.local/` keeps it stopped across restarts; re-keying reuses the copied-folder path (keys set aside, pair again). | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-30 | **Revocation (TODO 2.16g):** "the owner's devices' receive times" (SPEC §3.2) are the write times of the batch files on the revoking device, which only that device wrote, when it received them. `lost_at` is whole seconds like every RFC 3339 time here, so a batch received in the same second as `lost_at` stays valid only if written at or before it. A device list change re-indexes every feed of that owner: re-indexing only the feed carrying `devices.json` would leave a revoked device's chat messages and `aud-*` posts showing. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-30 | **Own removals stay removed:** a file an own feed's **own chain** added (its records, and records it copied in) is never fetched back by sync: if it's missing, it was removed here, and the watcher turns that into a removal. Checked against the chain's add ops, not the file's origin, because a copied comment's origin names the commenter's outbox. **Catch-up rounds:** while chains of listed own devices are missing, the next round comes within 3 s, for the first 2 minutes after start only, so a recovered device with lost (unrevoked) devices doesn't poll forever. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-30 | **2.16e2 dropped for v1.0:** a copied folder becomes a new device by pairing (2.16e), which every own device and friend learns through the existing device's `devices.json`. Self-signing (also allowed by SPEC §3.7) would reach only friends, through manual approval, and other own devices only after an erratum; it adds nothing users need, so no erratum is drafted. SPEC §3.7 is unchanged: an implementation may self-sign, BitBook doesn't. | TODO 2.16e2 |
| 2026-10-30 | **DHT bootstrap (TODO 2.11b, erratum E10):** presence gains an optional `dht` list rather than the sidecar running its DHT on the endpoint's port, which isn't possible (separate UDP socket). Only IPv4 addresses are paired with the DHT port, since the node listens on IPv4. With the public fallback on, friends' nodes are added to the public servers rather than replacing them, so the DHT always bootstraps; turning the fallback off keeps the IP address from public servers when friends' nodes are known. | SPEC §10.1, §10.3 |
| 2026-10-30 | **Audiences (TODO 2.12b, erratum E11):** the mesh choice is a self event (`audience.mesh`, latest per audience) rather than a field of `audience.created`, so it can change and also covers `main`. An audience without one is mesh-served, as `main` always was. Deleting an audience closes its feed (no members, new epoch and topic key) and keeps what was posted: removing posts is the user's to do, one by one. | SPEC §7.5 |
| 2026-10-30 | **Finding unscanned friends (TODO 2.16d2):** a mutual friend's copy of a friend's `main` only tells where to announce; the device list is still taken only from the friend's own devices after they approve. A wrong or old hint costs nothing but a refused or unanswered announcement, so the rule that a device list is bootstrapped only from own devices or the owner's stays intact. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-11-02 | **1080p copies are H.264 and AAC in MP4** (TODO 3.2): the format every player and both media engines (D4) play. libx264 makes the bundled FFmpeg a GPL build, not the LGPL one 3.1's decision mentioned; that's allowed because BitBook is GPL-3.0-or-later (FFmpeg's GPL is v2-or-later). Videos that already fit aren't re-encoded, so the setting costs nothing for them. | TODO 5.7 |
| 2026-11-05 | **Stage 4 dependencies (owner decision):** QRCoder (MIT) draws invite and pairing QR codes, ZXing.Net (Apache-2.0) reads them from an image or a webcam picture, and Avalonia.Headless.XUnit (MIT) runs GUI tests without a screen. Webcam scanning grabs single frames with FFmpeg (already used for thumbnails), so no camera library is added; without FFmpeg, friends paste the link or open a photo of the code. | `Directory.Packages.props` |
| 2026-11-05 | **GUI foundation (TODO 4.3):** the Material 3 components are classes on Avalonia's standard controls over the Fluent theme (its palette mapped to the tokens), not a full set of `ControlTheme`s: the same look with far less template code (ADR-0013 update). Icons are 24×24 geometries behind resource keys; Material.Icons.Avalonia (approved in D7) can replace them in one file. GUI tests use Avalonia.Headless directly (`HeadlessUnitTestSession`), because Avalonia.Headless.XUnit 12.1.3 needs xunit.v3 3.x and the repo runs 4.0. Anything a phone head needs too (pickers, launcher, clipboard, QR decoding) is built on Avalonia's own services in `BitBook.App`, so a head adds only what's truly its own. Avalonia's decoder throws on bytes that aren't a picture, so files are sniffed first (`PictureFormat`). | `src/BitBook.App/AGENTS.md`, ADR-0013 |
| 2026-11-05 | **SPEC 1.1 (MINOR):** the theme mode is the shared setting `ui.theme` (DESIGN.md §3 asks for it to sync). Compatible: a 1.0 daemon keeps the unknown `[ui]` table and ignores a `setting.set` for a key it doesn't share. | SPEC §15, §17.5 |
| 2026-11-05 | **GUI flow tests (TODO 4.4–4.9):** the GUI is tested end to end by driving its real view models and `DaemonConnection` against real daemons (`GuiFlowTests`), on a single-threaded loop installed as the synchronization context, as the app's UI thread is. Only the platform is faked. A thread-pool harness showed duplicate rows that the app can't have, so the loop is part of the test design, not a convenience. | `tests/AGENTS.md` |
| 2026-11-05 | **Fix found by the GUI flow tests under double load:** `FeedIndexer` could index an own feed in the middle of a write, so a just-edited profile vanished from the index for a moment (`GetProfile` answered not found). It now waits out a write in progress and reads again after one that overlapped, as the folder watcher already did (`FeedWriter.Version`). | `src/BitBook.Daemon/AGENTS.md` |
| 2026-11-05 | **Daemon API 3:** `Status.disk_free_bytes`/`disk_low` and `DeviceInfo.last_seen`, for the "disk nearly full" warning (4.8) and the devices list (4.9). Last seen comes from the newest verified presence document of each own device, which every device already publishes. | `daemon.proto` VERSIONS |
| 2026-11-05 | **CLI (TODO 4.2):** commands follow what people do (`invite`, `accept`, `approve`, `post`, `chat`…), not the RPC names. Passphrases are always asked for (no echo) or piped on stdin, never arguments (they'd show in the process list). Exit codes separate "the daemon refused" (1) from "no daemon" (3), so scripts can start one. | `src/AGENTS.md` |
| 2026-11-04 | **Settings and backups through the API (TODO 4.1b):** retention, storage and media settings apply at once, network and unlock ones at the next unlock (restarting the network from inside the daemon would mean keeping the device secrets past a stop, which isn't worth the risk). A shared setting can only be changed while running: written only to `bitbook.toml`, it would be overridden by the self feed's older value at the next unlock. A backup holds the feeds, the settings and the contacts (friends' public device lists and addresses, so a restored device reaches them at once), and nothing of `identity/`: a restore makes new device keys from the recovery phrase, and a device's keys never run twice (invariant 4). It's taken while the daemon runs; a file written meanwhile may be missing, and friends supply it after a restore. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-11-03 | **Large downloads (TODO 3.8):** a hash sequence's parts ask the providers in a new random order each (`Shuffled`, as V5d did), so they spread over every friend who holds the file; before, every part went to the first that answered. A raw file keeps the daemon's order (the author's devices first: only they are sure to hold a new file). A download is stopped only when it stalls, never for its total time (it was 10 minutes for a hash sequence, which a 4 GB file over a slow link can't meet). The daemon soak is opt-in (`./build.sh soak`): it writes about nine times the file's size and takes many minutes, while the real-sidecar tests in `./build.sh` keep a photo and a 260 MiB file. | `src/BitBook.Daemon/AGENTS.md`, `native/bitbook-net/AGENTS.md` |
| 2026-11-03 | **Progress events (TODO 3.7):** one event per download, carrying its post's and its friend's totals, rather than three event kinds: a client keeps no state to show any of the three. Reports are throttled to 4 a second per file, but start, provider change and end always go out. Only files fetched as blobs of their own are tracked; records and state documents are small and arrive in one piece. Uploads aren't reported: the sidecar doesn't track what it serves, and nothing in v1.0 needs it. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-11-03 | **Author snapshots (TODO 3.6):** only `full` devices snapshot (other roles' chains carry only their own documents, SPEC §3.2). A device prunes only its own chain, and only below its **previous** snapshot, so friends a little behind still follow batch by batch. Batches are small, so pruning saves little space: it's mainly about readers not walking long chains. A reader starts from a snapshot when it holds nothing of that chain, or when the batch before the snapshot can't be fetched. Otherwise it fetches the history, so forks stay detectable wherever history is available. Self-feed compaction (`state.json`, progress documents, pruning events) moved to 4.10a: it's optional, and pruning waits on node devices. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-11-02 | **Thumbnails by FFmpeg for images and videos** (owner decision, TODO 3.1): one external tool, no new library. FFmpeg is already needed for video, and installers will carry an LGPL build. SkiaSharp (in-process for images) and ImageSharp (its licence isn't clearly GPL-compatible) were the alternatives. Only the user's own attachments are given to FFmpeg, as they post, never friends' files, so it doesn't parse untrusted input from the network. Without FFmpeg, posts go out without thumbnails. | `src/BitBook.Daemon/AGENTS.md` |
| 2026-10-31 | **SPEC 1.0 (TODO 2.18):** the review against the implementation found seven spec defects, fixed as errata E12–E18 (no bytes changed), so the vectors stay as they are; their `meta` keeps naming 1.0-rc1, whose bytes they fix. A chat outbox's `audience.json` is single-writer (E12), because any device starts a chat and the document never changes. New fixed limits (E15): 256 devices per person (revoked ones included) and 1024 own feeds (`main`, `self`, audiences and one per chat partner, so about a thousand people chatted with), because `HEADS` must fit the 1 MiB message. Raising either later is a major version. §17.1 versions after 1.0: PATCH (wording), MINOR (compatible additions under `format: 1`, as E10 and E11 were), MAJOR (`format: 2`). Spec-conformant behaviour the code lacks went to 3.0 rather than holding the freeze, because the spec text, not the code, is what freezes. | SPEC §17.1, §17.4 |
| 2026-10-30 | **Real-network tests (TODO 2.17):** the real-sidecar scenarios run in `./build.sh` (about a minute) rather than a separate soak target, because the exit criterion asks for them in CI. They bind to loopback with no relays, DHT or mDNS, so they need no network access and can't be affected by a firewall. The in-memory suite keeps the bulk of the scenarios: it's fast and deterministic. | `tests/AGENTS.md` |
| 2026-09-24 | **Toolchains:** .NET in `/opt/anaconda3/envs/dotnet`, Rust 1.97.1 in `/opt/anaconda3/envs/rustvenv` (no `rustup`, pinned via `rust-version`). | AGENTS.md → Environment |
| 2026-09-24 | **D1:** keep iroh-blobs 0.103 (V5/V7 evidence), with the soak suite as regression gate. | ADR-0009 |
| 2026-09-24 | **Test-only dependency** `futures-lite =2.6.1`, approved by the owner (already an iroh dependency). | native/bitbook-net/Cargo.toml |
| 2026-09-24 | **DOX children:** a subfolder gets its own `AGENTS.md` only when it's a durable boundary with its own rules. | AGENTS.md → Child DOX Index |
| 2026-09-24 | **GUI design:** Material 3 with BitBook design tokens (tokens only in views), seed `#00696B` (proposed and changeable), Material.Avalonia, adaptive size classes, calm UX (chronological, no autoplay). | DESIGN.md, ADR-0011 |
| 2026-09-24 | **Media:** in-app audio and video with our own Material controls over the video. The engine (libmpv or LibVLC) is decided by V13. | DESIGN.md §7, ADR-0012 |
| 2026-09-24 | **C# style:** no `var` (enforced as a build error), XML docs, TDD, dependency injection. Parallelism never bypasses the single writer. | AGENTS.md → Conventions |

## Progress log

| Date | Entry |
|---|---|
| 2026-09-24 | Feasibility analysis finalized. SPEC.md draft 0.1, CLAUDE.md and TODO.md created. Next: P1 (license decision). |
| 2026-09-24 | P1 done (GPL-3.0-or-later). P2: git initialized on `main` with `.gitignore` and `.gitattributes`, and all files staged. Initial commit pending. |
| 2026-09-24 | SPEC draft 0.2: multi-device pairing, self feed, recovery, move-vs-copy and duplicate detection. TODO tasks V11, 1.7a, 2.16a–g and the GUI/CLI device flows added. |
| 2026-09-24 | UI decision: Avalonia kept over MAUI, with a mobile-ready structure. Task 4.3 split into 4.3a–e. Docs updated. |
| 2026-09-24 | Pre-development verification (P0.5): all cross-references resolve, and all 11 SPEC open items map to tasks. Environment checked: .NET 10 SDK present, **Rust missing (P6 blocked)**. SPEC draft 0.3 fixes the invitee's `FRIEND_ACCEPT` being dropped as unknown, and binds connections to device lists. `AGENTS.md` created (DOX). Plugin tasks added (V12, D2, D3, 4.13–4.19). The owner's working agreements are recorded. |
| 2026-09-24 | Rust 1.97.1 is available (P6a). D2 decided (plugins must be GPL). Development is local only (P3 waiting). DOX child-doc rule recorded. **P2 done: initial commit on `main`, `develop` created.** Next: P4, P5, P6 on feature branches. |
| 2026-09-24 | **Stage P done**, on `feature/*` branches merged into `develop`: P4 README, P5 .NET skeleton (12 projects, strict rules, architecture tests), P6 Rust sidecar workspace (exact iroh pins, `Builder::empty()` confirmed at compile time), P7a `build.sh`, P9 ADR-0001–0008, and P8 DOX children plus the `bitbook-build` skill. `./build.sh` is green: .NET has 0 warnings and 10 of 10 tests pass, and Rust is clippy-clean with 4 of 4 tests. P3 and P7b wait on the public repository. |
| 2026-09-24 | P10: `DESIGN.md` draft 0.1 (Material 3, tokens, seed `#00696B`, adaptive layout, components, in-app media, screens, accessibility). ADR-0011 and ADR-0012 added. TODO gains V13 (media engine spike), V14 (theme spike), D4, 4.3f–g and 4.6a–b. Owner install for V13: `libmpv2`, and `libvlc5` + `vlc-plugin-base`. |
| 2026-09-24 | Stage 0 started. S0.1–S0.4 done: research notes (p2panda, Bailiwick, SSB) and THREAT_MODEL.md draft 0.1. Bailiwick confirms iroh-docs sync problems, which validates our own protocol. The threat model found 2 spec issues (pairing-code digits, no friend confirmation code) and 4 requirements for S0.8. |
| 2026-09-24 | S0.6 prototype (no-n0 endpoint, friends-only access at 3 levels) and V1 ✅, V9 ✅. Found: iroh 1.2's `after_handshake` hook is the right enforcement point; `Builder::empty()` needs `presets::Minimal` to bind; **the DHT's default bootstrap uses 4 public third-party servers** (for V4/V2). S0.6's relay part waits on S0.5. |
| 2026-09-24 | V5 ✅ (4 GB: fallback, 10× resume, 2× SIGKILL recovered byte-exact, 128 parallel parts), V7 ✅ (in-place storage, tamper detection), V10 ✅ (NSec + Geralt + Blake3, official vectors), **D1 decided** (ADR-0009). `./build.sh soak` added. D5 (crypto dependency approval) opened. |
| 2026-09-24 | V4 ✅ (live DHT, IP never published, cold lookup 8–9 s, **public bootstrap servers found** → D6), V8 ✅ (150 peers, median 1.5 ms; **gossip best effort**, so periodic `HEADS_QUERY` anti-entropy is required). |
| 2026-09-24 | V11 ✅ (machine binding refined with a per-profile installation ID), V12 (Linux sandbox proven with bwrap: folder and network blocked; Windows feasible; macOS uncertain). |
| 2026-09-24 | V14: colours from `#00696B` pass WCAG AA (26/26), derived high contrast passes AAA. **Material.Avalonia is Material 2**, so there'll be a custom Material 3 theme (ADR-0013, +3–4 weeks in Stage 4). docs/design/color-tokens.md committed. D7 (UI dependency approval) opened. |
| 2026-09-24 | S0.7 and S0.8 done: **SPEC draft 0.4** (§12 final encryption, KEM keys, friend code, anti-entropy, DHT bootstrap through friends, local API access, tie-breaks, compaction). THREAT_MODEL draft 0.2. Spec freeze blocked only by V2 (capture) and S0.9 (test vectors, which needs D5). |
| 2026-09-24 | S0.11: effort re-estimated at 14–22 months solo, or 8–11 months for a team of 2–3. **Stage 0 status:** everything that can be done on this machine is done. The rest waits on the owner (infrastructure, installs, dependency approvals). |
| 2026-09-25 | Install list rewritten for conda (Debian 13 apt only for libVLC). **V2 switched to `strace`** (on conda-forge; `tcpdump` isn't), and its harness is ready (`tests/v2_trace.sh`, with a positive control). **D3 drafted** (docs/design/plugin-api.md, ADR-0010), pending the macOS decision. SPEC §6.1 gains `generator`. |
| 2026-09-25 | Owner decisions recorded (D3 macOS, D5, D6, D7). All installs done and verified (strace 7.2, libmpv 2.5, libvlc 5, the aarch64 target, zig 0.16, cargo-zigbuild). S0.5, V6 and hardware runs deferred to the end. V2 running. |
| 2026-09-25 | **V2 ✅ PASS** (no n0 traffic in 600 s; harness DNS bug fixed; mutation test). SPEC §17.2 item 7 resolved. New THREAT_MODEL A4b (mDNS announces the endpoint ID) and owner decision D8. **V3 partial:** the sidecar and the full-stack example cross-compile for `aarch64-unknown-linux-gnu` (glibc ≥ 2.34). |
| 2026-09-25 | **V13 ✅**: both engines overlay our controls; **libmpv recommended** (GPU render into Avalonia's surface, about half of LibVLC 3's CPU; LibVLC 3's callbacks force software decoding). Found: synchronous mpv property reads stall rendering, the default scaler saturates integrated GPUs at 4K60 (`profile=fast` fixes it), conda's libmpv lacks EGL (no zero-copy) and clashes with the system fontconfig. New skill `bitbook-media`. D4 awaits owner confirmation. |
| 2026-09-25 | **D4:** libmpv confirmed (ADR-0012 Accepted). **D8:** mDNS browses everywhere and announces only on trusted networks (hashed gateway MAC); SPEC §10.1/§15, THREAT_MODEL A4b and DESIGN updated. The spec freeze now waits only on S0.9. |
| 2026-09-25 | **S0.9 ✅** test vectors (30 files, an independent Rust generator, OpenSSL cross-check, reproducibility check in `./build.sh`). The vectors exposed six spec gaps, now fixed: bech32m had no version-prefix rule, derive inputs weren't specified as raw bytes, signed JSON had no storage form (hash chains depended on formatting), the integer range was missing, `last_snapshot` had no value before the first snapshot, and a stale sealed-box primitive was still listed. The BIP39 word list was downloaded (owner-approved) and verified. |
| 2026-09-25 | Pre-freeze review of SPEC 0.4 (an independent full read against the test vectors): **not ready to freeze**. 22 findings (11 security, 6 contradictions, 5 missing definitions) plus lower-severity items, tracked as TODO S0.12. Findings 1, 3, 5, 13 and 16 were re-checked against the text. |
| 2026-09-25 | **SPEC draft 0.5**: all S0.12 findings fixed (role rights, storage isolation, presence binding and key uniqueness, strict signatures, feed binding, per-audience gossip topic keys, tombstones, fail-closed revocation, the exact YAML subset, comment verification, later-wins reconciliation, snapshot manifests, message shapes and feed discovery, `state.json` and progress documents, format constants, kinds and paths, key-file variants, §12.3 edge cases). Test vectors regenerated (42 files, 12 invalid). THREAT_MODEL 0.3. |
| 2026-09-25 | Two confirming re-reviews of draft 0.5 found that patching "several devices replace one document" kept creating races. **Changed the model:** `devices.json`, `audience.json` and `keys/<epoch>.json` are now **merged documents** (per-entry last-writer-wins by self-event ULIDs, revocation as a join, epoch `key_id`s). Revoked-signer items are valid only with an attestation time ≤ `revoked.at` (`added` in manifests and `state.json`). Vectors: 45 files, 15 invalid. |
| 2026-09-25 | **S0.13 ✅** primary-device model (owner decision) replaces merged documents. Also chain-`origin` revocation, device claims, monotonic event ULIDs and version-vector pruning. Vectors: 47 files, 17 invalid. |
| 2026-09-25 | Fifth review (primary model): 8 precise gaps, all fixed. `former_primaries` in `devices.json`, node chains may carry shared-state ops, the `devices.json` convergence duty, claims only after code confirmation, a primary-only mirror feed with `readers.json`, an explicit audience fold, comment revocation by outbox `origin`, and byte-wise member sorting. Vectors: 47 files. |
| 2026-09-25 | **S0.10 ✅ SPEC 1.0-rc1** (owner decision): frozen as a release candidate after five review rounds. Errata process in SPEC §17.4, and the final 1.0 is TODO 2.18. **Stage 0 is complete** (the relay, real-network and hardware runs are deferred to before Stage 6). |
| 2026-09-25 | **Stage 1 started.** 1.1 and 1.2 ✅ (NSec 26.4.0 and Blake3 3.0.2 added, D5). 40 Core tests match the Rust-generated vectors byte for byte, and libsodium's strict verification rejects both signature traps. Erratum E1 (SPEC 1.0-rc2): `readers.json` gets the tag `bitbook/v1/readers`. |
| 2026-09-25 | 1.3 ✅ signed JSON and signed Markdown. The C# writer reproduces the Rust generator's records byte for byte, and randomized mutation tests are in place for both parsers. 77 Core tests. |
| 2026-09-25 | 1.4 ✅ key files and the recovery phrase. The independent Argon2id vector exposed NSec hashing string passphrases as UTF-16, which would have broken key files across implementations. Erratum E2 (SPEC 1.0-rc3). The `src/BitBook.Core/AGENTS.md` child contract was created. |
| 2026-09-25 | 1.5 ✅ device lists: claims, revocation, successor, tie-break and merge rules. The last deferred invalid vector (a copied foreign device) is now rejected. |
| 2026-09-25 | 1.6 ✅ record models, contextual validation and the writer. |
| 2026-09-25 | 1.7 ✅ state documents and resolution rules (single writer, fork, primary selection with former primaries). |
| 2026-09-25 | 1.7a ✅ self-feed fold and compaction. Property tests plus mutation checks: each compaction safeguard has a test that fails without it. |
| 2026-09-25 | 1.8 ✅ folder layout and path rules. Erratum E3 (SPEC 1.0-rc4): mirror ciphertext paths are hex, because `blake3:` would put a colon in Windows paths. |
| 2026-09-25 | 1.9 ✅ batches, heads, snapshots, chains and role rights. Erratum E4 (SPEC 1.0-rc5): the primary writes mirror feeds whatever its role, and snapshots are held to their signer's rights. |
| 2026-09-25 | 1.10 ✅ feed merge, state resolution and record views; the vector feed reproduces its own snapshot. Erratum E5 (SPEC 1.0-rc6): an edit's attachments are the record's attachments after it, so an edit can remove the last one. |
| 2026-09-25 | 1.11 ✅ `bitbook.toml` settings on Tomlyn 2.10.1. Erratum E6 (SPEC 1.0-rc7): value ranges, refuse-to-start on invalid files, unknown keys kept. |
| 2026-09-25 | 1.12 ✅ SQLite index with FTS5, rebuild and folder reconciliation; `BitBook.Index.Tests` added. |
| 2026-09-25 | 1.13 ✅ chain property tests and structure-aware fuzzing (re-signed mutations reach the typed parsers). Stage 1 tasks are all done; the exit criterion still needs the Core coverage measurement. |
| 2026-09-25 | 1.14 ✅ `FeedLoader` rebuilds feeds from the folder, verifying everything; the index rebuilds from a folder to identical content. coverlet.MTP (D11) gate in `build.sh`: Core 92.6%. **Stage 1 complete; its exit criterion is met.** Next: Stage 2. |
| 2026-09-26 | Plan: desktop first, Android after (owner). TODO 5.10 becomes the one-click friend-group node. |
| 2026-10-07 | 2.1 ✅ `sidecar.proto`. SPEC §11.5 says how the sidecar is launched and authenticated (a clarification, no format change). |
| 2026-10-21 | 2.4 ✅ the daemon host, its API on a private socket, the folder lock, identity creation and unlock. Erratum E7 (SPEC 1.0-rc8). |
| 2026-10-21 | 2.5 ✅ invites: the URI format, the daemon's single-use token store and its API. Erratum E8 (SPEC 1.0-rc9). |
| 2026-11-05 | 4.2 ✅ the `bitbook` command line does everything: set up or join an account, invite and approve friends, post, comment, chat, manage audiences and devices, change settings, back up. Next: 4.3, the GUI foundation. |
| 2026-11-05 | 4.3 ✅ the GUI foundation: an adaptive Material 3 shell with every screen's first version (timeline, post, composer, chats, friends, invites, audiences, me, devices, settings, sync, onboarding, unlock, the §3.7 prompts), the desktop head (starts the daemon, webcam QR, tray), and headless GUI tests that render each screen at phone, tablet and desktop widths. The theme mode syncs between devices (SPEC 1.1). Next: 4.4, onboarding. |
| 2026-11-05 | 4.4–4.9 ✅ the GUI does everything people do: start an account (or join, or restore), meet friends, post with photos to an audience, comment, react, edit, delete, chat with attachments, follow sync and its warnings, change settings and manage devices. End-to-end tests drive the real view models against real daemons; they found the GUI not refreshing open comments, edits, sent messages and read badges, the onboarding losing its place while the daemon started, and the audiences page without member switches, all fixed. Next: 4.11 and 4.12, then 4.10, the media player and plugins. |
| 2026-11-04 | 4.1 ✅ the daemon's API is complete for the CLI and the GUI, and versioned: a client can tell what a daemon speaks, and a change can't slip in without a new version. Next: 4.2, the CLI. |
| 2026-11-04 | 4.1b ✅ settings can be read and changed through the API (and shared ones follow you to your other devices), the passphrase can be changed, and the folder can be backed up for a restore. Next: 4.1c (versioning). |
| 2026-11-04 | 4.1a ✅ the API can now show one post, search, track what's read across your devices, show profiles, say when each friend was last synced, and list every sync warning. Next: 4.1b (settings, passphrase, export). |
| 2026-11-03 | 3.8 ✅ **Stage 3 done.** A 4 GB video now reaches three friends between real daemons, while friends go offline and come back and one device crashes mid-transfer. The last friend gets it from two others at once, and every copy is exact. On the way it found that photos never arrived between real daemons (now fixed and tested). Next: Stage 4, the applications. |
| 2026-11-03 | 3.7 ✅ progress events: a client sees each download of a friend's photo or video as it happens: how far along it is, for the whole post and for that friend, from which device (and whose), and whether it's direct or through a relay. Next: 3.8, the soak tests. |
| 2026-11-03 | 3.6 ✅ author snapshots: every 30 days (by default) a device sums up each of its feeds in one snapshot and drops its own older history, keeping one interval. A new friend, or one far behind, starts from the snapshot and gets everything. Next: 3.7. |
| 2026-11-03 | 3.6 (part) ✅ retention and the disk cap: friends' posts and media older than the retention period leave this device and aren't fetched again; over the disk cap, friends' oldest media go first. Your own posts are never touched. Next: author snapshots. |
| 2026-11-02 | 3.5 ✅ media policy: a file over the download limit is fetched when asked (`FetchMedia`, with each attachment's state in the timeline). Downloads always leave 1 GiB free. A friend who floods your folder (over 10 GiB per feed, or 600 batches an hour) is paused, and you're told. Next: 3.6. |
| 2026-11-02 | 3.4 ✅ seeding window: a friend's large file is kept twice (the file, and its parts for mutual friends) only for 14 days; then the parts go and the file stays. Next: 3.5. |
| 2026-11-02 | 3.3 ✅ large files: a 260 MiB attachment now crosses between two real daemons in a test, end to end. The test found that a device restarted before its first sync couldn't find its inviter without a DHT or relay; the invite's addresses are now kept. Next: 3.4. |
| 2026-11-02 | 3.2 ✅ with the downscaling setting on, larger videos are posted as 1080p MP4 copies; the user's own file is never touched. Next: 3.3. |
| 2026-11-02 | 3.1 ✅ thumbnails: photos and videos get a small WebP preview, made by FFmpeg when they're posted. Friends always fetch it, even when the file waits for them to ask. Next: 3.2. |
| 2026-11-02 | 3.0 ✅ the SPEC 1.0 review's code follow-ups:
- **Forks and conflicts** are set aside in `.local/quarantine/sync/`, and the user is warned once (a new `sync_warning` event).
- **Copied comments** must belong to their feed. A copied delete removes the comment. A reassembled large file must match its record's `file_hash`.
- **Device lists:**
  - each version is checked against the one before it
  - one device can't be in two people's lists
  - lists are merged before signing
  - two devices that signed apart are warned and offered `MergeDevices`
  - revocation goes by receive times, not file dates
- **Sync:** gossip bootstraps through mutual friends. Own devices ask for feeds an answer left out.

The double-load flake in the hand-change tests was the inotify limit, not a race. Next: 3.1. |
| 2026-11-02 | Disk clean-up (owner: "the repo has become 6 GB"): it was all rebuildable build output, mostly old Rust artifacts and the incremental cache. The sidecar's debug profile now keeps line tables only, optimizes dependencies lightly and keeps no incremental cache: a full build leaves ~2.6 GB (the Rust part 1.5 GB, was 3.6 GB). Leftover scratch from an interrupted test run was removed. |
| 2026-10-31 | 2.18 ✅ **SPEC 1.0 is final.** Four reviews of the spec against the code: seven spec defects became errata E12–E18, and the code now follows the spec where it didn't. Two fixes close access gaps: a friend's storage device was told which posts exist, and a revoked device could get back on a friend's allowlist. Further fixes: how received state documents are chosen, revoked devices' records, copied comments checked before writing, invalid shared settings, and asking two readers per round. Planned follow-ups are 3.0. **Stage 2 is complete** except 2.2b and 2.4b (Windows and macOS, with 5.3). Next: 3.0. |
| 2026-10-30 | 2.17 ✅ real daemons with real sidecars: the five-node script with mesh delivery while the author is offline, multi-device, recovery and revocation, duplicates; plus anti-entropy without gossip, unfriending on a non-primary, undoing a stolen device's requests, a primary handover and forks. Next: 2.18 (the final SPEC 1.0 freeze). |
| 2026-10-30 | 2.16d2 ✅ after a recovery, friends nobody scanned are found through mutual friends and approve the device. Next: 2.17 (real daemons and sidecars). |
| 2026-10-30 | 2.12b ✅ audiences: create, delete, members and the mesh choice, from any device (E11, SPEC 1.0-rc12). Next: 2.16d2. |
| 2026-10-30 | 2.11b ✅ DHT bootstrap from friends (E10, SPEC 1.0-rc11). 2.16e2 dropped for v1.0. Next: 2.12b (audience management). |
| 2026-10-30 | 2.16g ✅ revocation: a lost device's later posts and messages disappear everywhere, its earlier ones stay, and it can't reach anyone. Next: 2.16d2. |
| 2026-10-30 | 2.16f ✅ duplicate-device detection (2.11c with it): the device stops, stays stopped, and re-keys by pairing. Docs follow the apt .NET install. Next: 2.16g (revocation). |
| 2026-10-21 | 2.16e ✅ moved or copied folders: "moved" rebinds and unlocks, "copied" sets the original's keys aside and pairs as a new device. 2.16e2 (self-signing a copy) recorded. Next: 2.16f (duplicate-device detection). |
| 2026-10-21 | 2.16d ✅ recovery from the recovery phrase, with or without a folder backup; friends approve the restored device and serve its history back. 2.16d2 (reaching friends nobody scanned) recorded. Next: 2.16e (move vs copy). |
| 2026-10-21 | 2.16b–c ✅ own devices sync each other: self feed, every own feed and chat outbox, friends' feeds; a new device bootstraps friends' device lists; friends learn new devices. Next: 2.16d (recovery). |
| 2026-10-21 | 2.16a ✅ pairing: offer and pair code in Core (E9, SPEC 1.0-rc10), the new device's `JoinSession`, the existing device's `DeviceAdder`, `OwnDevices`, the API. Next: 2.16b (self-feed sync between own devices). |
| 2026-10-21 | 2.15b fixes. **2.15 was merged with a failing build** (a command chain carried on past `build.sh`'s failure; now in the build skill). Stress runs under double load then found real races, all fixed: a friend's file removed by hand could be fetched again before the purge was decided; the watcher could take a half-saved file for the person's edit, and read a just-changed edit file as the record's current text; a changed file in a friend's feed could escape the quick check; the loader threw when a file vanished mid-read; the indexer gave up on such a feed. ASP.NET's config watching used inotify instances for nothing (now off). Several tests waited on the wrong signal. 10/10 double-load runs and `build.sh` green. |
| 2026-10-21 | 2.15 ✅ edits and deletes from the app: posts, messages, comments and reactions; changed attachments and deleted media leave everyone's copy. |
| 2026-10-21 | 2.14 ✅ comments and reactions: travel through the outbox to the post's author, are copied into their feed with the commenter's device list, and so reach everyone who sees the post, verified. The author can remove them for good. |
| 2026-10-21 | 2.13 ✅ chats: two outboxes per friendship, one conversation, readable only by the two people, never passed on. |
| 2026-10-21 | 2.12 ✅ mesh: friends who may both read a feed share it with each other, so a post reaches you through a mutual friend while its author is offline. Someone outside the audience gets nothing. Audience management and the mesh choice recorded as 2.12b (with a SPEC gap). |
| 2026-10-21 | 2.11 ✅ presence: devices publish where they can be reached (friends only), at every start and on moves at most every 5 minutes; friends' presence becomes address hints and relays. Two gaps recorded: DHT bootstrap from friends (2.11b) and duplicate-device detection (2.11c). |
| 2026-10-21 | 2.9 + 2.10 ✅ receiving friends' feeds: heads by query, by gossip and every 5 minutes, verified batches and files, media by policy, the index and a timeline; grants follow audiences. The tests caught received files being written into the own feed before any data was at risk. |
| 2026-10-21 | 2.8 ✅ file watcher: hand edits and deletes in own feeds become signed edits and deletes, friends' files removed by hand become local purges, and everything else is put back. Nothing is ever deleted outright. |
| 2026-10-21 | 2.7 ✅ publishing: posts with attachments become signed records, batches, blobs and gossip announcements; files over 256 MiB are hash sequences, and the loader now verifies them (a real defect, fixed). |
| 2026-10-21 | 2.6 ✅ friend flow: two daemons become friends face to face, with requests, approval codes, retried accepts, rejection, removal and blocking. Init now publishes the first batches. Fixed the friends' feeds path (`feeds/peers/`). |
| 2026-10-21 | Disk clean-up (owner request): the repo was ~21 GB, almost all Rust build output and test leftovers. `cargo clean`, sidecar tests now delete their scratch (`tests/common::Scratch`), and dependencies build without debug info: a full build now leaves ~4 GB. |
| 2026-10-20 | 2.3 ✅ `BitBook.Net`: the supervised sidecar transport with replay, and a contract-tested in-memory transport. A kill-and-restart test found and fixed a sidecar durability bug (store commit before success). |
| 2026-10-20 | 2.2 ✅ production sidecar (ADR-0014), D12 added. The V2 trace on the production node: no n0 traffic, no mDNS announcement on untrusted networks. 2.2b (Windows pipe, macOS and Windows gateway) waits for the CI matrix. |
