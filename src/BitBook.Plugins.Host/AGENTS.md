# src/BitBook.Plugins.Host/AGENTS.md

## Purpose

The plugin host inside the daemon (TODO 4.14, ADR-0015): installs plugins after consent, runs each as its own confined process with its own server, socket and token, checks every call against what the user granted, and supervises them. It's the security boundary between a plugin and the user's account (THREAT_MODEL A10).

## Ownership

Everything under `src/BitBook.Plugins.Host/`. The contract it serves is `src/BitBook.Contracts/Protos/plugin.proto` and docs/design/plugin-api.md; the manifest, scopes, UI tree and package rules are `BitBook.Plugins.Abstractions`. The daemon side (the backend, the lifecycle, the API calls) is `src/BitBook.Daemon/Plugins/` and `DaemonGrpcService.Plugins.cs`.

## Local Contracts

- **The host never does the work itself:** everything a plugin may do goes through `IPluginBackend`, which the daemon implements with its own calls (signed by the device, through the single writer). The host checks first; the backend does.
- **Every call is checked** in `PluginServices.cs`, before the backend sees it:
  - the token (`PluginTokenInterceptor`, constant time) and Hello first;
  - the scope (`PluginSession.Require`/`RequireAny`); a post the plugin may not read looks the same as a missing one (`NotFound`);
  - edits and deletes only of own posts whose `generator` starts with `<plugin id>/`;
  - the limits (`PluginLimits`: posts, chats, notifications, media, printed lines; kept per plugin by `PluginManager`, so a restart doesn't start them again; waiting uploads in the session), upload names (`[A-Za-z0-9._-]`, not starting with `.`) and handles (32 hex digits, this plugin's staging only), message size (`PluginServer.MaxMessageBytes`);
  - UI only for declared contribution ids, and only trees `UiTree.TryParse` accepts.
  A new call or service gets the same checks, and a test in `HostSecurityTests` that fails without them (mutation run).
- **Who wrote an update** (`PluginManager.IsAnotherAuthor`, TODO 5.43): one not signed by the installed version's author needs the confirmation and is flagged to the clients; grants are never ticked for it.
- **One plugin, one server:** `PluginServer` serves one `PluginSession` on one socket; sessions never share state. Events reach a plugin only when its permissions cover the kind (`EventsService.MayKnow`).
- **Running means connected:** a plugin is offered (commands, contributions) only once its channel is open.
- **Supervision** (`PluginManager.RunningPlugin`): health pings; a crash or a silent plugin restarts after `PluginTimings.Backoff`; 3 crashes in 10 minutes turn it off with a notification. Nothing a plugin does may throw into the daemon. A plugin's server stops through `PluginServer.StopAsync`, which waits at most `StopGrace` (5 s) for open calls, so a broken or endless stream never holds up a lock, restart or removal.
- **Files:** code in `.local/plugins/<id>/<version>/` (staged, then moved), the registry in `.local/plugins/plugins.json`, data in `.local/plugins-data/<id>/`, uploads in `.local/plugins-staging/<id>/`, the log in `.local/logs/plugins.log` (one line per action, newlines flattened; 4 MiB, then `plugins.old.log`). A plugin's staging folder is emptied when it starts. Removing moves data to `.local/trash/`; nothing here deletes user data.
- **Confinement** (`Confinement.cs`): `BubblewrapConfinement` on Linux (no network, no user files, code read-only; an empty `/tmp` is mounted **before** the binds, or it hides a .NET that lives under `/tmp`, as the AppImage's does); `AppContainerConfinement` on Windows (the same limits; the identity comes from the data folder's path, is admitted to the plugin's pipe and folders by name, and is registered with Windows only while the plugin runs); `NoConfinement` elsewhere, whose level text the consent dialog shows, and installs then need `confirmed`. A sandbox that can't be set up means the plugin doesn't start, never that it runs without one. `WindowsProcess` holds the calls into Windows: its environment, its three inherited handles and its job are lists of what a plugin gets, so nothing is added without a reason written beside it.

## Work Guidance

- Refusals are `RpcException`s with the status the design names (`PERMISSION_DENIED`, `RESOURCE_EXHAUSTED`, `INVALID_ARGUMENT`) and a plain-words message; the manager's refusals are `InvalidOperationException`s with a message for the user.
- Times come from the injected `TimeProvider`, so tests can move the clock (rate limits, crash windows).

## Verification

- `tests/BitBook.Plugins.Tests`: `HostSecurityTests` (the malicious-plugin suite, in process), `SupervisionTests` (real plugin processes in the system's sandbox: confinement, grants, crashes, hangs, removal), `SampleTests`, `WindowsSandboxTests` (only GitHub's Windows can run them: `gh workflow run try.yml`, see the root contract).
- `tests/BitBook.Integration.Tests/CliTests.Plugins.cs`: a real daemon, the CLI and a sample plugin end to end.

## Child DOX Index

None.
