# BitBook Plugin API (`bitbook.plugin.v1`)

- **Status:** 1.0 (implemented, TODO 4.13–4.19, 2026-11-20). Draft 0.2 (TODO D3, 2026-09-25) had the owner's macOS decision (§8).
- **Background:**
  - analysis §9.1 and ADR-0008: out-of-process plugins, GPL
  - docs/validation/V12.md: OS sandboxing
  - DESIGN.md §11: declarative UI
- **Decision records:** ADR-0010 (the contract), ADR-0015 (the host).

## 1. Principles

1. **Out of process, least privilege.** A plugin is a separate program. It holds **no keys**, **never touches the folder**, and can only do what its **granted permissions** allow (AGENTS.md invariant 12).
2. **Same rules as the user.** Everything a plugin publishes goes through the daemon's normal publish pipeline: it's signed by the device, limited to an audience, verified and indexed. A plugin can't do anything the user couldn't.
3. **Declarative UI only.** Plugins describe UI as data, and BitBook renders it with its own components (DESIGN.md §6), so the app stays consistent and works on every screen size.
4. **Confined where the OS allows it** (V12), and honest about it where it doesn't.
5. **GPL.** The SDK and this API are GPL-3.0-or-later, so plugins must be GPL too (ADR-0008).

## 2. Package format (`.bbplugin`)

A ZIP archive:

```
plugin.toml                 # manifest (§3)
lib/                        # framework-dependent .NET 10 build: <Entry>.dll plus its dependencies
assets/                     # optional icons and other resources
signature.json              # optional author signature (§2.1)
```

- Plugins are **framework-dependent .NET 10** assemblies, run with the .NET runtime that BitBook ships. One package works on every OS.
- Maximum package size is 50 MiB. Paths use `/`, with no `..` and no absolute paths, and no symlinks. The manifest's texts hold no control characters.

### 2.1 Author signature

```json
{ "format": 1, "type": "plugin-signature", "plugin": "org.example.importer", "version": "1.2.0",
  "files": { "plugin.toml": "blake3:…", "lib/Importer.dll": "blake3:…" },
  "author": "bb1q…", "signer": "bbs1q…", "author_devices": { /* author's identity-signed devices.json */ },
  "sig": "ed25519:…" }
```

- It's signed JSON (SPEC §2.4) by the author's device signing key, with tag `bitbook/v1/plugin`. It's verified through the embedded, identity-signed `devices.json`.
- Every file in the package MUST be listed with its BLAKE3 hash, and no extra files are allowed.
- The consent dialog shows **"Signed by Anna (bb1q…)"** when the author is a friend, the author's identity when they aren't, or **"Unsigned"**. Unsigned plugins can be installed after an extra warning.

## 3. Manifest (`plugin.toml`)

```toml
# SPDX-License-Identifier: GPL-3.0-or-later
id = "org.example.importer"          # reverse-DNS, [a-z0-9.-], unique per installation
name = "Facebook export importer"
version = "1.2.0"                    # semantic version
api = "bitbook.plugin.v1"
license = "GPL-3.0-or-later"         # required, must be GPL-3.0-or-later (or "GPL-3.0-only")
authors = ["Anna Example"]
description = "Imports posts and photos from a Facebook data export."
homepage = "https://example.org/importer"
entry = "lib/Importer.dll"
min_bitbook = "1.0.0"

permissions = ["posts.write:main", "media.write", "ui.contribute", "commands"]

[[commands]]
id = "import"
title = "Import a Facebook export…"

[[ui.contributions]]
placement = "settings-page"          # panel | post-action | settings-page | command-palette
id = "importer-settings"
title = "Importer"
```

- An unknown `api`, a missing or incompatible `license`, or a permission not listed in §4 means **the install is refused**.

## 4. Permissions

Permissions are **denied by default**, shown in plain language at install, and revocable at any time in Settings → Plugins. Every API call is checked against them.

