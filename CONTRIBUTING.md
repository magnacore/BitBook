# Contributing to BitBook

Thank you for helping. BitBook is a private, friend-to-friend social network with no central server, so every change has to keep two promises: **nothing reaches anyone you didn't approve**, and **nothing is trusted without being verified**. This guide explains how to work here so your change can be merged.

By taking part you agree to follow the [code of conduct](CODE_OF_CONDUCT.md). Security problems go through [SECURITY.md](SECURITY.md), never a public issue.

## Before you start

Read these, in this order:

1. [README.md](README.md): what BitBook is.
2. [AGENTS.md](AGENTS.md): the rules for everyone working on the code, people and coding agents alike. Its **invariants** are not negotiable without a spec change. Every folder with its own rules has an `AGENTS.md` too; read the ones on the way to the files you change.
3. [TODO.md](TODO.md): the plan. Work follows it in order; if you want to do something that isn't there, open an issue first so it can be added.
4. The document your change touches: [SPEC.md](SPEC.md) for formats and the protocol, [DESIGN.md](DESIGN.md) for the GUI, [THREAT_MODEL.md](THREAT_MODEL.md) for anything security-related.

For a larger change, open an issue to discuss it before you write the code.

## Setting up

You need the **.NET 10 SDK** and **Rust 1.97 or later** (with `rustfmt` and `clippy`). Then:

```bash
./build.sh            # everything CI checks: restore, build, format, tests (.NET and Rust), coverage
./build.sh dotnet     # .NET only
./build.sh rust       # the Rust networking sidecar only
```

Set `DOTNET` and `RUST_BIN` if your tools aren't where `build.sh` expects them. Always set `DOTNET_CLI_TELEMETRY_OPTOUT=1` when you run `dotnet` yourself: BitBook has no telemetry, and that includes its build.

Heavier checks, not part of the default build: `./build.sh soak` (large transfers through real daemons) and `./build.sh scale` (150 friends and six months of posts).

## How changes are made

- **Branches (GitFlow):** work on `feature/<todo-id>-<short-name>` from `develop`, for example `feature/5.11-user-docs`. `main` holds releases only.
- **Tests first.** Write the test that shows the problem or the new behaviour, see it fail, then make it pass. Sync logic is tested against the in-memory network and with several real daemons; parsers get property or fuzz tests.
- **Spec first.** A change to a file format, a message, an access rule or the folder layout updates [SPEC.md](SPEC.md) and its test vectors in the same change, following SPEC §17.1 (a wording fix is a patch, a compatible addition a minor version, anything else a major one). Where the code and the spec disagree, the code is fixed.
- **Keep the documents true.** Update the closest `AGENTS.md` when you change how a part works, the threat model when you change what's protected, and tick the task in TODO.md with a line in its progress log.
- **`./build.sh` must pass** before a merge, including the line-coverage gate for the protocol core (at least 90%).
- Keep each pull request to one task, with a description of what changed and why.

## Code conventions

- **C#:** .NET 10, nullable references on, warnings are errors, file-scoped namespaces, `async` all the way with a `CancellationToken`, XML documentation on public APIs. **No `var`**: write the type (the build enforces it).
- **Rust:** no `unsafe`, `clippy -D warnings` (pedantic), `--locked`.
- **One writer:** only the daemon writes the folder and the index, through its single writer queue. Parallel work never bypasses it.
- **Crypto** only through the vetted libraries already in use (NSec/libsodium, BLAKE3), with domain-separated signatures. No hand-made primitives.
- **No central services:** never add code that contacts a server outside the protocol (no n0 services, no analytics, no update pings).
- **Exact bytes:** signed Markdown and JSON use LF and UTF-8; don't reformat test vectors.
- The GUI uses Material 3 design tokens only (no colours or sizes written into views); see [DESIGN.md](DESIGN.md).

## Dependencies

Every dependency is pinned exactly, with lock files. A **new** dependency, or a changed version of a pinned one, needs the maintainer's approval first: say what it's for, its license, and why existing code can't do it. Licenses must be compatible with GPL-3.0-or-later (MIT, Apache-2.0, BSD and ISC are fine).

## License

BitBook is licensed under the [GNU General Public License v3.0 or later](LICENSE), and so are your contributions to it. Every source file starts with an SPDX header:

- C#, Rust and `.proto`: `// SPDX-License-Identifier: GPL-3.0-or-later`
- TOML and shell: `# SPDX-License-Identifier: GPL-3.0-or-later`

Plugins built on the BitBook plugin SDK are GPL too. To write one, start from `plugins/template/` and read [plugins/AGENTS.md](plugins/AGENTS.md).
