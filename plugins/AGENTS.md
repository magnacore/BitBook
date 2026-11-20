# plugins/AGENTS.md

## Purpose

BitBook plugins built in this repository (TODO 4.15, 4.18): the samples people learn from, the template they start from, and test-only plugins the host's tests run.

## Ownership

Everything under `plugins/`. The SDK they use is `src/BitBook.Plugins.Sdk`; the contract is docs/design/plugin-api.md.

## Local Contracts

- **A plugin here is built like any author's:** it references `BitBook.Plugins.Sdk` and nothing else (no packages, no other projects; `ProjectReferenceTests.PluginsSeeOnlyTheSdk`), and imports `Plugin.targets`, which builds it framework-dependent and packs `<name>.bbplugin` (`plugin.toml` plus `lib/`) next to its output.
- Every plugin project is in `BitBook.slnx`, has a `plugin.toml` with the SPDX header and a GPL license, asks only for the permissions it uses, and works within its own data directory (it can't see anything else when sandboxed).
- **Layout:** `samples/` (shipped as examples: `MastodonImporter`, `Reminders`, `UiExample`), `template/MyPlugin` (the starting point to copy), `test/` (never shipped: `Misbehaving` crashes, hangs, floods and tries to escape on command, for `SupervisionTests`).
- Tests find packages at `plugins/<path>/bin/<configuration>/net10.0/<name>.bbplugin`; a test project that needs one references the plugin with `ReferenceOutputAssembly="false"` so it's built first.

## Work Guidance

- Samples show good practice: plain-words answers, `PluginResult.Failed` with a reason, handling `RESOURCE_EXHAUSTED`, untrusted input (archives, chat messages) read defensively, state saved in the data directory (written to a temporary file, then moved).

## Verification

- `tests/BitBook.Plugins.Tests/SampleTests.cs` runs each sample in process (`PluginTestHost`) and checks every package.

## Child DOX Index

None.
