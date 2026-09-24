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

Planned: ADR-0009 (TODO D1: iroh-blobs or our own transfer) and ADR-0010 (TODO D3: plugin API design).
