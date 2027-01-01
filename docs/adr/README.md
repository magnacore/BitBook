# Architecture Decision Records

Each ADR records one significant decision: its context, the alternatives and the consequences. New ADRs copy [0000-template.md](0000-template.md) and take the next number. Accepted ADRs aren't edited. When a decision changes, a new ADR supersedes the old one and both are marked.

| ADR | Decision | Status |
|---|---|---|
| [0001](0001-networking-iroh.md) | Networking on Iroh, not BitTorrent or Syncthing | Accepted |
| [0002](0002-rust-sidecar.md) | Iroh runs in a thin Rust sidecar process | Accepted |
| [0003](0003-single-writer-sync-protocol.md) | BitBook's own single-writer sync protocol | Accepted |
| [0004](0004-no-central-services.md) | No central services: friend-run relays, DHT and mDNS only | Accepted |
| [0005](0005-sqlite-as-cache.md) | SQLite is a disposable cache; the folder is the truth | Accepted |
| [0006](0006-device-signing-keys.md) | Device keys sign content; the identity key signs only the device list | Accepted |
| [0007](0007-avalonia-not-maui.md) | Avalonia, not MAUI, with a mobile-ready UI structure | Accepted |
| [0008](0008-out-of-process-gpl-plugins.md) | Out-of-process C# plugins, licensed GPL | Accepted |
| [0009](0009-keep-iroh-blobs.md) | Keep iroh-blobs 0.103 for blob transfer (the V5 soak suite is the regression gate) | Accepted |
| [0010](0010-plugin-api-design.md) | Plugin API design (`bitbook.plugin.v1`); macOS plugins unsandboxed with a warning | Accepted |
| [0011](0011-material-3-design-system.md) | Material 3 design language with BitBook design tokens | Accepted (implementation superseded by 0013) |
| [0012](0012-in-app-media-playback.md) | In-app audio and video playback (engine: libmpv) | Accepted (libmpv) |
| [0013](0013-custom-material-3-theme.md) | A custom Material 3 theme instead of Material.Avalonia (V14) | Accepted |
| [0014](0014-sidecar-launch-and-access-boundary.md) | The sidecar is a token-authenticated child that holds no access state | Accepted |
| [0015](0015-plugin-host.md) | The plugin host: one server per plugin, its token on stdin, bubblewrap on Linux | Accepted |
| [0016](0016-changed-library-copies.md) | Changed copies of iroh, noq-proto and iroh-gossip: only friends learn this device's addresses | Accepted |
