# A box for your circle of friends

BitBook has no server: posts travel from one friend's computer to another's, so both must be on at the same time. A **box** closes that gap. It's one computer that stays on and keeps **encrypted copies** of your friends' posts and photos, and passes them on to *their* friends while their own computers are off.

One person looks after the box: the **host**. Each friend who wants a place on it is a **guest**.

> **Status:** the Docker recipe is built and used from start to finish on GitHub's computers, both Intel/AMD and ARM, by `check.sh`. Nobody has yet followed this page at home (TODO 5.10: a non-developer tries it). Tell the maintainers what didn't work.

## What the box can see

- **It can't read a guest's posts or photos.** The box never gets the key. Someone who steals it can't read them either.
- **Private messages don't go to the box at all.** They still travel only from one person's computer to the other's.
- **It does see** how much each guest stores and when, and which devices fetch it. Tell your friends that before they join.
- Taking part is each friend's own choice, and leaving takes a minute (see below).

## What you need

- A computer that can stay on: a spare PC, a Raspberry Pi 4 or 5 with a 64-bit system, or a rented server. It runs Linux.
- About 80 MB of memory per guest, and disk space for their copies: up to 50 GB each, unless you change it (step 3).
- No open ports and no domain name. If some friends' routers don't let devices connect directly, the circle also needs a [relay](../relay/README.md).

## 1. Start the box

### With Docker

With Docker and Docker Compose installed, get BitBook's source and start the box from this folder:

```bash
git clone https://github.com/magnacore/BitBook.git
cd BitBook/deploy/node
docker compose up -d --build
```

The first build takes a while: some minutes on a PC, an hour or more on a Raspberry Pi. From then on the box starts by itself, also after a power cut.

Every command below then begins with `docker compose exec box`, for example `docker compose exec box bitbook box list`, in this folder.

### Without Docker

With BitBook installed from its Linux package (`.deb`), the box is a service of your own user:

```bash
systemctl --user enable --now bitbook-box
sudo loginctl enable-linger "$USER"     # so it also runs while you're not logged in
```

It keeps everything in `BitBookBox` in your home folder. With the AppImage instead, first copy [bitbook-box.service](bitbook-box.service) to `~/.config/systemd/user/`, and change its `ExecStart` line to the AppImage's full path followed by `bitbookd --box %h/BitBookBox`.

## 2. Add a friend

You need to be in touch while you do this: in the same room, or on a call.

1. **You**, on the box: `bitbook box add Asha`. It shows a square code, and the same code as a link that starts with `bitbook:pair`. They work for 10 minutes.
2. **Your friend**, in BitBook on their own computer: **Me**, **Devices**. Under **Add a device** they choose **A storage device: a friend's box, or a rented server**, then scan the square code, or paste the link you send them. ([Their page](../../docs/user/box.md) of the user guide.)
3. **Both** of you now see six digits. Your friend reads theirs aloud. If yours are the same, answer `y`. If they aren't, answer `n`: someone else used the link.

The copies start arriving at once. `bitbook box list` shows everyone on the box:

```
Asha                 running, encrypted copies, 0.4 GB
```

**A place for yourself:** add it the same way, as a storage device. `bitbook box add --node Me` makes it a device that also keeps *readable* copies of everything you can read. Do that only on a computer at home, never on a rented server.

## 3. Settings

`bitbook box config` shows them. A change applies to everyone on the box, and to those who join later:

```bash
bitbook box config set storage.disk_cap_gb 200                        # the most each guest may use, in GB
bitbook box config set network.relays https://relay.example.org      # your circle's relay, if it has one
```

The box always leaves 1 GB of the disk free. When a guest's place is full, `bitbook box list` says so; what's there stays, and new copies wait for room.

## 4. When a friend leaves

- **The friend** removes the device in BitBook: **Me**, **Devices**, **Revoke**. From then on the box gets nothing new.
- **You** take the place off the box: `bitbook box remove Asha`. This moves its folder to `removed` and tells you where it is. Delete that folder when you're both sure.

## Keeping it running

- **Updates:** `git pull`, then `docker compose up -d --build` in this folder. Without Docker, install the new package and run `systemctl --user restart bitbook-box`. The copies and the guests stay.
- **What happened?** `docker compose logs box`, or `journalctl --user -u bitbook-box`.
- **Backups aren't needed:** the copies come again from the friends' own computers. If the box breaks, each guest revokes its device and joins the new one.
- **If the box is stolen:** each guest revokes its device in BitBook (**Me**, **Devices**, **Revoke**). Nobody can read their copies. Your own `--node` device is different: its copies are readable, so revoke that one first.
- **Careful:** `docker compose down -v` deletes the box's copies and keys. Without `-v`, everything stays.
