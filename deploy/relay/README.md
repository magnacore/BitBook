# A relay for your BitBook friend circle

A relay passes encrypted traffic between friends whose computers can't reach each other directly (home routers often prevent that). It can't read anything; it sees only which devices talk, and when. One person in a circle runs it, and everyone enters its address in BitBook. Background: the user guide's [Relays](../../docs/user/relays.md) page.

This recipe runs **iroh-relay 1.2.0**, the open-source relay server of the networking library BitBook uses, at the version BitBook pins. It contacts nobody but Let's Encrypt (for its certificate) and the devices that use it.

> **Status:** written from iroh-relay 1.2.0's source, and its configuration checked against the real 1.2.0 server on a development machine (`check-locally.sh`: local ports, a self-signed certificate). Not yet run on a real server with Let's Encrypt and friends connecting (TODO 5.9: a non-developer tries it). Tell the maintainers what didn't work.

## What you need

- A computer that's always on and reachable from the internet: a small rented server (VPS), or a Raspberry Pi (64-bit) or spare PC at home.
- A **domain name** pointing at it, for example `relay.example.org`. At home, use your router's or DNS provider's dynamic DNS so the name follows your changing address.
- These ports open to the internet (at home: forwarded by your router to the machine):
  - **TCP 80**: Let's Encrypt's check, while getting and renewing the certificate
  - **TCP 443**: the relay itself (HTTPS)
  - **UDP 7842**: address discovery, which helps devices connect directly instead of through the relay

## 1. Configure

Copy `relay.toml` and change two lines:

- `hostname`: your relay's domain name
- `contact`: an email address for Let's Encrypt's certificate notices

The rest is chosen for a friend circle: everyone may relay (BitBook only connects friends, and nobody can read what passes), a per-device rate limit keeps one device from using all your bandwidth, and the statistics server is off.

## 2a. Run it with Docker

With Docker and Docker Compose installed, in this folder (with your `relay.toml`):

```bash
docker compose up -d --build
docker compose logs -f        # watch it get its certificate; Ctrl+C to stop watching
```

The first build compiles the relay, which takes several minutes. It restarts by itself after a reboot.

## 2b. Or run it as a service (Raspberry Pi, VPS)

Build the relay once (needs Rust 1.91 or later, from your distribution or rustup.rs):

```bash
cargo install iroh-relay --version =1.2.0 --features server --locked
sudo install -m 0755 ~/.cargo/bin/iroh-relay /usr/local/bin/iroh-relay
sudo install -D -m 0644 relay.toml /etc/iroh-relay/relay.toml
sudo install -m 0644 iroh-relay.service /etc/systemd/system/iroh-relay.service
sudo systemctl daemon-reload
sudo systemctl enable --now iroh-relay
journalctl -u iroh-relay -f   # watch it get its certificate
```

The service runs as an unprivileged user that systemd creates for it, may bind ports 80 and 443 and nothing more, and keeps its certificate in `/var/lib/iroh-relay`.

## 3. Use it

Open `https://relay.example.org` (your name) in a browser: once it runs, it shows a page titled "Iroh Relay".

Then, in BitBook, each friend enters the address `https://relay.example.org` during setup, or later in **Settings**, **Network**, **Relays**. Each person enters it once; their other devices follow.

## Keeping it running

- **Updates:** the relay stays at the version BitBook pins. When a BitBook release moves to a newer one, its notes say so; change the version in the `Dockerfile` (or the `cargo install` line) then.
- **Certificates** renew by themselves while TCP 80 stays open.
- **Who uses it:** with `access = "everyone"`, anyone who knows the address could relay through it, within the rate limits. To restrict it, `access` also takes an allowlist of device IDs (`access.allowlist = [...]`), but BitBook doesn't show its device IDs in that form yet.
- **Privacy:** the relay never sees content, but it does see which devices connect and when. Keep it in the circle, and don't turn the statistics server on publicly.
