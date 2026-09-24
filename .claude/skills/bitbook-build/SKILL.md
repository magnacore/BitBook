---
name: bitbook-build
description: How to build, test and lint BitBook on this machine (.NET 10 and Rust toolchain paths, telemetry off, build.sh), plus the non-obvious toolchain gotchas already solved. Use before running any dotnet or cargo command in this repo, or when a build or test fails in a surprising way.
---

# Building and testing BitBook

## Toolchains (they're not on PATH)

| Tool | Location |
|---|---|
| .NET 10 SDK 10.0.302 | `/opt/anaconda3/envs/dotnet/lib/dotnet/dotnet` |
| Rust 1.97.1 (cargo, rustfmt, clippy) | `/opt/anaconda3/envs/rustvenv/bin` (no `rustup`) |

Always set `DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1`. BitBook allows no telemetry. Never install tools: ask the owner.

## One command

```bash
./build.sh            # everything CI runs
./build.sh dotnet     # locked restore, build, format check, tests
./build.sh rust       # fmt --check, clippy -D warnings, tests, build (--locked)
```

## Gotchas already solved (don't rediscover them)

1. **`dotnet test` fails with "Testing with VSTest target is no longer supported"**: xUnit v3 (4.x) runs on Microsoft.Testing.Platform. `global.json` has `"test": { "runner": "Microsoft.Testing.Platform" }`. Run `dotnet test --solution BitBook.slnx`. Don't add `Microsoft.NET.Test.Sdk` or `xunit.runner.visualstudio`.
2. **`EnableGenerateDocumentationFile` error in test projects**: IDE0005 (unnecessary usings) only runs on build when `GenerateDocumentationFile` is true. Keep it on and suppress `CS1591` in tests instead.
3. **Naming violations pass the build but fail `dotnet format`**: IDE1006 needs `dotnet_diagnostic.IDE1006.severity = error` to be enforced during builds (already in `.editorconfig`). Instance fields are `_camelCase`. Constants and `private static readonly` fields are PascalCase.
4. **Clippy `doc_markdown` flags "BitBook"**: it's the product name. It's allowed in `native/bitbook-net/clippy.toml` (`doc-valid-idents = ["BitBook", ".."]`). Put real code names in backticks.
5. **No `rustup`**: `rust-toolchain.toml` has no effect. The minimum version is `rust-version` in `Cargo.toml`. Only the `x86_64-unknown-linux-gnu` target is installed.
6. **`using BitBook.Core;` inside `namespace BitBook.Core.Tests` is IDE0005**: parent namespaces are already in scope.
7. **Lock files**: restore is `--locked-mode` in `build.sh`. After changing packages, run a normal `dotnet restore` once to update `packages.lock.json`, then commit the lock files.

## Proving a rule works

To check that an analyzer or architecture rule really fires:
1. Add a temporary probe file that violates it.
2. Build or test, and confirm it fails.
3. Delete the probe and confirm `git status` is clean.
