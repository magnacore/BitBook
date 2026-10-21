# src/BitBook.Daemon/AGENTS.md

## Purpose

`bitbookd`: the daemon, the only writer of the folder and the index (AGENTS.md → Architecture). It hosts the local API (`daemon.proto`) for the GUI and CLI, owns the keys while unlocked, and runs the network.

## Ownership

Everything under `src/BitBook.Daemon/`. The API contract is `src/BitBook.Contracts/Protos/daemon.proto`; socket paths come from `BitBook.Contracts.DaemonEndpoint`.

## Local Contracts

- **One daemon per folder:** `FolderLock` (an exclusive OS lock on `.local/daemon.lock`) is taken before anything else, so a second daemon can never touch the first one's socket. `DaemonCore` owns it and releases it last, after the network has stopped.
- **Local API only for the user (SPEC §11.5):** the socket is `<runtime>/d-<hash of folder>/api.sock`, the directories are 0700 and the socket 0600. That directory belongs to this folder's daemon alone, so a leftover socket in it is safely replaced. No token: plugins never use this socket (they get their own, docs/design/plugin-api.md §5). Windows' named pipe is TODO 2.4b.
- **States** (`DaemonCore`): `NO_IDENTITY` → `LOCKED` → `STARTING` → `RUNNING`, plus `MOVED_OR_COPIED` (the machine binding doesn't match: keys stay locked until the user decides, TODO 2.16e) and `FAILED` (with a plain-words `problem`). Transitions are serialized and each one is published on `WatchEvents`.
- **Keys:** `KeyStore.Create` never overwrites (temporary file, then a no-overwrite move, mode 0600; the device key is written last because it marks the folder initialized). The recovery phrase is returned once and never stored. Unlocked device secrets live only while `RUNNING` and are zeroed on lock; the identity seed is zeroed right after use. Argon2id runs off the request thread, and a wrong passphrase adds a delay.
- **Settings:** an invalid `bitbook.toml` puts the daemon in `FAILED`, naming the key; the network never starts on guessed settings (SPEC §15, E7).
- **Invites (SPEC §9.2):** `InviteStore` keeps outstanding tokens in `.local/invites.json` (0600, replaced atomically, expired entries pruned on every change). A token is single-use: `TryConsume` removes it whatever the outcome. A damaged file is renamed `.damaged`, never deleted. `CreateInvite` needs `RUNNING`.
- **Single writer (AGENTS.md → Parallelism):** every write to an own feed goes through `Publishing.FeedWriter`, one batch at a time: files, then the batch, then the head, each through a temporary file in `.local/tmp/` and a move. Content paths are never replaced. The next batch follows the highest batch on disk (a crash before the head is harmless), and a damaged own chain stops publishing instead of forking it.
- **Publishing pipeline (`Publishing/Publisher`, SPEC §6.2, §8, §9.4):** a post's attachments are copied (never moved) into `.local/tmp/` while hashed (`BlobHasher`), then the record, the media (`StagedFile`) and the batch go through `FeedWriter`. The publisher observes every batch the writer appends (posts, friend events, audiences): it adds each new file and the batch to the blob store under the feed's ID, moves to a new gossip topic when `audience.json` changed, and broadcasts `HEAD_ANNOUNCE`. A network failure there never fails the publish: the batch is in the folder. At unlock it joins own feeds' topics (bootstrapping from own devices and the audience's contacts) and seeds every verified own file and batch in the background.
- **Hand changes (`Watching/FolderWatcher`, SPEC §2.5 rule 5, §4.2, §6.6):** a file-system watcher (after a quiet period) plus a full verifying check at unlock and every 10 minutes. In own `main` and `aud-*`: an edited post, own comment or edit file becomes a new `edit` and the signed original is put back; a deleted record becomes a `delete` (or a plain removal for someone else's comment) and its `media/…/<ULID>/` leaves the feed; a deleted attachment or thumbnail becomes an edit without it; a changed attachment becomes an edit carrying the changed file as `edited-<name>`; an edited `profile.md` becomes the next profile version. Everything else (state documents, edit and delete records, the self feed, own chat outboxes) is put back. In friends' feeds a removed or changed file is a local purge (`.local/purged.json`, never fetched again). Nothing is deleted: removed files go to `.local/trash/`, changed copies to `.local/quarantine/by-hand/`. Putting back uses `.local/originals/<hash>`, where `FeedWriter` keeps every small file it writes (refilled from verified files at unlock). After acting, a feed is checked again in full, because a baseline taken right after an action can hide a change made meanwhile.
- **Receiving (`Sync/`, SPEC §8.4, §9.3, §9.4, §11):** `SyncService` answers `HEADS_QUERY` (only feeds the asker may read: the audience; the self feed only for own devices), asks every friend for heads after friendship, on connect, after a network restart and every 5 min ± 60 s, and follows friends' gossip topics. `FeedSync` fetches missing batches backwards and verifies them forwards with the Core rules, then fetches files by media policy, checks records and state documents, and stores everything through `FeedWriter.StoreReceivedAsync` (raw media is placed by the sidecar as new files, V7). Local purges are never fetched; syncs start after the watcher's first check. `AccessControl` grants each own feed to its audience's devices (never `storage`), the self feed to own `full`/`node` devices. `FeedIndexer` keeps `.local/index.db` current (one worker, the index's single writer).
- **`bitbook/1` routing:** `Messaging/RequestRouter` is the transport's only request handler; it applies the stranger rule and dispatches by type to the services that registered (friends, sync).
- **Timings** live in `DaemonTimings` (one DI singleton): friend retries, the watcher's quiet period and full checks, anti-entropy. Tests register faster ones.
- **Writes and the watcher:** `FeedWriter.Version` is odd while a write is in progress; the watcher discards a check that overlapped a write. A friend's file is a hand purge only if the index saw it.
- **Init publishes before it commits:** `KeyStore.Prepare` makes the keys in memory, `Genesis` publishes `devices.json` (signed by the identity key, which may go offline right after), `main`'s and `self`'s `audience.json` (`main` with `mesh: true`) and `profile.md` if a name was given, and only then `KeyStore.Commit` writes the key files. Feeds found without keys (an interrupted Init) are moved to `.local/quarantine/feeds-without-keys-*`, never deleted.
- **Friends (`Friends/`, SPEC §9.3):** `FriendService` handles the friend messages in both directions while running. The self feed (`SelfFeedLog`, mirrored to `.local/friends.json`) is the source of truth; after every decision the primary reconciles `audience.json` (a removal rotates the topic key and epoch), and the network's peers and relays follow the accepted friends. `.local/contacts/<identity>.json` caches each person's verified `devices.json`, addresses and an owed `FRIEND_ACCEPT`/`FRIEND_REJECT`, retried every `RetryInterval` until delivered. Strangers get only the stranger-allowed messages; every embedded `devices.json` must list the connection's endpoint. Decisions are serialized; network round trips happen outside that lock.
- **The network** comes from `INetworkFactory` (strategy): `SidecarNetworkFactory` in production, an in-memory network in tests. The daemon checks the network runs as the device key's endpoint.

## Work Guidance

- Tests (`tests/BitBook.Daemon.Tests`) run the real host on a real Unix socket through the generated client; sockets live in the git-ignored `tests/.run/` because socket paths max out near 104 bytes. Flows between people (friends, later sync) go in `tests/BitBook.Integration.Tests`, with several daemons on one in-memory network.
- Anything the daemon writes into a feed must load back through `FeedLoader` with no problems; the tests check this.

## Verification

- `./build.sh dotnet`

## Child DOX Index

None.
