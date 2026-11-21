# tests/AGENTS.md

## Purpose

Automated tests for the C# code, written test-first (TDD, working agreement).

## Ownership

Every test project under `tests/`. Rust tests live next to the Rust code in `native/bitbook-net`.

## Local Contracts

- **Framework:** xUnit v3 on **Microsoft.Testing.Platform**, selected in `global.json`. There's no VSTest adapter and no `Microsoft.NET.Test.Sdk`.
- `tests/Directory.Build.props` sets up every test project: it's an executable, references `xunit.v3`, has a global `using Xunit`, and keeps the documentation file on (IDE0005 needs it) with `CS1591` suppressed.
- One test project per production area: `BitBook.<Area>.Tests`. Every test project is listed in `BitBook.slnx` (a test checks this).
- `BitBook.Architecture.Tests` turns repository rules into tests (SPDX headers, project boundaries). **When a rule is added to an AGENTS.md, add a test for it here if it can be checked mechanically.**
- A test project is created together with its first test, never empty.

## Work Guidance

- Test names describe behaviour, for example `AlpnMatchesSpecSection9`.
- Formats and protocol tests read the golden files in place, through `tests/BitBook.Core.Tests/TestVectors.cs` (never copies). Other test projects link that file (`<Compile Include="../BitBook.Core.Tests/TestVectors.cs" Link="TestVectors.cs" />`) instead of copying it.
- Tests that need files use a folder under the test output (`AppContext.BaseDirectory`), deleted afterwards, never `/tmp`. `VectorFolder` (in `BitBook.Core.Tests`, linked elsewhere) lays out the vector chains as a real BitBook folder.
- **Coverage:** every test project references coverlet.MTP (`tests/Directory.Build.props`). `build.sh` fails if `BitBook.Core` line coverage drops below 90%. Values the Rust generator can't produce come from an independent tool, recorded in the test with its source.
- Fuzz signed formats **structure-aware**: mutate the parsed tree and re-sign it with the vector keys (`StructuredFuzzTests`), because byte mutations stop at the signature. Give each fuzz a floor on accepted inputs, so it can't silently test nothing.
- **Contract tests** run one abstract test class against every implementation of an interface (`TransportContractTests`: the real sidecar and the in-memory fake), so a fake can't drift from the real thing.
- `BitBook.Daemon.Tests` and `BitBook.Integration.Tests` keep their sockets in the git-ignored `tests/.run/` (socket paths max out near 104 bytes; the test output folder is too deep), and delete them after each test. Their shared helpers (`TestHost.NewScratch`, `InMemoryNetworkFactory`, `RunningDaemon`) live in `tests/BitBook.Daemon.Tests/TestHost.cs`, linked into the integration project.
- `BitBook.Net.Tests` launch the real sidecar binary from `native/bitbook-net/target/debug/` (`./build.sh dotnet` builds it first; `BITBOOK_NET_BIN` overrides).
- Sync logic is tested against the in-memory fake transport. Multi-daemon scenarios go in `BitBook.Integration.Tests`: real daemons (host, socket, API) on one shared `InMemoryNetwork`, each in its own folder (`World`: people, befriending, the main audience), and the folders they write are read back with the verifying `FeedLoader`. The daemon's internals are visible to it, so a test can play a later stage's part (join a topic, grant a read) on a daemon's own network.
- **Real sidecars:** `new World(realNetwork: true)` runs each daemon with its real `bitbook-net` sidecar (the `./build.sh` debug build) on loopback only, with no relays, DHT or mDNS, so nothing leaves the machine (`RealNetworkTests`, TODO 2.17). Real QUIC waits out timeouts where the in-memory network fails at once: an offline peer costs a query timeout (10 s), so waits that depend on one pass a longer `within` to `World.EventuallyAsync`; `RealNetworkTests` waits up to 45 s and runs in its own non-parallel collection (real sidecars are processes). A first `FRIEND_ACCEPT` may not get through under load (the daemon retries it), so the `World` helpers wait for the friendship instead of requiring the first delivery. The in-memory network can drop all gossip (`InMemoryNetwork.DropGossip`) to prove anti-entropy alone delivers, and cut two devices apart (`Separate`/`Rejoin`) so they act at once without seeing each other. It records topic bootstraps (`BootstrapOf`) and tells whether a blob is held (`Holds`). `World.SetTimings` changes a daemon's `DaemonTimings` for its next start, for example a small `HeadsReplyBytes` to reach a cut answer. `World.StartAsync(…, headless: true)` starts a daemon as `bitbookd --headless`, and `World.Keyrings` gives a daemon an OS keyring (`MemoryKeyring`; without one it has none). `World.FreeBytes` fakes the free disk space daemons see (the 1 GiB reserve), and `World.ClockOffsets` runs a daemon's clock ahead or behind (a friend's post that's months old). A `World`'s daemons make no thumbnails unless it's created with `Thumbnails = true` (most tests attach made-up bytes, and FFmpeg runs would only add load); tests that need FFmpeg skip where it's missing. `InMemoryNetwork.StallFetches` makes downloads hang without progress (the stall timeout). The fake refuses what the sidecar refuses, a raw file's missing directory included: when a real-sidecar test finds a difference, add it to `TransportContractTests` and fix the fake.
- **Soak (`SoakTests`, TODO 3.8):** real daemons and sidecars move one large attachment through several providers, churn and kills. It runs only with `BITBOOK_SOAK_MB` set (`./build.sh soak`, default 4096) and writes about nine times that to disk under the test output; `BITBOOK_SOAK_REPORT` names a file for its timings (a passing test's output isn't shown). Without a DHT or relay, a restarted sidecar's new port reaches friends only through presence documents served by mutual friends, so the soak lets everyone hold everyone's feed before taking anyone offline. Results: [docs/validation/stage-3-soak.md](../docs/validation/stage-3-soak.md).
- **Adversarial sync tests** (`FeedSyncTests`) play the friend in-process with keys the test holds (`KeyStore.Prepare` + `Genesis`), so they can send what a malicious friend would: foreign heads, forks, invalid records in valid batches, rule-breaking batches.
- **The daemon API is versioned by test:** `ApiVersionTests` (Daemon.Tests) holds each `api_version`'s shape, the BLAKE3 of the compiled `daemon.proto` descriptor. A change to an RPC, message, field or enum fails it until `DaemonCore.ApiVersion` is raised, `daemon.proto`'s VERSIONS says what changed, and the new shape is recorded. Comment changes don't count.
- **GUI tests (`BitBook.App.Tests`):** one headless Avalonia app per run (`HeadlessUi`, Avalonia.Headless with Skia drawing, started through `HeadlessUnitTestSession` because Avalonia.Headless.XUnit needs xunit.v3 3.x). Tests that touch controls run on its UI thread through `HeadlessUi.RunAsync`; view-model tests don't need it. The daemon is a `FakeDaemon` behind the real generated client (a `CallInvoker` answering each RPC by name, recording every call), with `FakeConnection` playing the daemon's states and events and `FakePlatform` the head. `LayoutTests` renders every key screen at 400, 720 and 1280 px and saves each frame to `layouts/` in the test output: look at them after changing a view.
- **GUI flows (`GuiFlowTests`, Integration.Tests):** the real view models and the real `DaemonConnection` drive real daemons through what a person does on each screen; only the platform is faked (`Fakes.cs`, linked from `BitBook.App.Tests`). Each test body runs on a `UiLoop`: one thread installed as the synchronization context, as the app's UI thread is, so view-model continuations never interleave. (On the thread pool, two overlapping reloads produced duplicate rows the app can't have.) What the daemon indexes after a call (a comment, an edit, a profile, read markers) is awaited with `World.EventuallyAsync`, as the open pages follow it through events.
- **Media engine (`BitBook.Media.Tests`):** plays a clip FFmpeg makes through real libmpv with no window or sound (`vo`/`ao` null). Skipped where libmpv or FFmpeg is missing; `BITBOOK_LIBMPV` names the library (the tests use conda's `bitbook-tools` one when it's there). The GUI side of media is tested in `BitBook.App.Tests` against `FakeMediaEngine`.
- **Plugins (`BitBook.Plugins.Tests`):** the abstractions (manifests, scopes, trees, hostile packages); `HostSecurityTests`, the malicious-plugin suite, in process through `PluginTestHost` (raw calls on a plugin's socket: tokens, Hello, every scope, foreign posts, uploads, floods, UI); `SupervisionTests`, the real `PluginManager` running `plugins/test/Misbehaving` as a process under bubblewrap where it's installed (confinement probes, grants, crashes, hangs, crash at start, removal; short `PluginTimings`); `SampleTests`, each sample in process and every package. Packages come from the plugins' own builds (`PluginFixtures.Package`); sockets live in `tests/.run/`. The CLI and a real daemon run a sample end to end in `CliTests.Plugins.cs`; the GUI's plugin screens are in `BitBook.App.Tests/PluginUiTests.cs` at the three widths.
- **Encryption (SPEC §12, `BitBook.Core.Tests/Encryption/`):** HPKE against RFC 9180 A.2.1 (listed in the test), everything else against `reference.py`, an independent Python reference (its HPKE checks RFC 9180 first; its blobs come from libsodium through PyNaCl). Rerun it (`python3 -I tests/BitBook.Core.Tests/Encryption/reference.py`) only to add cases: `secretstream` headers are random, so it writes new ciphertexts each time, which the tests decrypt.
- **Security checks get a mutation run:** disable each check (in a way that still compiles: warnings are errors, so `if (false)` doesn't build and proves nothing), confirm a test fails, and restore it.

## Verification

```bash
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
dotnet test --solution BitBook.slnx
```

## Child DOX Index

None.
