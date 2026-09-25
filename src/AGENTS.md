# src/AGENTS.md

## Purpose

All C# production code: the libraries, the daemon, the CLI, the shared UI, the desktop head and the plugin system.

## Ownership

Every project under `src/`, except where a child AGENTS.md below takes over. Repo-wide rules (invariants, conventions, license, Git workflow) stay in the root `AGENTS.md`.

## Local Contracts

**Projects and allowed references.** Arrows mean "may reference". Nothing else is allowed, and `tests/BitBook.Architecture.Tests` enforces the key rules.

| Project | Role | May reference |
|---|---|---|
| `BitBook.Core` | Identity, signing, encryption, file formats, folder layout, manifests | nothing |
| `BitBook.Index` | SQLite cache of the folder | Core |
| `BitBook.Net` | `INetworkTransport`, sidecar transport and supervisor | Core |
| `BitBook.Sync` | Feed sync engine | Core, Net, Index |
| `BitBook.Contracts` | `.proto` contracts (daemon, sidecar, plugin APIs) | nothing |
| `BitBook.Plugins.Abstractions` | Plugin manifest, permissions, API version | nothing |
| `BitBook.Plugins.Sdk` | SDK for plugin authors (GPL-3.0-or-later) | Plugins.Abstractions, Contracts |
| `BitBook.Plugins.Host` | Plugin host inside the daemon | Plugins.Abstractions, Contracts, Core |
| `BitBook.Daemon` (`bitbookd`) | The only writer of the folder and index | Core, Sync, Net, Index, Contracts, Plugins.Host |
| `BitBook.Cli` (`bitbook`) | Thin gRPC client | Contracts |
| `BitBook.App` | Shared Avalonia UI (see child doc) | Contracts, Plugins.Abstractions |
| `BitBook.Desktop` (`BitBook`) | Desktop head | App |

- Libraries never reference UI projects, executables or Avalonia.
- A new project must be added to `BitBook.slnx` (a test checks this), must use central package versions, and must get a row in this table.
- Packages are declared only in `Directory.Packages.props` (versions) and referenced without versions.

## Work Guidance

- Public APIs carry XML doc comments (`GenerateDocumentationFile` is on, and missing docs fail the build).
- Logging uses `[LoggerMessage]` source-generated methods.
- Services are composed with `Microsoft.Extensions.DependencyInjection`. Constructor injection uses primary constructors, with fields in `_camelCase`.
- Types are `internal` or `sealed` unless they're designed for extension or use outside the assembly.
- Every `.cs`, `.axaml` and MSBuild file starts with the SPDX header.

## Verification

- `./build.sh dotnet` (locked restore, build with warnings as errors, format check, tests)
- `tests/BitBook.Architecture.Tests`, which covers project boundaries and headers

## Child DOX Index

| Path | Covers |
|---|---|
| [BitBook.App/AGENTS.md](BitBook.App/AGENTS.md) | Shared UI: platform-neutral rules, platform services, adaptive layouts |

Planned children, created when their rules become concrete:
- `BitBook.Core/` (formats, crypto, test vectors). `Resources/Bip39/english.txt` is the official BIP39 word list (verified SHA-256 `2f5eed53a4727b4bf8880d8f3f199efc90e58503646d9ff8eff3a2ed3b24dbda`), shared with the test-vector generator. Never edit it.
- `BitBook.Daemon/` (single writer, API versioning)
- `BitBook.Plugins.Host/` (plugin security)
