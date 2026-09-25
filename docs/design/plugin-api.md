# BitBook Plugin API (`bitbook.plugin.v1`)

- **Status:** draft 0.2 (TODO D3, 2026-09-25). **Complete:** the owner decided macOS confinement (§8).
- **Background:**
  - analysis §9.1 and ADR-0008: out-of-process plugins, GPL
  - docs/validation/V12.md: OS sandboxing
  - DESIGN.md §11: declarative UI
- **Decision record:** ADR-0010.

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
- Maximum package size is 50 MiB. Paths use `/`, with no `..` and no absolute paths, and no symlinks.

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
| `posts.read:<audience>` | Read posts of one audience only (for example `posts.read:aud-close`) | "Read posts shared with Close friends" |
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

**Rate limits** apply per plugin and are user-adjustable: at most 60 posts per hour, 300 chat messages per hour and 500 MiB of media uploads per day. This stops a plugin from flooding friends, independently of the per-friend quotas on receivers (SPEC §16).

**Provenance:** records a plugin creates carry the front-matter field **`generator: <plugin id>/<version>`** (SPEC §6.1), and the GUI shows "via Importer". Every plugin action is logged locally to `.local/logs/plugins.log`.

## 5. Transport and API

- **Transport:** gRPC over the daemon's local socket (SPEC §11.5). Each plugin gets **its own socket** or pipe, created by the host, and a **one-time 32-byte token** passed on an inherited file descriptor (Unix) or handle (Windows), never in an argument or environment variable. The first call must be `Hello`.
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
- **Placements:** `panel` (the supporting pane on large layouts, or its own destination on compact), `post-action` (a post's "more" menu, which receives the post ID), `settings-page` (Settings → Plugins → name) and `command-palette`.

## 7. Lifecycle (host)

1. **Install:** verify the package (layout, manifest, license, optional signature), then show the **consent dialog** (DESIGN.md §9): name, author and signature, license, package hash, permissions in plain language, and **confinement level** (§8). Then copy to `.local/plugins/<id>/<version>/`.
2. **Start:** when the daemon starts, or when the plugin is enabled, the host starts it confined (§8), with its socket and token.
3. **Supervise:** health pings every 30 s. A crashing plugin is restarted with backoff (1 s, 5 s, 30 s), and **disabled after 3 crashes in 10 minutes**, with a notification. A plugin crash never affects the daemon.
4. **Update:** a new version is verified again. If it asks for **new permissions, the user must consent again**, and the old version keeps running until they do.
5. **Remove:** stop the plugin, delete its code and its private data directory, and revoke its grants.

Plugins persist data only in their private directory, `.local/plugins-data/<id>/`, which is the only writable path inside the sandbox. It's excluded from sync.

## 8. Confinement per OS (from V12)

| OS | Mechanism | Plugin can see | Network |
|---|---|---|---|
| **Linux** | `bwrap` (bubblewrap) when available, otherwise Landlock through a small sidecar helper. Inside Flatpak: `flatpak-spawn --sandbox`. | Its own code (read-only), its data directory, the .NET runtime (read-only), and its socket | **none** |
| **Windows** | AppContainer with no capabilities, and ACLs granting its code, data directory and named pipe | same | **none** |
| **macOS** | **Unsandboxed, with a clear warning** (owner decision, 2026-09-25). The API permissions (§4) still apply, but the OS doesn't confine the process. | whatever the user account can reach | **not blocked** |

The consent dialog states the level: **"Sandboxed: can't read your files or use the internet"** (Linux, Windows) or, on macOS, a prominent warning: **"Not sandboxed on macOS: this plugin could read your BitBook folder and use the internet. Install it only if you trust the author."** The macOS dialog requires an extra confirmation, and shows the author signature status (§2.1) next to the warning.

A future `network` permission (explicit consent, and a list of hostnames) is **out of scope for v1.0**.

## 9. SDK (`BitBook.Plugins.Sdk`)

- It's a NuGet package (GPL-3.0-or-later) with a typed client for §5, a `PluginHost` entry helper (`await BitBookPlugin.RunAsync(args, plugin)`), builders for the §6 UI tree, event subscriptions, command registration and test helpers (a fake host).
- There are templates and sample plugins (TODO 4.15, 4.18): an importer, a reminder bot and a UI-contribution example.
