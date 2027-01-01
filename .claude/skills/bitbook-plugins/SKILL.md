---
name: bitbook-plugins
description: How BitBook plugins are written, packed and tested (BitBook.Plugins.Sdk, BitBook.Plugins.Testing, plugins/, the host in BitBook.Plugins.Host) and the traps already hit (socket path length, "running" before connected, bubblewrap, UiKit vs the proto's Ui, mutants that don't build). Use before changing the plugin host, the plugin API, the SDK, a sample plugin, or a plugin test.
---

# BitBook plugins

Contracts: [docs/design/plugin-api.md](../../../docs/design/plugin-api.md), [src/BitBook.Plugins.Host/AGENTS.md](../../../src/BitBook.Plugins.Host/AGENTS.md), [plugins/AGENTS.md](../../../plugins/AGENTS.md). Decisions: ADR-0010, ADR-0015.

## Writing one

- Start from `plugins/template/MyPlugin` (copy, rename, edit `plugin.toml`). The `.csproj` imports `plugins/Plugin.targets`, which builds it and packs `bin/<config>/net10.0/<Name>.bbplugin`.
- `plugin.toml`: contributions need `ui.contribute`, `[[commands]]` need `commands`; the parser refuses otherwise. `entry` is `lib/<Name>.dll`.
- In the plugin: `Command("id", handler)`, `On("chat.received", handler)`, `Context.ShowAsync(id, UiKit.Panel(...))`, background work on `Stopping`. The UI builders are **`UiKit`**: a class named `Ui` clashes with the proto's `Ui` service whenever both namespaces are imported.
- **Upload with `Context.Publishing.UploadAsync(name, stream, ct)`**, never by hand with `UploadMedia`: a client stream the host refuses early fails its write as `Cancelled` (about 1 in 8,000 under load, so a test for it plays the host: `UploadTests`), and only `ResponseAsync` says why (TODO 5.38). The same goes for any client-streaming call added later.
- A post action invokes the command named by its **contribution id** (with the post); a switch field arrives as `"true"`/`"false"`.
- `params UiElement[]` doesn't take a spread (`.. list`) among plain arguments: pass a collection expression `[a, .. list, b]`.

## Testing one

- In process: `PluginTestHost.StartAsync(new MyPlugin(), manifest, grants, fakeBitBook, workDir, clock)`, then `InvokeAsync`, `Contribution(id)`, `Backend.Posts`/`Notifications`/`Chat(...)`. It's the real host, so refusals and limits are real.
- **Events:** the plugin subscribes after it starts; wait for `FakeBitBook.HasSubscribers` before `Receive`/`Raise`, or the event is lost.
- A `ManualClock` (only `GetUtcNow` overridden) moves rate limits and reminders; timers still run in real time, so pass short intervals.
- Out of process: `PluginManager` with `FakeBitBook`, short `PluginTimings`, and the package from `PluginFixtures.Package("test/Misbehaving")`. A test project that needs a package references the plugin project with `ReferenceOutputAssembly="false"` (built first, never loaded).
- **Socket paths are limited to about 104 bytes:** sockets go under `tests/.run/` (`PluginFixtures.NewScratch`), never the test output folder.
- Comparing manifests: records holding lists compare the lists by reference; compare the `plugin.toml` bytes instead.

## Host traps already hit

- **A plugin is "running" only once its channel is open.** Marking it running when the process started offered its commands too early ("isn't running" on the first invoke). Tests wait with an `echo` invoke loop.
- **No static events** in the host: integration tests run several daemons in one process, and a static event crosses between them. Events live on the session or the manager.
- **bubblewrap:** `--unshare-all` also cuts loopback (a plugin can't reach any local port, which the probe proves); only `/usr`, `/lib*`, `/bin`, `/etc/localtime`, the code, data and socket are inside. `dotnet` comes from `DOTNET_HOST_PATH` (set by `dotnet test` and the SDK) or the runtime's root; it must live under a bound path. **The order of arguments counts:** a `--tmpfs /tmp` after the binds hides a runtime under `/tmp`, so no plugin started from the AppImage (`SupervisionTests.APluginStartsWhenItsRuntimeIsUnderTmp`).
- **Windows AppContainer** (`AppContainerConfinement`, V12): Windows starts nothing in a container that isn't registered (error 2, "file not found", which points at the wrong thing) or without `LOCALAPPDATA` in the environment (error 203). A blocked connection waits instead of failing, so a probe needs a patient `HealthTimeout`. A cancelled run of tests reports only what ran: compare its total with a full run's before believing it.
- **Every Kestrel host is built with `--hostBuilder:reloadConfigOnChange=false`** (`PluginServer`, as `DaemonHost`): otherwise each one watches `appsettings.json` with an inotify instance, a per-user limit of 128 on Linux, and running plugins plus test hosts used them up ("The configured user limit (128) on the number of inotify instances").
- Plugin tests carry `[Fact(Timeout = PluginFixtures.TestTimeout)]` and take `TestContext.Current.CancellationToken` in their own body (analyzer xUnit1069): a hang fails with the test's name instead of stopping the whole run. An oversized gRPC message may surface as `Cancelled` rather than `ResourceExhausted` (the reset races the status), and its write may wait on HTTP/2 flow control: give it its own short limit.
- `Process.WaitForExit(TimeSpan)` blocks a thread: stop plugins with `WaitForExitAsync` and a grace token, then kill.
- The daemon passes a record's `generator` on only when it matches `<id>/<version>` (`DaemonCore.ShownGenerator`): it's free text in a friend's record.

## Mutation runs on the checks

- A mutant that stops using a `using`'d type fails the build with IDE0005 (warnings are errors) and proves nothing: keep the symbol in use (`GetBytes(presented)` vs itself, `|| post.Body.Length >= 0`). A mutant that makes a nullable dereference fails with CS8602 the same way.
- Every check in `PluginServices.cs` and `--unshare-all` in `Confinement.cs` has been shown necessary this way; a new check needs the same.
