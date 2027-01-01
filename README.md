<p align="center"><img src="packaging/icons/bitbook-256.png" alt="BitBook's icon: an open book with a B, its pages made of glowing circuits" width="128"></p>

# BitBook

**A private, friend-to-friend social network where your data lives in one folder you own.**

BitBook is free and open-source software (GPL-3.0-or-later). You meet friends **face to face**, scan each other's QR codes, and from then on your posts, photos, videos and chats sync **directly between your devices and theirs**, peer to peer. There's **no central server**, **no ads**, **no tracking** and **no telemetry**.

> **Status: pre-release, in development.** There are [test builds](https://github.com/magnacore/BitBook/releases) for Linux, Windows and Mac, not for everyday use yet. The desktop app, the command line and the daemon are being hardened for a [first release](CHANGELOG.md); the protocol spec is final (1.0, now 1.4 with compatible additions). See the [plan](TODO.md) for progress.

**Source:** [github.com/magnacore/BitBook](https://github.com/magnacore/BitBook) · **Report a bug:** [issues](https://github.com/magnacore/BitBook/issues) · **Report a security problem:** [privately](https://github.com/magnacore/BitBook/security/advisories/new)

## A first look

<p align="center">
  <img src="docs/images/screenshots/timeline-desktop.png" alt="BitBook on a desktop: the timeline with posts from three friends, and a conversation with one of them open beside it" width="100%">
</p>
<p align="center">
  <img src="docs/images/screenshots/friends-desktop-dark.png" alt="The friends screen in dark mode: a friend request to approve by comparing a code, and three friends with when each last synced" width="61%">
  <img src="docs/images/screenshots/timeline-phone.png" alt="The timeline in a phone-sized window" width="18.5%">
  <img src="docs/images/screenshots/welcome-phone-dark.png" alt="The welcome screen in dark mode" width="18.5%">
</p>

<p align="center"><sub>The Linux desktop app, with sample people. It follows your system's light or dark mode, and adapts from a phone-sized window to a wide one.</sub></p>

## How it works

- **Your folder is your account.** Everything you post is plain Markdown plus media in a single folder, like [Logseq](https://logseq.com/). Back it up, move it to another computer, read it with any text editor.
- **Friends only.** Only people you've approved can even connect to you. Everything is encrypted in transit and signed by its author.
- **Peer to peer, no servers.** Networking uses [Iroh](https://github.com/n0-computer/iroh) (QUIC and hole punching). Friends help deliver each other's posts and introduce each other's devices through home routers; a friend-run relay covers the networks that still can't connect directly.
- **Big files work.** Photos and videos transfer verified and resumable, and large files download from several friends at once.
- **Many devices.** Use the same identity on several computers at the same time. Pair a new device by scanning a QR code.
- **Retention you control.** Old content is removed after 6 months by default, which you can change to suit your disk.
- **Extensible.** Add features with C# plugins that run in their own process, with the permissions you grant.

## Platforms (v1.0)

Windows, macOS and Linux desktop (x64 and arm64), plus headless always-on nodes (for example a Raspberry Pi). The UI is built with [Avalonia](https://avaloniaui.net/), so an Android app can follow later.

## Documentation

| Document | What it covers |
|---|---|
| [docs/user/](docs/user/README.md) | **The user guide**: getting started, friends, relays, backups and recovery, privacy, troubleshooting |
| [feasability_analysis.md](feasability_analysis.md) | Why BitBook is built this way: decisions, alternatives, risks |
| [SPEC.md](SPEC.md) | The protocol and file formats (normative, 1.5.3) |
| [DESIGN.md](DESIGN.md) | The GUI design: Material 3, light and dark mode, media playback |
| [THREAT_MODEL.md](THREAT_MODEL.md) | What BitBook protects against, and what it doesn't |
| [SECURITY.md](SECURITY.md) | How to report a security problem privately |
| [TODO.md](TODO.md) | The step-by-step plan and progress |
| [CONTRIBUTING.md](CONTRIBUTING.md) | How to contribute: setup, workflow, conventions |
| [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md) | How we treat each other |
| [AGENTS.md](AGENTS.md) | Rules for contributors and coding agents |

## Building

You need the **.NET 10 SDK** and **Rust 1.97+** (with `rustfmt` and `clippy`). Then run:

```bash
./build.sh            # restore, build, format check and tests for .NET and Rust
./build.sh dotnet     # .NET only
./build.sh rust       # Rust sidecar only
```

`./build.sh package` builds a Linux `.deb` into `artifacts/linux/` and checks it without installing it ([packaging/AGENTS.md](packaging/AGENTS.md)).

`build.sh` defaults to the maintainer's toolchain paths. To use your own, set `DOTNET=/path/to/dotnet` and `RUST_BIN=/path/to/rust/bin`. The build turns .NET telemetry off. There's no release yet: [test builds](https://github.com/magnacore/BitBook/releases) for Linux, Windows and Mac come out as pre-releases.

## Security

Found a security problem? Please report it privately, as [SECURITY.md](SECURITY.md) explains, not in a public issue. What BitBook does and doesn't protect against is in the [threat model](THREAT_MODEL.md).

## License

BitBook is licensed under the [GNU General Public License v3.0 or later](LICENSE). Plugins built on the BitBook plugin SDK must also be GPL-licensed.
