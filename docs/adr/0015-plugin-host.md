# ADR-0015: The plugin host: one server per plugin, its token on stdin, bubblewrap on Linux

- **Status:** Accepted
- **Date:** 2026-11-20
- **TODO:** 4.14

## Context

ADR-0010 fixed the plugin contract: a per-plugin local socket, a one-time token on an inherited descriptor, permissions checked on every call, supervision, and OS confinement where it's feasible (V12). Building the host left four choices open: how each plugin's API is served, how the token travels, what "running" means, and what removing a plugin does with its data. AGENTS.md asks never to risk data, and the daemon must never be affected by a plugin.

## Decision

- **One server per plugin.** Each running plugin gets its own Kestrel gRPC server on its own Unix socket (`p-<hash of id>.sock`, 0600) in the daemon's private directory, serving only `plugin.proto`. Its session (grants, limits, contributions, token) is the only state the services see, so one plugin can never act as another.
- **The token goes on the plugin's stdin** (an inherited descriptor, the sidecar's way, SPEC §11.5): 32 random bytes, never in an argument or the environment. The plugin sends it back in `bitbook-plugin-token` on every call; it's compared in constant time, and every call but `Hello` waits for `Hello`.
- **A plugin runs once it has connected.** Until its channel is open it's "starting", and its commands and contributions aren't offered.
- **Confinement:** bubblewrap where it's installed (Linux, outside Flatpak): no network, no user files, its code read-only at `/plugin`, its data at `/data`, its socket at `/run/bitbook.sock`. On Windows, since 2026-12-31 (TODO 5.3), an AppContainer with no capabilities: the same limits, under an identity of the plugin's own, registered with Windows while it runs. Elsewhere (macOS by ADR-0010; Linux without bubblewrap) it runs unconfined, and installing it needs an extra confirmation.
- **Removing a plugin keeps its data:** its code is deleted, its data directory moves to `.local/trash/plugin-<id>-<time>/`.
- **Records keep the plugin's `generator`; clients see it only when well formed** (`<id>/<version>`), because in a friend's record it's free text.

## Alternatives considered

- **One server for all plugins, telling them apart by token:** one bug in the dispatch would let a plugin act as another; separate servers make that impossible by construction.
- **The token in an environment variable:** readable through `/proc/<pid>/environ` by the same user, and inherited by any child.
- **Deleting a removed plugin's data:** irreversible, and an importer's state or a bot's reminders may be what the user wanted back.
- **Landlock instead of bubblewrap:** needs a helper of our own and a newer kernel; bubblewrap is packaged everywhere and V12 proved it.

## Consequences

- Each running plugin costs one small Kestrel server in the daemon (a few MB), acceptable for a handful of plugins.
- A plugin can't reach the network or the folder on Linux and Windows; tests prove it with a plugin that tries.
- The trash grows with removed plugins' data until the user empties it.

## References

ADR-0008, ADR-0010, docs/design/plugin-api.md §5–§8, THREAT_MODEL A10, SPEC §6.1 and §11.5, TODO 4.14 and the Decisions log (2026-11-20).
