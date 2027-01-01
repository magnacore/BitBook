---
name: bitbook-build
description: How to build, test and lint BitBook on this machine (.NET 10 and Rust toolchain paths, telemetry off, build.sh), plus the non-obvious toolchain gotchas already solved. Use before running any dotnet or cargo command in this repo, or when a build or test fails in a surprising way.
---

# Building and testing BitBook

**Space:** a full build leaves about 3–5 GB of `bin/`, `obj/` and Rust `target/` output. `./build.sh clean` removes it (only git-ignored folders with nothing tracked inside; `artifacts/` stays), and `./build.sh tester --publish` runs it after the release is up. The next build recompiles everything, the Rust sidecar taking longest; package caches in `~/.nuget` and `~/.cargo` aren't touched.

## Toolchains

| Tool | Location |
|---|---|
| .NET 10 SDK 10.0.403 (apt) | `dotnet` on PATH (`/usr/bin/dotnet` → `/usr/share/dotnet`) |
| Rust 1.97.1 (cargo, rustfmt, clippy) | `/opt/anaconda3/envs/rustvenv/bin`, not on PATH (no `rustup`) |

Always set `DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1`. BitBook allows no telemetry. Never install tools: ask the owner.

## One command

```bash
./build.sh            # everything CI runs
./build.sh dotnet     # locked restore, build, format check, tests
./build.sh rust       # fmt --check, clippy -D warnings, tests, build (--locked)
./build.sh soak       # heavy iroh-blobs soak suite (V5); BITBOOK_SOAK_MB=256 for a quick run
./build.sh scale      # scale test (TODO 5.4): 150 friends, six months; BITBOOK_SCALE_FRIENDS=5 for a quick run
./build.sh package    # Linux .deb into artifacts/linux/<version>/, smoke-tested (see the bitbook-packaging skill)
```

## Gotchas already solved (don't rediscover them)

1. **`dotnet test` fails with "Testing with VSTest target is no longer supported"**: xUnit v3 (4.x) runs on Microsoft.Testing.Platform. `global.json` has `"test": { "runner": "Microsoft.Testing.Platform" }`. Run `dotnet test --solution BitBook.slnx`. Don't add `Microsoft.NET.Test.Sdk` or `xunit.runner.visualstudio`.
2. **`EnableGenerateDocumentationFile` error in test projects**: IDE0005 (unnecessary usings) only runs on build when `GenerateDocumentationFile` is true. Keep it on and suppress `CS1591` in tests instead.
3. **Naming violations pass the build but fail `dotnet format`**: IDE1006 needs `dotnet_diagnostic.IDE1006.severity = error` to be enforced during builds (already in `.editorconfig`). Instance fields are `_camelCase`. Constants and `private static readonly` fields are PascalCase.
4. **Clippy `doc_markdown` flags "BitBook"**: it's the product name. It's allowed in `native/bitbook-net/clippy.toml` (`doc-valid-idents = ["BitBook", ".."]`). Put real code names in backticks.
5. **No `rustup`**: `rust-toolchain.toml` has no effect. The minimum version is `rust-version` in `Cargo.toml`. Installed targets: `x86_64-unknown-linux-gnu` and `aarch64-unknown-linux-gnu`.
6. **arm64 cross-build** (Raspberry Pi, V3). Cargo needs the conda cross linker and C compiler (for `ring`), and a separate target dir so it doesn't clobber host builds:
   ```bash
   export PATH=/opt/anaconda3/envs/rustvenv/bin:$PATH
   export CARGO_TARGET_AARCH64_UNKNOWN_LINUX_GNU_LINKER=aarch64-conda-linux-gnu-gcc \
          CC_aarch64_unknown_linux_gnu=aarch64-conda-linux-gnu-gcc AR_aarch64_unknown_linux_gnu=aarch64-conda-linux-gnu-ar
   cargo build --manifest-path native/bitbook-net/Cargo.toml --locked --release \
          --target aarch64-unknown-linux-gnu --target-dir native/bitbook-net/target/cross
   ```
   The result needs **glibc ≥ 2.34** (check with `aarch64-conda-linux-gnu-readelf -V`). That's fine for Raspberry Pi OS Bookworm and Ubuntu 22.04+. For older systems, `cargo zigbuild --target aarch64-unknown-linux-gnu.2.28` (zig in `bitbook-tools`) pins a lower glibc.
