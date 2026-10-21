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
- **The network** comes from `INetworkFactory` (strategy): `SidecarNetworkFactory` in production, an in-memory network in tests. The daemon checks the network runs as the device key's endpoint.

## Work Guidance

- Tests (`tests/BitBook.Daemon.Tests`) run the real host on a real Unix socket through the generated client; sockets live in the git-ignored `tests/.run/` because socket paths max out near 104 bytes.

## Verification

- `./build.sh dotnet`

## Child DOX Index

None.
