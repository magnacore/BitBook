# One box for a circle of friends (TODO 5.10)

- **Status:** design of 2026-12-31, built in the steps of §6.
- **Background:** SPEC §3.5 (pairing), §11.2 and §12 (storage devices), TODO 4.10 (headless nodes), 5.1d (storage devices), 5.9 (the relay).
- **Protocol:** no new message, document or role. SPEC 1.5 (§12.4) says how a storage device and its owner's devices find each other, with what 1.4 already had.

## 1. What it is

One computer that stays on (a spare PC, a Raspberry Pi, a NAS or a rented server), looked after by one person, so that posts keep moving while the friends' own computers are off.

| Who | What the box is to them | What it can read |
|---|---|---|
| The person who runs it (the **host**) | their own `node` device | the host's posts, chats and friends' posts, as on any device of theirs |
| Each friend who joins (a **guest**) | a `storage` device of that friend | nothing: encrypted copies only (SPEC §12) |

The host never gets a guest's posts through the box. The host does see what any storage device sees: how much, when, and which devices fetch it (THREAT_MODEL A8). The guest is told so before joining.

On a rented server, the host's own `node` device keeps readable copies there. The guide therefore recommends a `storage` device for the host too, on a computer that isn't theirs.

## 2. One process per device

A **place** is one device on the box: an ordinary `bitbookd --headless` with a folder, keys, socket and sidecar of its own.

```
<box folder>/
  bitbook.toml              # the settings every new place starts with (relays, space, unlock.mode = "plaintext")
  places/<name>/            # an ordinary BitBook folder each; the folder's name is the place's name
  removed/<name>-<time>/    # places taken off the box, until the host deletes them
```

- **The folder is the truth:** the places are the folders in `places/`. There is no second list to keep in step.
- **Invariant 4 holds by construction:** no two devices share keys, a folder or a process. Hosting several in one process would need every service to stop assuming one folder, to save memory the box usually has.
- **The supervisor** (`bitbookd --box <folder>`) starts one daemon per place, starts one again when it ends (after 1 s, then longer, at most a minute), and stops them with itself. It's the only writer of the box folder outside the places, holds no keys and opens no network connection. A daemon started by it also stops when the supervisor is gone (its standard input ends, as for the sidecar).
- **Its API** (`box.proto`, on the box folder's own private socket) lists, adds and removes places, and changes the settings they have in common. `bitbook box` is its client, like every other part of BitBook.
- **Memory** (2026-12-31, real programs just after pairing, proportional share): about 71 MB per guest (daemon 57 MB, sidecar 14 MB) and 45 MB for the supervisor. To measure again after days of use, and on a Raspberry Pi, before promising a number of guests.

## 3. Confirming a pairing without a screen

SPEC §3.5 has both sides compare a 6-digit code. That stops someone who saw the pairing code from claiming the new device first. On a box, the person at that side is the host, wherever they can see the box's text:

1. The host runs `bitbook box add Asha` on the box (a terminal, SSH, or `docker compose exec`).
2. The box makes the place, starts its daemon, prints the pairing code (QR and link, 10 minutes), and waits.
3. The friend scans it, or gets the link from the host, and adds the device in BitBook: **Me**, **Devices**, **Add a device**, as a storage device.
4. Both see the 6-digit code. The friend reads it to the host, who confirms it on the box.

The code is never skipped: a link sent through a chat can be seen by others, and the first who uses it claims the device.

A place whose pairing isn't finished is empty and can be removed or paired again with the same command.

## 4. Settled here

- **No web page on the box.** It would need its own login, certificate and updates, and would be the box's largest attack surface.
- **No new account type and no central list of boxes** (invariant 7).
- **Unlocking:** nobody types a passphrase after a power cut, so places use `unlock.mode = "plaintext"` (a 0600 key file), applied as soon as the pairing gives the device its keys. A stolen box therefore gives away the host's node, but no guest's posts. The guide says how to take a lost box off the account (**Revoke**). A device that holds the identity key refuses this mode (SPEC §3.4), so a place can't add devices.
- **Space:** a storage device honours `storage.disk_cap_gb` and, like every device, leaves 1 GiB of the disk free. What doesn't fit waits; nothing held is damaged or deleted. (Until 2026-12-31 a storage device checked neither.)
- **Settings:** a storage device never sees its owner's settings, so its relays, its network choices and its space limit are the box's. `bitbook box config set` changes one for every place, there and to come: each daemon stops, its file is changed, and it starts again. How a box unlocks isn't a choice, and everything else belongs to the account a device is on.
- **Finding each other without a relay (SPEC 1.5 §12.4):** the box publishes each place's address in the guest's own feed, so the guest and the guest's friends know where it is; it notes where the guest's computer called from, and fetches as soon as it's called. The first try with real programs got no copies at all, because neither side did this. If both restart at once and both get new addresses, only a relay, the DHT or a trusted home network brings them together again.
- **Private messages stay off the box** (SPEC §12.4: chats aren't mirrored), so two friends who are never on at the same time still can't write to each other through it.
- **Two ways to run it** (`deploy/node/`): Docker, built from the source, for anything that runs Linux (a Raspberry Pi and most NAS included), and a systemd service of the host's own user, which the Linux package brings. Both run the same programs with the same commands.
- **Leaving:** the guest revokes the device in their app; the host removes the place (`bitbook box remove Asha`), which moves its folder to `removed/` and never deletes it.

## 5. Open, for the owner

- **A wizard in the app that sets up the box from afar** (TODO 5.10's "desktop wizard") needs a way for the app to reach the box: over SSH, which the user must have set up, or through the host's own encrypted device-to-device feed, an addition to the protocol. The steps below work without either, with one command on the box. Whether that's simple enough is what the non-developer's test should show.

## 6. Steps

| Step | What |
|---|---|
| 5.10a | The box itself: a storage device's space limits, `bitbookd --box`, `box.proto`, `bitbook box add`, `list` and `remove` |
| 5.10b | `deploy/node/`: Docker Compose and a systemd unit, with a README for the person running it, like `deploy/relay/` |
| 5.10c | The user guide's page for the host and for the guest, in plain words (what the box sees), and what the app should say when a friend adds a storage device |
| 5.10d | The group's relay on the same box, where it can be reached from the internet (with 5.9) |

Then the test by a non-developer.