7. **`using BitBook.Core;` inside `namespace BitBook.Core.Tests` is IDE0005**: parent namespaces are already in scope.
8. **iroh-blobs `Router::shutdown()` already shuts down the store**: calling `store.shutdown()` afterwards fails with "Oneshot recv error / Sender closed". Shut down through the router only.
9. **Clippy pedantic in tests:** avoid `u64 as usize` and `as f64` (use `usize` constants and `u32::try_from`), don't `collect()` from `format!`, and keep functions at 100 lines or fewer (extract helpers).
10. **iroh endpoint:** `Builder::empty()` can't bind without a crypto provider, so use `Endpoint::builder(presets::Minimal)`. Friends-only enforcement belongs in `EndpointHooks::after_handshake` (it sees the endpoint ID and ALPN).
11. **NSec 26** has no `RandomGenerator`, so use `System.Security.Cryptography.RandomNumberGenerator`. Geralt's `IncrementalXChaCha20Poly1305(header, key, encryption)` means `true` = encrypt.
    - **`PasswordBasedKeyDerivationAlgorithm.DeriveBytes(string, …)` hashes the UTF-16 code units**, not UTF-8. Always pass `Encoding.UTF8.GetBytes(passphrase.Normalize(FormC))` to the byte overload (SPEC §3.4). Caught by the argon2-cffi vector in `KeyTests`.
    - `AeadAlgorithm.Decrypt(key, nonce, ad, ciphertext)` returns `byte[]?` (`null` on failure): there's no `out` overload.
    - libsodium's `crypto_sign_verify_detached` (NSec's `Verify`) is already strict: it rejects S ≥ L and small-order keys (checked by the vector traps).
12. **Big test files** go under `env!("CARGO_TARGET_TMPDIR")` (inside the repo, ignored), never `/tmp` (a RAM-backed tmpfs here).
13. **Lock files**: restore is `--locked-mode` in `build.sh`. After changing packages, run a normal `dotnet restore` once to update `packages.lock.json`, then commit the lock files.
14. **`.gitignore` negations re-include everything below them**: `!docs/test-vectors/**` (so key-file vectors can be committed) also re-included the generator's 168 MB `target/`. A later rule, `docs/test-vectors/generator/target/`, excludes it again. Check new build folders with `git check-ignore -v <path>`.
15. **Test-vector generator**: `docs/test-vectors/generator` (Rust, `--offline` works because every crate is already in `~/.cargo`). `./build.sh rust` runs its `check`. After a format change, regenerate with `cargo run --manifest-path docs/test-vectors/generator/Cargo.toml --locked -- generate docs/test-vectors/v1`, and never hand-edit `v1/`.
16. **xUnit v3 defines `Xunit.Record`**, which clashes with `BitBook.Core.Records.Record` in tests (global `using Xunit`). Add `using Record = BitBook.Core.Records.Record;`. Also, inside `BitBook.Core.Tests.Formats`, a `Formats.X` prefix resolves to the test namespace: add `using BitBook.Core.Formats;` instead. The same happens with `Manifests.`, `Feeds.` and `Settings.` (each has a test folder), and a test helper method named like a type (`Batch(int)`) hides that type: name helpers `VectorBatch` and so on.
17. **Tomlyn 2.x** (the `bitbook.toml` parser): use `SyntaxParser.Parse(text, name, validate: true)` and walk `DocumentSyntax` (it round-trips byte for byte, and `validate` reports duplicate keys and tables with line numbers). Its reflection serializer isn't needed. When replacing a value (`KeyValueSyntax.Value = …`), copy the old value's **last token's** `TrailingTrivia` (`Token`, or `CloseBracket` for arrays) to the new one, or the line's comment is lost. Lines are 0-based in `Span.Start.Line`. Before using an unfamiliar API from a package, grep its XML docs in `~/.nuget/packages/<id>/<version>/lib/net10.0/*.xml`, and spike in a scratchpad console project (`ManagePackageVersionsCentrally=false`) instead of guessing.
18. **Coverage (coverlet.MTP):** `dotnet test --project tests/BitBook.Core.Tests --no-build --coverlet --coverlet-include "[BitBook.Core]*" --coverlet-output-format cobertura --results-directory <dir>`. The report is `coverage.cobertura.<timestamp>.xml` (so match `coverage.cobertura*.xml`), and without `--results-directory` it's hard to find. It has **no threshold option** yet; `build.sh` reads `line-rate` from the report's root element. `dotnet exec <tests>.dll --help` shows xUnit's own runner, not the MTP options: test an unknown flag instead (exit code 5 means "unknown option").
19. **Sidecar gRPC (tonic 0.14):** `build.rs` generates the API from `src/BitBook.Contracts/Protos/sidecar.proto` and needs `protoc` (`PROTOC`, or on `PATH`; here `/opt/anaconda3/bin/protoc`; on GitHub's Mac and Windows `packaging/protoc.sh`, the one of the pinned `Grpc.Tools`). A fresh `cargo build` that prints nothing under `grep error` may simply have succeeded: check `target/debug/*.d` before assuming it didn't compile.
    - **Graceful shutdown never ends while a server stream is open** (`Events`, `Serve`): bound it with a timeout (`server.rs`, `SHUTDOWN_GRACE`).
    - **iroh-blobs tags:** `store.add_…(…).await` creates a *persistent* auto-named tag; use `.temp_tag()` and set your own tag, or the blob can never be dropped.
    - **Mutation testing after `cargo fmt`:** the formatter re-wraps long lines, so exact-match mutation patterns silently miss ("pattern missing"). Grep the current text first, and check every mutation actually ran.
    - **Tests that spawn a long-running child** must kill it on failure (a `Drop` guard): an orphan keeps the test's stdout pipe open, so `$(cargo test …)` and CI hang forever.
20. **C# gRPC to the sidecar:** `GrpcChannel.ForAddress("http://localhost", …)` with a `SocketsHttpHandler` whose `ConnectCallback` opens a `UnixDomainSocketEndPoint` (plain HTTP/2, no TLS). Add the token with `channel.Intercept(metadata => …)` (`Grpc.Core.Interceptors`); `CallCredentials` need TLS. Unix socket paths max out at 103 bytes (macOS 104): keep runtime directories short; the deep test output folder (`tests/*/bin/Debug/net10.0/`) leaves little room.
    - **Testing a gRPC client without a server:** subclass `Grpc.Core.CallInvoker` and pass it to the generated client's constructor (`SupervisorTests.FakeInstance`): it records every call and scripts answers, crashes and hangs.
    - **A test that kills a real process right after a write** finds durability bugs that clean shutdowns hide (it found the store-commit gap).
21. **Disk use:** the sources and history are ~15 MB; everything else is rebuildable build output (~2.6 GB after a full `./build.sh`, ~1.5 GB of it `native/bitbook-net/target/`). The sidecar's `Cargo.toml` keeps that down: no debug info for dependencies (it made each test binary ~400 MB), line tables only for our crate (backtraces keep file and line), `opt-level = 1` for dependencies (smaller and faster test binaries), and no incremental cache (~1.3 GB). Cargo never prunes old artifacts, so after many builds (mutation runs, version bumps) `cargo clean --manifest-path native/bitbook-net/Cargo.toml` (and the generator's) is safe and frees everything; the next build takes about 3 minutes. Test scratch goes through `tests/common::Scratch` (Rust) and each test class's `DisposeAsync` (C#), so only an interrupted run leaves scratch behind: in `tests/.run/` and under `tests/*/bin/Debug/net10.0/` (`feedsync/`, `publishing/`). Delete those only with no test process running (`pgrep -af "bitbook-net|testhost"`). Keep `~/.cargo` and `~/.nuget/packages` (the generator builds offline from them).

