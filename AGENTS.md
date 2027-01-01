# AGENTS.md

Root work contract (DOX rail) for BitBook, for AI agents and humans. `CLAUDE.md` imports this file.

## What BitBook is

A FOSS (GPL-3.0-or-later), private, friend-to-friend social network. Each user's social life lives in **one folder** of Markdown files and media (Logseq-style). It's synced **peer to peer** between friends who met face to face, with **no central server**.
- v1.0 is a desktop product for Windows, macOS and Linux: an Avalonia GUI and a CLI, both talking to a background daemon, plus out-of-process C# plugins.
- The UI is structured so a later Android phone and tablet app can reuse it.

**Status:** Stages P, 0, 1, 2, 3 and 4 are done (the infrastructure tests are deferred to before Stage 6). Stage 5 (hardening) is in progress (5.1, 5.2, 5.4, 5.5 and 5.11–5.44 and 5.46 done; parts 5.3a, 5.6a, 5.7a, 5.7b, 5.7d–f, 5.9a and 5.10a–c). The spec is **1.6** (1.0 final 2026-10-31 with errata E1–E18; 1.1 adds the shared `ui.theme` setting; 1.2 makes audience feeds start at epoch 1 and keeps `storage` devices out of epoch keys; 1.2.1 clarifies which revocations start an epoch; 1.3 adds seen addresses and introductions, §9.5; 1.3.1 says what a profile `avatar` is and keeps it through retention; 1.4 adds `storage.trash_months`; 1.5 says how storage devices and their owner find each other; 1.5.1 settles the local limits of the security pass; 1.5.2 how a storage device follows its owner's device list, and a new primary goes on from its predecessor's mirrors; 1.5.3 that the networking library tells nobody but friends this device's addresses; 1.6 adds `news`, so a first message arrives at once): every change follows SPEC §17.1. Work follows [TODO.md](TODO.md).

## Documents: read before changing anything

| File | Role |
|---|---|
| [feasability_analysis.md](feasability_analysis.md) | **Why.** Decisions, alternatives, verified facts about Iroh, risks. |
| [SPEC.md](SPEC.md) | **What.** Normative node-to-node formats and protocol (`format: 1`, `bitbook/1`). The spec wins over the code. |
| [TODO.md](TODO.md) | **When.** The step-by-step plan, the current focus, the decisions log and the progress log. |
| [DESIGN.md](DESIGN.md) | **How it looks and behaves.** GUI design: Material 3, design tokens, adaptive layout, components, media, screens, accessibility. |
| [THREAT_MODEL.md](THREAT_MODEL.md) | **What we defend against.** Assets, adversaries, protections, residual risks. Update it when the protocol or architecture changes. |

## Architecture in brief

```
Avalonia GUI (C#) ─┐                                  ┌─► bitbook-net sidecar (Rust)
CLI (C#)          ─┼─► bitbookd daemon (C#) ──gRPC────┘   iroh 1.7.0, iroh-blobs, iroh-gossip, DHT + mDNS
Plugins (C#,      ─┘   sync engine, index, identity,
 own processes)        media, retention, plugin host
```

- **The daemon is the core.** It's the only writer of the folder and the SQLite index, with one narrow exception: the sidecar places a fetched **raw** blob (already verified, because its hash is its file hash) as a **new** file at the path the daemon names, never overwriting and never outside the folder (V7, `sidecar.proto` WRITES). The GUI, CLI and plugins are gRPC clients. The GUI never shells out to the CLI.
- **The sidecar is thin.** It handles networking only: connections, allowlist and ACL enforcement, blobs, gossip and lookup. **All social and sync logic stays in C#.**
- `INetworkTransport` is the boundary between the daemon and the sidecar. Keep Iroh types out of the rest of the C# code.
- **Plugins run out of process** (analysis §9.1). They talk to the daemon through the versioned plugin API (`plugin.proto`), with user-granted permissions.

## Invariants: never break these without a SPEC change

1. **Single writer.** Each feed is written only by its owner's devices, and each device has its own batch chain.
2. **Content records are immutable.** Records are never edited in place, and edits and deletes are new records. Only state documents (`devices.json`, `audience.json`, presence, `profile.md`) are replaced, by a higher `seq`.
3. **The folder is the truth.** `.local/` (blob store, `index.db`, `friends.json`) is a disposable cache and must always be rebuildable from the feeds. Private state (friends, audiences, read markers, shared settings) lives in the **self feed**, as an event log that only own devices can see.
4. **One set of device keys per running device.** Never reuse device keys across two running machines. Adding a device means pairing, not copying the folder. Moving vs copying is detected (SPEC §3.7).
5. **Verify everything.** Signatures, hash chains and hashes are checked before anything is written into the folder. Invalid data goes to `.local/quarantine/`.
6. **Friends-only, fail closed.** Unknown or `None` endpoint IDs are rejected, except the few allowed `bitbook/1` messages (SPEC §9.3). Push to the blob store stays disabled.
7. **No n0 services.** The Iroh endpoint is built from `presets::Minimal` (`Builder::empty()` plus the TLS provider, V1), with the `after_handshake` friends-only hook, `RelayMode::Custom` and DHT (relay_only) plus mDNS only. Never add code that contacts n0 DNS, n0 relays or any other central service. **No telemetry** (this includes the .NET CLI, see Environment).
8. **Direct IP addresses go only to friends** (presence documents), never to the DHT, a stranger who connects, or a gossip topic: that's what the changed library copies are for (`native/bitbook-net/vendor/`, ADR-0016).
9. **Pinned versions.** `iroh =1.7.0`, `iroh-blobs =0.105.0`, `iroh-gossip =0.103.0`, `iroh-mainline-address-lookup =0.6.1`, `iroh-mdns-address-lookup =0.6.1`. Upgrades are deliberate tasks in TODO.md, never incidental. **A published security notice is a reason for one** (`holes.yml` compares every library each week).
10. **Crypto only through vetted libraries** (NSec/libsodium, the BLAKE3 crate or package). Use domain-separated signing (SPEC §2.3). No hand-rolled primitives.
11. **Exact bytes matter.** Signed Markdown and JSON use LF line endings and UTF-8. `.gitattributes` enforces LF, and tools must not reformat signed test vectors.
12. **Plugins never get keys and never write the folder.** Everything a plugin does goes through the daemon's plugin API, is checked against the permissions the user granted, and follows the same rules as the user's own actions.

## Repository layout

```
AGENTS.md, CLAUDE.md, README.md, CHANGELOG.md, CONTRIBUTING.md, CODE_OF_CONDUCT.md, SPEC.md, DESIGN.md, THREAT_MODEL.md, SECURITY.md, TODO.md, feasability_analysis.md, LICENSE
BitBook.slnx, global.json, Directory.Build.props, Directory.Packages.props, nuget.config, .editorconfig, build.sh
src/        BitBook.Core, .Sync, .Net, .Index, .Contracts, .Daemon (bitbookd), .Cli (bitbook),
            .App (shared UI), .Desktop (desktop head), .Media.Mpv (media engine), .Plugins.Abstractions, .Plugins.Sdk, .Plugins.Host, .Plugins.Testing
plugins/    samples/ (MastodonImporter, Reminders, UiExample), template/MyPlugin, test/Misbehaving, Plugin.targets (packs .bbplugin)
native/     bitbook-net (Rust sidecar)
docs/       adr/, research/, design/, validation/ (reports and spikes), test-vectors/ (v1/ vectors, Rust generator), user/ (the user guide)
packaging/  linux/ (.deb and AppImage builds, smoke test, systemd user unit, desktop entry), macos/ (the test app), windows/ (the zip and the installer), media/ (our libmpv and FFmpeg builds), icons/ (the app's icon, every size)
tests/      BitBook.Core.Tests, BitBook.Index.Tests, BitBook.Net.Tests, BitBook.Daemon.Tests, BitBook.Integration.Tests, BitBook.Architecture.Tests, BitBook.App.Tests, BitBook.Media.Tests, BitBook.Plugins.Tests
.claude/    skills/ (project skills, see User Preferences)
.github/    workflows/ (ci.yml: CI; packages.yml: the macOS and Windows test builds; media.yml: libmpv and FFmpeg; node.yml: the box; try.yml: one test program on one system)
deploy/     relay/ (a friend circle's iroh-relay: config, Docker Compose, systemd unit, README); node/ (the box for a circle: Docker Compose, a systemd user service, README, check)
```

## Environment

- **.NET 10 SDK 10.0.405**, installed natively with **apt**: `dotnet` is on `PATH` (`/usr/bin/dotnet` → `/usr/share/dotnet`). `global.json` asks for 10.0.302 with `rollForward: latestFeature`, so this SDK is used. There are no workloads installed, and none are needed for v1.0.
- **Always set** `DOTNET_CLI_TELEMETRY_OPTOUT=1` and `DOTNET_NOLOGO=1` when running `dotnet` (invariant 7).
- **Rust 1.97.1** (`rustc`, `cargo`, `rustfmt`, `clippy`, `rust-analyzer`) is in the conda environment `/opt/anaconda3/envs/rustvenv/bin`. It's **not on `PATH`**. There's **no `rustup`**, so `rust-toolchain.toml` has no effect: the minimum toolchain is pinned with `rust-version` in `Cargo.toml` instead. Installed targets: `x86_64-unknown-linux-gnu` and `aarch64-unknown-linux-gnu` (cross linker `aarch64-conda-linux-gnu-gcc`, see the `bitbook-build` skill). macOS and Windows are built in CI.
- Available: `git`, `protoc` (`/opt/anaconda3/bin/protoc`) and `ffmpeg`. In the conda environment `/opt/anaconda3/envs/bitbook-tools`: `strace` 7.2, `mpv` (with `lib/libmpv.so.2`), `zig` and `cargo-zigbuild`. System libVLC (`libvlc.so.5`). Not available: Docker and `cross`.
- Package caches in their default home locations (`~/.nuget/packages`, `~/.dotnet`, `~/.cargo`) are permitted (User Preferences).

## Commands

**Run everything CI runs:** `./build.sh` (or `./build.sh dotnet` / `./build.sh rust`; heavier, not in `all`: `soak`, `scale`, `package`, and `tester [--publish]` for a test build for testers, see `packaging/AGENTS.md`). `./build.sh clean` removes the regenerable build outputs (`bin/`, `obj/`, Rust `target/`; only git-ignored folders with nothing tracked), keeping `artifacts/`; a published test build runs it at the end. It must be green before any merge into `develop`, and it includes the **Core line-coverage gate (at least 90%, coverlet)**. The `bitbook-build` skill (`.claude/skills/bitbook-build/`) lists the toolchain gotchas.

Individual commands:

```bash
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
export PATH=/opt/anaconda3/envs/rustvenv/bin:$PATH     # cargo needs rustc on PATH
DOTNET=dotnet                                           # apt install, on PATH
$DOTNET restore BitBook.slnx --locked-mode             # plain `restore` after changing packages
$DOTNET build BitBook.slnx --no-restore
$DOTNET format BitBook.slnx --verify-no-changes --no-restore
$DOTNET test --solution BitBook.slnx --no-build        # Microsoft.Testing.Platform (global.json)
$DOTNET run --project src/BitBook.Daemon               # bitbookd
$DOTNET run --project src/BitBook.Cli -- --help        # bitbook
cargo fmt    --manifest-path native/bitbook-net/Cargo.toml --check
cargo clippy --manifest-path native/bitbook-net/Cargo.toml --all-targets --locked -- -D warnings
cargo test   --manifest-path native/bitbook-net/Cargo.toml --locked
cargo build  --manifest-path native/bitbook-net/Cargo.toml --locked
```

## Conventions

- **C#:**
  - .NET 10, nullable enabled, warnings as errors, file-scoped namespaces
  - `async` all the way (no `.Result` or `.Wait()`), and a `CancellationToken` on every async API
  - central package management (`Directory.Packages.props`)
  - **No `var`**: explicit types everywhere, enforced by `.editorconfig` as build errors (TODO P5)
  - XML doc comments on all public APIs
- **Parallelism:**
  - Parallelize CPU-bound work (hashing, signature verification, thumbnails) and independent network fetches, using `Parallel.ForEachAsync`, TPL Dataflow or `Channel<T>`.
  - **All writes to the folder and the SQLite index go through the daemon's single writer queue**. Parallelism never bypasses the single-writer rule.
- **Design:** modular projects with clear interfaces. Use dependency injection (`Microsoft.Extensions.DependencyInjection`) and patterns where they fit: strategy (transports, media handlers), repository (index), pipeline (publish and fetch), observer (event streams).
- **UI (mobile-ready):** Avalonia, **not MAUI** (ADR-0007), following **[DESIGN.md](DESIGN.md)** (Material 3, tokens only, ADR-0011). All UI lives in the platform-neutral `BitBook.App`, and platform heads stay thin. The concrete rules are in [src/BitBook.App/AGENTS.md](src/BitBook.App/AGENTS.md).
- **Rust:** see [native/bitbook-net/AGENTS.md](native/bitbook-net/AGENTS.md) (no `unsafe`, clippy pedantic with `-D warnings`, `rust-version` pin, `--locked`).
- **Tests (TDD):**
  - Write the test first.
  - Every format and protocol change comes with test-vector updates (`docs/test-vectors/`).
  - Sync logic is tested against the in-memory fake transport, plus multi-daemon integration tests.
  - Parsers get fuzz or property tests.
- **Names:** "feed", "record", "state document", "batch", "chain", "head", "audience", "mesh" mean exactly what SPEC §1 says.
- **License:** GPL-3.0-or-later (see [LICENSE](LICENSE)). Every source file starts with an SPDX header:
  - C#, Rust and `.proto`: `// SPDX-License-Identifier: GPL-3.0-or-later`
  - TOML and shell: `# SPDX-License-Identifier: GPL-3.0-or-later`
  - New dependencies must be GPL-3.0-compatible (MIT, Apache-2.0, BSD and ISC are fine, as are Iroh, NSec and Avalonia). Check before adding one.

## Git workflow (GitFlow)

- `main` holds released code only, and every release is tagged `vX.Y.Z`. `develop` is the integration branch.
- Work happens on `feature/<todo-id>-<slug>` (for example `feature/P5-solution-skeleton`), branched from `develop` and merged back into `develop`.
- Releases are prepared on `release/X.Y.Z` (from `develop`), then merged into `main` and `develop`. Urgent fixes go on `hotfix/X.Y.Z` (from `main`), merged into both.
- Never commit directly to `main` or `develop` after the initial commit. Commit only when the owner asks.
- **Remote:** `origin` is the public repository [github.com/magnacore/BitBook](https://github.com/magnacore/BitBook) (default branch `develop` until the first release). Push only when the owner asks. Unfinished feature branches may be pushed, so GitHub's Windows and Mac machines can test them (owner, 2026-12-31).

## How to work here

1. **Check TODO.md first.** Work on the current focus, in order. If you want to do something not in TODO.md, add it there first.
2. **Spec first.** If a change affects formats, messages, access rules or the folder layout, update SPEC.md (and the test vectors) before or together with the code. Since **SPEC 1.0** (TODO 2.18), every change is versioned (SPEC §17.1): wording only is a PATCH, a compatible addition under `format: 1` is a MINOR, anything else is a MAJOR (`format: 2`, `bitbook/2`). Each comes with its test vectors. A spec defect found while implementing is fixed the same way: the errata list (SPEC §17.4) is closed. Where the code and the spec disagree, the code is fixed.
3. **Record decisions.** Non-trivial decisions go in the TODO.md Decisions log, and an ADR in `docs/adr/` once that folder exists.
4. **Track progress.** When a task is done, tick it in TODO.md with the date, and add a line to the Progress log.
5. **Keep the analysis honest.** If you verify or disprove a fact in `feasability_analysis.md` (for example about Iroh's behaviour), correct it there with the date and source.
6. **Ask before:**
   - changing pinned dependency versions
   - adding a new external dependency or service
   - weakening any invariant above
   - anything that sends data off the machine outside the defined protocol


## Working agreements

- Use modern C# features and best practices.
- Bitbook should be extendable via plugins written in C#.
- Use parallel processing wherever it makes sense.
- Write unit tests so Bitbook can be tested using Test Driven Development.
- .NET is installed natively with apt: `dotnet` (`/usr/bin/dotnet`).
- Write well documented code.
- Write secure code.
- Write maintainable code.
- Write extendable code.
- Write modular code.
- Do not use `var` - use explicit types.
- Do not modify anything outside the repo directory without permission.
- Use GitFlow methodology for branches.
- Use correct software design patterns wherever applicable.
- Do not install anything on the computer. If you need any software, let the user know and she will install it and let you know.
- Never risk data. 
- If you come across an important piece of learning that will be beneficial in the future, turn it into a skill.
- User have Portmaster application firewall installed. If its causing problems let me know and I will disable it.

# DOX framework

- DOX is highly performant AGENTS.md hierarchy installed here
- Agent must follow DOX instructions across any edits

## Core Contract

- AGENTS.md files are binding work contracts for their subtrees
- Work products, source materials, instructions, records, assets, and durable docs must stay understandable from the nearest applicable AGENTS.md plus every parent AGENTS.md above it

## Read Before Editing

1. Read the root AGENTS.md
2. Identify every file or folder you expect to touch
3. Walk from the repository root to each target path
4. Read every AGENTS.md found along each route
5. If a parent AGENTS.md lists a child AGENTS.md whose scope contains the path, read that child and continue from there
6. Use the nearest AGENTS.md as the local contract and parent docs for repo-wide rules
7. If docs conflict, the closer doc controls local work details, but no child doc may weaken DOX

Do not rely on memory. Re-read the applicable DOX chain in the current session before editing.

## Update After Editing

Every meaningful change requires a DOX pass before the task is done.

Update the closest owning AGENTS.md when a change affects:

- purpose, scope, ownership, or responsibilities
- durable structure, contracts, workflows, or operating rules
- required inputs, outputs, permissions, constraints, side effects, or artifacts
- user preferences about behavior, communication, process, organization, or quality
- AGENTS.md creation, deletion, move, rename, or index contents

Update parent docs when parent-level structure, ownership, workflow, or child index changes. Update child docs when parent changes alter local rules. Remove stale or contradictory text immediately. Small edits that do not change behavior or contracts may leave docs unchanged, but the DOX pass still must happen.

## Hierarchy

- Root AGENTS.md is the DOX rail: project-wide instructions, global preferences, durable workflow rules, and the top-level Child DOX Index
- Child AGENTS.md files own domain-specific instructions and their own Child DOX Index
- Each parent explains what its direct children cover and what stays owned by the parent
- The closer a doc is to the work, the more specific and practical it must be

## Child Doc Shape

- Create a child AGENTS.md when a folder becomes a durable boundary with its own purpose, rules, responsibilities, workflow, materials, or quality standards
- Work Guidance must reflect the current standards of the project or user instructions; if there are no specific standards or instructions yet, leave it empty
- Verification must reflect an existing check; if no verification framework exists yet, leave it empty and update it when one exists

Default section order:
- Purpose
- Ownership
- Local Contracts
- Work Guidance
- Verification
- Child DOX Index

## Style

- Keep docs concise, current, and operational
- Document stable contracts, not diary entries
- Put broad rules in parent docs and concrete details in child docs
- Prefer direct bullets with explicit names
- Do not duplicate rules across many files unless each scope needs a local version
- Delete stale notes instead of explaining history
- Trim obvious statements, repeated rules, misplaced detail, and warnings for risks that no longer exist

## Closeout

1. Re-check changed paths against the DOX chain
2. Update nearest owning docs and any affected parents or children
3. Refresh every affected Child DOX Index
4. Remove stale or contradictory text
5. Run existing verification when relevant
6. Report any docs intentionally left unchanged and why

## User Preferences

When the user requests a durable behavior change, record it here or in the relevant child AGENTS.md

- (2026-09-24) Build tools may use their **default home cache locations**: `~/.nuget/packages`, `~/.dotnet` and `~/.cargo`. Anything else outside the repo still needs permission.
- (2026-09-24) Plugins are **out-of-process C# programs in v1.0**, talking to the daemon through a permissioned API (analysis §9.1).
- (2026-09-24) `AGENTS.md` is the root DOX rail, and `CLAUDE.md` imports it. (2026-12-19) At the owner's request `CLAUDE.md` also repeats the **GitFlow** rule; keep the two consistent.
- (2026-09-24) Learnings worth keeping become skills in `.claude/skills/<skill-name>/SKILL.md`, inside the repo.
- (2026-09-24) Nothing is committed or pushed without the owner's go-ahead. The owner installs any required software.
- (2026-09-24) Rust lives in `/opt/anaconda3/envs/rustvenv`. Use it; don't install others.
- (2026-10-30) .NET is installed natively with apt (`/usr/bin/dotnet`); the conda `dotnet` environment was removed. Use it; don't install others.
- (2026-12-19) The public repository is **github.com/magnacore/BitBook** (GPL-3.0-or-later). Push only when the owner asks; commits keep the owner's configured author identity (her choice).
- (2026-09-24) The plugin SDK and plugin API are **GPL-3.0-or-later**, so plugins must be GPL too (analysis §9.1).
- (2026-09-24) Any subfolder **may** have its own `AGENTS.md` when DOX calls for it, meaning the folder is a durable boundary with its own purpose or rules (Child DOX Index).

## Child DOX Index

Scanned 2026-09-24 (after TODO P5–P9). Root-level files are owned by this document.

| Path | Owner | Contents |
|---|---|---|
| `AGENTS.md`, `CLAUDE.md` | root | This contract. `CLAUDE.md` imports it for Claude Code and restates the GitFlow rule. |
| `feasability_analysis.md`, `SPEC.md`, `DESIGN.md`, `THREAT_MODEL.md`, `SECURITY.md`, `TODO.md`, `README.md` | root | Analysis, normative protocol spec, GUI design, threat model, vulnerability reporting, plan, public front page |
| `CHANGELOG.md` | root | What's new in each release, in plain words for users. A release adds its section before the tag; test builds aren't listed. |
| `CONTRIBUTING.md`, `CODE_OF_CONDUCT.md` | root | How to contribute (a public summary of this contract: keep the two consistent), and the code of conduct (Contributor Covenant 2.1 by reference) |
| `LICENSE`, `.gitattributes`, `.gitignore` | root | License and repository hygiene |
| `BitBook.slnx`, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `nuget.config`, `.editorconfig`, `build.sh` | root | Build configuration and the local build (see Commands) |
| `.github/workflows/` | root | CI on GitHub Actions (TODO P7b). `ci.yml`: `./build.sh` on Linux, native Windows and macOS jobs (every test counts on both), the arm64 and x64 macOS sidecars. `packages.yml`: the Mac's disk image, the Windows zip and its installer, built and smoke-tested. `media.yml`: the media libraries (`packaging/media/`), called by both; one Linux job hands them out from the cache, so a Mac is only needed to rebuild its set. `node.yml`: the box (`deploy/node`), built with Docker and used, on Intel/AMD and ARM, when it changes. `holes.yml`: every library against the published security notices, weekly and when one changes (`packaging/known-holes.py`). `try.yml`: one test program on one system, by hand (`gh workflow run try.yml --ref <branch>`), for work only Windows or a Mac can prove. Only GitHub's own actions, pinned by commit; read-only token; telemetry off. |
| `.claude/skills/` | root | Project skills: `bitbook-build` (toolchains and gotchas), `bitbook-media` (embedding libmpv or LibVLC in Avalonia 12, from V13), `bitbook-gui` (adding screens, Avalonia 12 traps, headless GUI tests), `bitbook-plugins` (writing, packing and testing plugins; the host's traps), `bitbook-encryption` (SPEC §12: epoch keys, mirrors, storage devices) and `bitbook-packaging` (the Linux packages and their traps). |
| [src/AGENTS.md](src/AGENTS.md) | child | C# production code: project roles and allowed references |
| [src/BitBook.Core/AGENTS.md](src/BitBook.Core/AGENTS.md) | grandchild (via `src/`) | Protocol core rules: crypto registry, strict parsers, vector-first tests |
| [src/BitBook.Daemon/AGENTS.md](src/BitBook.Daemon/AGENTS.md) | grandchild (via `src/`) | Daemon host, API socket, states and keys |
| [src/BitBook.Net/AGENTS.md](src/BitBook.Net/AGENTS.md) | grandchild (via `src/`) | Network boundary and sidecar supervision rules |
| [src/BitBook.Index/AGENTS.md](src/BitBook.Index/AGENTS.md) | grandchild (via `src/`) | SQLite index rules |
| [src/BitBook.App/AGENTS.md](src/BitBook.App/AGENTS.md) | grandchild (via `src/`) | Shared UI rules |
| [src/BitBook.Plugins.Host/AGENTS.md](src/BitBook.Plugins.Host/AGENTS.md) | grandchild (via `src/`) | Plugin host: every call checked, one server per plugin, supervision, confinement |
| [plugins/AGENTS.md](plugins/AGENTS.md) | child | Sample, template and test plugins: SDK only, packed by `Plugin.targets` |
| [tests/AGENTS.md](tests/AGENTS.md) | child | Test framework, conventions, architecture tests |
| [native/bitbook-net/AGENTS.md](native/bitbook-net/AGENTS.md) | child | Rust sidecar: thin, pinned, lints, toolchain |
| [docs/AGENTS.md](docs/AGENTS.md) | child | ADRs, research, design specs, validation reports and spikes, the user guide |
| [packaging/AGENTS.md](packaging/AGENTS.md) | child | Installers and packages: the Linux `.deb` and AppImage on a private runtime, checked without installing |
| [deploy/AGENTS.md](deploy/AGENTS.md) | child | What friends run for their circle: the relay recipe (iroh-relay at the pinned version) and the box (one always-on computer for a circle) |
| [docs/test-vectors/AGENTS.md](docs/test-vectors/AGENTS.md) | grandchild (via `docs/`) | Golden test vectors (byte-exact, generated) and their independent generator |

**When a subfolder gets its own AGENTS.md** (DOX "Child Doc Shape"): only when the folder is a **durable boundary** with its own purpose, rules, workflow or quality standards. Folders that just hold files under the parent's rules don't get one, because duplicating rules is against DOX style. Every child `AGENTS.md` uses the DOX section order (Purpose, Ownership, Local Contracts, Work Guidance, Verification, Child DOX Index) and is listed in its parent's index.

**Planned children**, created when their rules become concrete: `deploy/node/` (if its rules outgrow `deploy/AGENTS.md`).
