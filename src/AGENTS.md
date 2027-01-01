# src/AGENTS.md

## Purpose

All C# production code: the libraries, the daemon, the CLI, the shared UI, the desktop head and the plugin system.

## Ownership

Every project under `src/`, except where a child AGENTS.md below takes over. Repo-wide rules (invariants, conventions, license, Git workflow) stay in the root `AGENTS.md`.

## Local Contracts

**Projects and allowed references.** Arrows mean "may reference". Nothing else is allowed, and `tests/BitBook.Architecture.Tests` enforces the key rules.

| Project | Role | May reference |
|---|---|---|
| `BitBook.Core` | Identity, signing, encryption, file formats, folder layout, manifests, feed state, settings | nothing |
| `BitBook.Index` | SQLite cache of the folder | Core |
| `BitBook.Net` | `INetworkTransport`, sidecar transport and supervisor, in-memory transport | Core, Contracts |
| `BitBook.Sync` | Feed sync engine | Core, Net, Index |
| `BitBook.Contracts` | `.proto` contracts (daemon, box, sidecar, plugin APIs), and what the processes share about the platform: `LocalSocket` (Unix socket or Windows pipe), `PatientFile` | nothing |
| `BitBook.Plugins.Abstractions` | Plugin manifest, permissions, API version | nothing |
| `BitBook.Plugins.Sdk` | SDK for plugin authors (GPL-3.0-or-later) | Plugins.Abstractions, Contracts |
| `BitBook.Plugins.Host` | Plugin host inside the daemon (see child doc) | Plugins.Abstractions, Contracts, Core |
| `BitBook.Plugins.Testing` | Test helpers for plugin authors (GPL-3.0-or-later): the real host in process over `FakeBitBook` (`PluginTestHost`) | Plugins.Sdk, Plugins.Host |
| `BitBook.Daemon` (`bitbookd`) | The only writer of the folder and index; with `--box`, the supervisor of a box's daemons | Core, Sync, Net, Index, Contracts, Plugins.Host |
| `BitBook.Cli` (`bitbook`) | Thin gRPC client: every command is one or a few daemon calls (`CliApp`, commands by area; `plugin …` downloads an `https://` package link to a temporary file, the one network access it makes; `box …` talks to a box's supervisor and to the places' daemons). No state of its own, never touches the folder. Prompts and errors go to stderr, answers to stdout (`--json`: one JSON object per line); exit codes 0 done, 1 refused, 2 usage, 3 no daemon. Passphrases are read without echo, never taken as arguments. Everything shown goes through `PlainTextWriter` (control characters as symbols), since names and posts are what friends wrote. | Contracts |
| `BitBook.App` | Shared Avalonia UI (see child doc) | Contracts, Plugins.Abstractions |
| `BitBook.Desktop` (`BitBook`) | Desktop head: `BitBook [--folder <path>]`. The folder, starting `bitbookd` when none answers (next to the app or on `PATH`), starting it at sign-in (`StartAtSignIn`: one entry of the user's per folder, brought up to date at every start; `--background` only starts the daemon), webcam QR through FFmpeg (`WebcamQrScanner`: greyscale frames over a pipe, never on disk), notifications (`notify-send`, `osascript`; none on Windows yet), the tray icon, the libmpv media engine | App, Contracts, Media.Mpv |
| `BitBook.Media.Mpv` | The libmpv engine behind `IMediaEngine` (ADR-0012, TODO 4.6b): P/Invoke without `unsafe`, commands only with `mpv_command_async`, status from observed properties on an event thread (never a blocking mpv call on the UI or render thread, V13; the event thread makes them only while mpv waits for it in the `on_preloaded` hook, which chooses the decoding), the picture through the render API into an `OpenGlControlBase`. A file is only ever read as media: no playlists, no network, nothing beside it (`MpvPlayer.OnlyTheFile`, TODO 5.26). libmpv comes from `BITBOOK_LIBMPV`, next to the app, or the system; the event loop stops before the handle is destroyed, and the handle only after every render context is freed. Follow the `bitbook-media` skill | App |

- **Files and folders are moved, replaced and deleted only through `PatientFile`** in the daemon and the plugin host (`FileRulesTests`): Windows refuses while anyone has the file open, even for a moment.
- **Connecting to a local endpoint** goes through `LocalSocket.ConnectAsync`: where nothing listens it's a `SocketException` on every platform, never an endless wait. Never wait with .NET's own `NamedPipeClientStream.ConnectAsync(timeout)`: it holds a pool thread for the whole wait.
- **Every `ProcessStartInfo` sets `CreateNoWindow = true`** (`FileRulesTests`), or Windows opens a console window for each program BitBook starts.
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
| [BitBook.Core/AGENTS.md](BitBook.Core/AGENTS.md) | Protocol core: namespaces, crypto and strictness rules, vector-first testing |
| [BitBook.Daemon/AGENTS.md](BitBook.Daemon/AGENTS.md) | `bitbookd`: folder lock, private API socket, state machine, key handling |
| [BitBook.Net/AGENTS.md](BitBook.Net/AGENTS.md) | Network boundary: no generated types leak, wanted-state replay, supervision, contract-tested fake |
| [BitBook.Index/AGENTS.md](BitBook.Index/AGENTS.md) | SQLite index: a rebuildable cache, one writer, one copy per record, safe search |
| [BitBook.App/AGENTS.md](BitBook.App/AGENTS.md) | Shared UI: platform-neutral rules, platform services, adaptive layouts |
| [BitBook.Plugins.Host/AGENTS.md](BitBook.Plugins.Host/AGENTS.md) | Plugin host: every call checked, one server per plugin, supervision, files, confinement |