22. **Gate merges on `build.sh`'s exit status, alone.** Never write `./build.sh …; grep … && git commit && git merge`: the `grep` succeeds even when the build failed, and the chain merges a red build (it happened once, 2.15). Run the build, read `$?` on its own, then commit.
23. **inotify instances run out (Linux: 128 per user).** Every `FileSystemWatcher` takes one, and ASP.NET Core's default host watches `appsettings.json` with another (`PhysicalFilesWatcher`). With VS Code (~60) and many test daemons in parallel, the limit is hit and hosts fail with "The configured user limit (128) on the number of inotify instances has been reached". `DaemonHost` passes `--hostBuilder:reloadConfigOnChange=false`; the file watcher survives a failed watcher by its periodic full check. Check usage with `find /proc/*/fd -lname anon_inode:inotify | wc -l`. Double-load stress runs reach the limit anyway: those daemons find hand changes only by the full check (every 5 s in tests), which load slows down, so waits on the watcher take 60 s (`HandChangeTests.EventuallyAsync`).
24. **Flaky integration tests: stress them under double load** (two `dotnet test --project tests/BitBook.Integration.Tests` at once, several rounds) before believing a pass. Most flakes found that way were tests waiting on the wrong signal: a comment shows in the index from the commenter's outbox before the post author has copied it; a feed loads mid-write (file placed, batch not yet). Wait on the specific artifact (the file, the tombstone, `Problems.Count == 0`), not on a list that another copy can satisfy. The rest were real races (2.15b).
25. **Is a flake new? Compare with `develop` under the same load.** `git worktree add --detach tests/.run/wt develop`, build its integration tests there, and run the same stress in both. The worktree must sit under `tests/.run/` (git-ignored, and short: the scratchpad's path is too long for the tests' Unix sockets), and must be removed (`git worktree remove --force tests/.run/wt`) before `build.sh`, or the architecture test finds its projects outside the solution. If only the branch fails, narrow it with `-- --filter-not-class "*NewTests"`, then add temporary `Console.WriteLine` tracing (analyzers reject ad-hoc `LogInformation`) to see the real sequence (2.16a found an index race this way).
26. **`daemon.proto` types can clash with Core's** (`DeviceRole` exists in both): files that import `BitBook.Contracts.Daemon.V1` and `BitBook.Core.Devices` alias the one they mean (`using DeviceRole = BitBook.Core.Devices.DeviceRole;`), as with `Status` and `CoreRecord`.
27. **C# mutation checks** (does a test fail when the fix is undone?): warnings are errors, so a mutation must still compile. Make the fixed condition runtime-false or runtime-true instead of deleting it: `if (DateTime.UtcNow.Year < 0 && …)`, `x is … || DateTime.UtcNow.Year > 0`. A `||` breaks definite assignment of a pattern variable used afterwards (`friend is IdentityKey f && … ? f : null`, CS8887): widen the pattern instead (`{ Role: not Storage or Storage }`). Apply each mutation to an exact, unique string, build, run only the test that should catch it, and **always restore the file** (a script that restores in `finally`). A mutation that survives means a missing test, not a pass. The script is `.claude/skills/bitbook-build/mutate.py` (kept here: the session scratchpad is cleared between sessions).
28. **The in-memory fake can drift from the sidecar.** It created missing directories for raw fetches, which the sidecar refuses, so every photo between real daemons failed while the in-memory suite was green (found by the TODO 3.8 soak). When a real-sidecar run shows a difference, pin it in `TransportContractTests` (both transports run it) and make the fake as strict. Real-sidecar tests should carry the payload kinds the product sends (a photo, not just text). It's also kinder: each device keeps and serves every blob it ever fetched until it's restarted, so a document that's gone everywhere in real life still turns up from some bystander. To test "nobody has it any more", stop **every** other daemon (`World.Daemons`), not just the one that wrote it (TODO 5.39).
29. **Progress can't prove a split download resumed**: iroh-blobs runs up to 32 parts at once, and each part's progress includes what it already held, so the total climbs back to the size either way. A raw blob's first progress after a graceful stop shows where it stopped (V5b). After a SIGKILL the store keeps what it wrote but may restart a partial blob from 0, so kill tests check the end result (byte for byte), not the offset. A passing xUnit test's output isn't printed: write timings to a file (`BITBOOK_SOAK_REPORT`).
30. **Windows, read from CI (2026-12-31):** every test counts there since run 52915348154. What differs there: connecting to a **named pipe that doesn't exist waits for ever** unless given a limit (`LocalSocket.ConnectPipeAsync`; it also runs on Linux, so it's testable here); **replacing, moving or deleting a file anyone has open is refused** with "Access to the path is denied" (`UnauthorizedAccessException` or `IOException`, by `HResult`), so use `PatientFile`; pipes have no file to wait for; no Unix file modes. A timing-dependent test can often be reproduced on Linux by adding one `Task.Delay` where Windows is slow.
31. **"The condition never became true" in one stress run of many is often a real gap, not a slow test** (TODO 5.36, 5.37): with a check every 5 seconds or a wait of 30, slowness alone doesn't explain it. Name the two steps that could swap or lie apart, put a `Task.Delay` of seconds between them, and run that test: if it now fails every time, that's the bug. Keep a test that forces the order (a file saved in two steps, a `DelegatingHandler` that holds one call back).
32. **Upgrading iroh** (TODO 5.45): move all five pins together with `n0-mainline`, `netdev` (the version netwatch uses), `blake3` and `bytes` in `Cargo.toml`, `IROH_VERSION` in `service.rs`, the copies in `vendor/` (its README), and the relay recipe (`deploy/relay`, then `check-locally.sh`). Then the soak, `v2_trace.sh` and a run against the last test build: two versions have to talk to each other.
33. **`cargo clippy` also lints path dependencies**: `--no-deps` keeps it to our code. Warnings in `vendor/` are silenced in that copy's own `[lints]`.
34. **Known holes:** RustSec's list doesn't have everything; iroh's authors publish some notices only on their repositories (`gh api repos/n0-computer/<name>/security-advisories`). `packaging/known-holes.py` reads both.
35. **Tests that touch files in a running daemon's folder** use `PatientFile` (`Delete`, `Move`), never `File`: on Windows the daemon may be reading the file at that moment, and the test fails once in many runs (TODO 5.46).

## Proving a rule works

To check that an analyzer or architecture rule really fires:
1. Add a temporary probe file that violates it.
2. Build or test, and confirm it fails.
3. Delete the probe and confirm `git status` is clean.