| Scope | Grants | Plain-language consent text |
|---|---|---|
| `timeline.read` | Read posts, comments and reactions the user can see, in all audiences | "Read your timeline" |
| `posts.read:<audience>` | Read posts of one audience only (for example `posts.read:aud-close`): posts in feeds of that name, the user's and friends' (`main` is everything shared with friends) | "Read posts shared with Close friends" |
| `posts.write:<audience>` | Create posts, edits and deletes **of posts it created**, in one audience | "Post as you to Friends" |
| `chats.read` | Read chat conversations | "Read your chats" |
| `chats.write` | Send chat messages | "Send chat messages as you" |
| `media.read` | Read attachments of posts it may read | "Open photos and videos in posts it can read" |
| `media.write` | Upload attachments for its own posts and messages | "Attach photos and videos" |
| `friends.read` | Friends' display names, identity keys and audience membership (**never addresses or devices**) | "See your friends list" |
| `notifications` | Show notifications | "Show notifications" |
| `ui.contribute` | Register declarative UI (§6) | "Add screens and buttons" |
| `commands` | Register commands (menu and command-palette entries) | "Add commands" |

There's **deliberately no permission** for keys, raw folder access, the network identity, device management, pairing, friend requests, or settings outside the plugin's own.

**Rate limits** apply per plugin: at most 60 posts per hour (edits count), 300 chat messages per hour, 60 notifications per hour, 500 MiB of media uploads per day, 10 updates per second to one UI contribution and 120 printed lines per minute (each cut at 500 characters). At most 64 uploads wait to be posted, each for an hour. A restart doesn't start them again: the host counts per plugin, not per process (TODO 5.43). They're fixed in v1.0 (making them adjustable is a later setting). This stops a plugin from flooding friends, independently of the per-friend quotas on receivers (SPEC §16).

**Provenance:** records a plugin creates carry the front-matter field **`generator: <plugin id>/<version>`** (SPEC §6.1), and the GUI shows "via Importer". Every plugin action is logged locally to `.local/logs/plugins.log`, which starts a new file at 4 MiB and keeps one older one (`plugins.old.log`). A plugin's notification is shown with its name: "Reminders (plugin): …".

## 5. Transport and API

