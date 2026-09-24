# ADR-0008: Out-of-process C# plugins, licensed GPL

- **Status:** Accepted
- **Date:** 2026-09-24

## Context

BitBook must be extendable with C# plugins. .NET has no in-process sandbox, so a plugin loaded into the daemon could read keys and every private post, and bypass the protocol rules.

## Decision

- Plugins run **in their own process** and use a **versioned, permissioned gRPC plugin API** (`bitbook.plugin.v1`).
- They **never get keys and never write the folder directly**.
- Their UI contributions are **declarative** and rendered by `BitBook.App`.
- The SDK, the abstractions and `plugin.proto` are **GPL-3.0-or-later**, so plugins must be GPL.
- OS-level sandboxing is researched in Stage 0 (V12).

## Alternatives considered

- **In-process plugins (AssemblyLoadContext):** full trust over keys and data.
- **Plugins after v1.0:** schedule relief, but it misses the requirement.

## Consequences

- About 1–2 months of extra work.
- A malicious plugin can still read plaintext files as an OS process, until OS sandboxing is applied. This is documented honestly.
- The plugin API is in the security review's scope.

## References

Analysis §9.1. AGENTS.md invariant 12. TODO V12, D2, D3, 4.13–4.19.
