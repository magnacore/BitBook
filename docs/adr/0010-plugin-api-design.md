# ADR-0010: Plugin API design (`bitbook.plugin.v1`)

- **Status:** Accepted (2026-09-25). macOS: unsandboxed with a clear warning (owner decision).
- **Date:** 2026-09-25
- **TODO:** D3

## Context

ADR-0008 set out-of-process, permissioned, GPL plugins. The concrete contract was open: package, manifest, permissions, transport, UI and confinement. V12 showed that confinement is proven on Linux, feasible on Windows and uncertain on macOS.

## Decision

As specified in [docs/design/plugin-api.md](../design/plugin-api.md):
- **Package** `.bbplugin`: a ZIP of a framework-dependent .NET 10 build, `plugin.toml`, and an optional author signature, verified through the author's identity-signed device list.
- **Manifest** with a required GPL license and an explicit list of permissions.
- **Permission scopes**, denied by default and consented in plain language. There's no scope for keys, the folder, the network identity, devices or friend management. Per-plugin rate limits apply.
- **Provenance:** plugin-created records carry `generator` (SPEC §6.1), and all actions are logged.
- **Transport:** gRPC over a per-plugin local socket or pipe, with a one-time token on an inherited descriptor. The package is versioned `bitbook.plugin.v1`.
- **Declarative UI** limited to the DESIGN.md §6 components.
- **Lifecycle:** verify, consent, confine, supervise (auto-disable after 3 crashes in 10 minutes), and re-consent when new permissions are requested.
- **Confinement:** bubblewrap or Landlock on Linux, AppContainer on Windows. **macOS plugins run unsandboxed, with a prominent warning and an extra confirmation at install** (owner decision).

## Alternatives considered

- **In-process plugins:** rejected in ADR-0008.
- **Plugins shipping their own UI:** inconsistent, and unsafe, and it wouldn't work on mobile.
- **One shared socket for all plugins:** it can't attribute calls or revoke one plugin cleanly.

## Consequences

- Plugins are safe by construction, as far as the OS allows, and visibly attributed.
- There's more host work: packaging, consent, the sandbox launcher per OS and supervision (TODO 4.13–4.19, about 1–2 months, plus 3–5 weeks for sandboxing).
- On macOS, a malicious plugin could read the plaintext folder and use the network. The warning, the signature display and the author's reputation are the only protections there (THREAT_MODEL A10).

## References

docs/design/plugin-api.md, ADR-0008, docs/validation/V12.md, DESIGN.md §9 and §11, SPEC §6.1, §11.5.