- **Transport:** gRPC over a local socket (SPEC §11.5). Each plugin gets **its own socket** (`p-<hash of id>.sock`, 0600, in the daemon's private directory) and **its own server**, which serves only this API, and a **one-time 32-byte token** on its **stdin** (an inherited descriptor, as for the sidecar), never in an argument or environment variable. The plugin sends the token back in the `bitbook-plugin-token` metadata entry on **every** call; it's compared in constant time. The first call must be `Hello` (its id and `api`); nothing else is answered before it (ADR-0015).
- **Started as:** `dotnet exec <code>/<entry> --bitbook-socket <socket> --bitbook-data <data dir>`; under bubblewrap the paths are `/plugin/<entry>`, `/run/bitbook.sock` and `/data`. The SDK reads them (§9).
- **Versioning:** the package is `bitbook.plugin.v1`. The host supports the current and the previous major version. A plugin whose `api` isn't supported is refused with a clear message.

```proto
// SPDX-License-Identifier: GPL-3.0-or-later
syntax = "proto3";
package bitbook.plugin.v1;

// Plugin → host
service Session {
  rpc Hello(HelloRequest) returns (HelloReply);          // token, plugin id, api → granted scopes
  rpc Channel(stream PluginMessage) returns (stream HostMessage); // host → plugin calls (commands, UI actions, shutdown)
}
service Timeline      { rpc ListPosts(ListPostsRequest) returns (stream Post); rpc GetPost(GetPostRequest) returns (Post); }
service Publishing    { rpc CreatePost(CreatePostRequest) returns (CreatePostReply);
                        rpc EditPost(EditPostRequest) returns (EditPostReply);
                        rpc DeletePost(DeletePostRequest) returns (DeletePostReply);
                        rpc UploadMedia(stream MediaChunk) returns (MediaHandle); }
service Chats         { rpc ListConversations(ListConversationsRequest) returns (stream Conversation);
                        rpc ListMessages(ListMessagesRequest) returns (stream ChatMessage);
                        rpc SendMessage(SendMessageRequest) returns (SendMessageReply); }
service Friends       { rpc ListFriends(ListFriendsRequest) returns (stream Friend); }
service Events        { rpc Subscribe(SubscribeRequest) returns (stream Event); }   // post.received, chat.received, friend.accepted, sync.completed
service Notifications { rpc Notify(NotifyRequest) returns (NotifyReply); }
service Ui            { rpc SetContribution(Contribution) returns (SetContributionReply); }  // declarative tree (§6)
```

- Each call fails with `PERMISSION_DENIED` when its scope isn't granted, `RESOURCE_EXHAUSTED` when a rate limit is hit, and `INVALID_ARGUMENT` for bad input.
- The message definitions are finalized with `BitBook.Contracts` (TODO 4.13), and this sketch fixes the services and the semantics.

## 6. Declarative UI

A contribution is a tree of nodes, as JSON on the wire inside `Contribution`, rendered only with DESIGN.md §6 components:

| Node | Properties |
|---|---|
| `panel` | `title`, `children` |
| `card` | `children` |
| `text` | `markdown` (the same Markdown subset as posts, with no raw HTML) |
| `list` | `items: [{ title, subtitle?, icon?, action? }]` |
| `button` | `label`, `style: filled \| tonal \| outlined \| text`, `action` |
| `chip` | `label`, `selected`, `action` |
| `text-field` | `id`, `label`, `value`, `multiline?` |
| `switch` | `id`, `label`, `value` |
| `dropdown` | `id`, `label`, `options`, `value` |
| `progress` | `value?` (indeterminate when absent), `label` |
| `settings-page` | `sections: [{ title, children }]` |

- An `action` is `{ "command": "<id>", "args": { … } }`. Activating it sends a `HostMessage` of type `invoke` on the plugin's `Channel`, including the current values of the tree's fields.
- **Limits:** 500 nodes, 64 KiB of text, and 10 updates per second per contribution.
- **No custom colours, fonts, images from the network or arbitrary layout.** Icons come from Material Symbols names, and images only from `assets/` or post media the plugin may read.
- **Placements:** `panel` (Me → Plugins → the panel: beside the list on wide layouts, its own page on compact), `post-action` (the post's actions; choosing it invokes the **command named by the contribution's id**, with the post's author and id), `settings-page` (Me → Plugins → the plugin) and `command-palette` (Me → Plugins → Commands, with the `[[commands]]`; invokes the command named by its id). A post action needs no tree.
- **Field values** go with every action of their contribution, by field id: a text field's text, a dropdown's choice, a switch's `"true"` or `"false"`. When the plugin updates its tree, what the user typed into a field stays, unless the plugin changed that field's value itself.
- An action's answer (`ok`, `message`) is shown to the user: a snackbar when it worked, the message as an error when it didn't.

## 7. Lifecycle (host)

1. **Install:** verify the package (layout, manifest, license, optional signature), then show the **consent dialog** (DESIGN.md §9): name, author and signature, license, package hash, permissions in plain language, and **confinement level** (§8). Then copy to `.local/plugins/<id>/<version>/`.
2. **Start:** when the daemon is unlocked and running, or when the plugin is enabled, the host starts it confined (§8), with its socket and token. It counts as **running once it has opened its channel**; until then it's "starting", and its commands and contributions aren't offered. Locking the daemon stops every plugin.
3. **Supervise:** health pings every 30 s; a plugin that leaves pings unanswered for 90 s is killed, which counts as a crash. A crashing plugin is restarted with backoff (1 s, 5 s, 30 s), and **turned off after 3 crashes in 10 minutes**, with a notification; the user may turn it on again. A command waits at most 30 s for its answer. A plugin crash never affects the daemon. What a plugin prints goes to `plugins.log`, a line at a time.
4. **Update:** a new version is verified again. If it asks for **new permissions, the user must consent again**, and the old version keeps running until they do. What was refused before stays refused unless the user ticks it. An update that isn't signed by the installed version's author (another author, or no signature where there was one) may be somebody else's under the same id, and would get that plugin's data: the consent dialog says so, asks for the extra confirmation and starts with nothing ticked (TODO 5.43).
5. **Remove:** stop the plugin, delete its code and its grants, and move its private data directory to `.local/trash/plugin-<id>-<time>/` (it's never deleted outright: ADR-0015).

Plugins persist data only in their private directory, `.local/plugins-data/<id>/`, which is the only writable path inside the sandbox. It's excluded from sync.

## 8. Confinement per OS (from V12)

| OS | Mechanism | Plugin can see | Network |
|---|---|---|---|
| **Linux** | `bwrap` (bubblewrap) when available, otherwise Landlock through a small sidecar helper. Inside Flatpak: `flatpak-spawn --sandbox`. | Its own code (read-only), its data directory, the .NET runtime (read-only), and its socket | **none** |
| **Windows** | AppContainer with no capabilities (built 2026-12-31, TODO 5.3), and access lists granting its identity its code, data directory and named pipe. A folder whose disk has no access rights (FAT) can't run plugins: they're never started unconfined instead. | same | **none** |
| **macOS** | **Unsandboxed, with a clear warning** (owner decision, 2026-09-25). The API permissions (§4) still apply, but the OS doesn't confine the process. | whatever the user account can reach | **not blocked** |

The consent dialog states the level: **"Sandboxed: can't read your files or use the internet"** (Linux, Windows) or, on macOS, a prominent warning: **"Not sandboxed on macOS: this plugin could read your BitBook folder and use the internet. Install it only if you trust the author."** The macOS dialog requires an extra confirmation, and shows the author signature status (§2.1) next to the warning.

A future `network` permission (explicit consent, and a list of hostnames) is **out of scope for v1.0**.

## 9. SDK (`BitBook.Plugins.Sdk`)

- **`BitBook.Plugins.Sdk`** (NuGet, GPL-3.0-or-later): derive from `BitBookPlugin` and start it from `Main` with `return await BitBookPlugin.RunAsync(args, new MyPlugin());`. It reads the socket and data arguments, the token from stdin and `../plugin.toml`, says Hello, answers pings, and runs until the host shuts it down.
  - `Command("id", handler)` registers what a command or UI action does; `On("chat.received", handler)` subscribes to an event (the host sends only kinds the permissions cover); `Stopping` is cancelled when the plugin stops, for background work.
  - `Context` holds a typed client per service (`Timeline`, `Publishing`, `Chats`, `Friends`, `Events`, `Notifications`, `Ui`), what was granted, and `DataDirectory`. `Context.ShowAsync(id, tree)` sets a contribution.
  - `Context.Publishing.UploadAsync(name, stream, cancellationToken)` uploads a file in chunks and returns its handle. Use it instead of `UploadMedia`: when the host refuses an upload that's still being written, only the call's answer has the reason, and a write may wait forever.
  - `UiKit` builds §6 trees: `Panel`, `Card`, `Text`, `Button`, `Chip`, `TextField`, `Switch`, `Dropdown`, `Progress`, `List`, `SettingsPage`.
  - A refused call (`PERMISSION_DENIED`, `RESOURCE_EXHAUSTED`…) in a command handler becomes that command's failed answer, with the host's reason. One in `StartAsync` is written to the log and the plugin runs on, so a permission taken back never makes it crash at every start until it's turned off; a plugin should then say in its UI what it needs.
- **`BitBook.Plugins.Testing`** (NuGet, GPL-3.0-or-later): `PluginTestHost.StartAsync(plugin, manifest, grants)` runs the plugin in the test process against BitBook's **real** host (tokens, permissions, limits, UI checks) over a `FakeBitBook` (posts, friends, chats, notifications, attachments, events to raise). `InvokeAsync` plays the GUI; `Contribution(id)` returns the current tree.
- **Packaging:** `plugins/Plugin.targets` (import it from the `.csproj`) builds the plugin framework-dependent and packs `<name>.bbplugin` (`plugin.toml` plus `lib/`) next to the build output.
- **Template and samples** in `plugins/` (TODO 4.15, 4.18): `template/MyPlugin` (a panel and a command, to copy), `samples/MastodonImporter` (an importer working only inside its data directory, within the hourly limit), `samples/Reminders` (a chat bot with events, a panel, a command and saved state) and `samples/UiExample` (every placement).
