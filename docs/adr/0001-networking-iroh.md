# ADR-0001: Networking on Iroh, not BitTorrent or Syncthing

- **Status:** Accepted
- **Date:** 2026-09-24

## Context

BitBook needs private, serverless, peer-to-peer sync of constantly changing feeds and large media between friends behind home routers. The original idea proposed BitTorrent.

## Decision

Use **Iroh 1.2.0** (connections by public key, QUIC, hole punching, relays) with **iroh-blobs** (verified, resumable transfer) and **iroh-gossip** (announcements). BitTorrent and Syncthing aren't used.

## Alternatives considered

- **BitTorrent:** torrents are immutable snapshots with no way to announce changes, and public discovery leaks metadata.
- **Syncthing:** real folder sync, but about 2 folders per friend, weaker NAT traversal, central services to switch off, and a serverless lookup we'd still have to build.
- **libp2p (.NET):** immature.
- **Hypercore:** JavaScript only.
- **Custom networking:** years of work.

## Consequences

- NAT traversal, relays and verified transfer come from a maintained, MIT/Apache-2.0 library.
- Versions are pinned exactly, and iroh-blobs 0.103 isn't yet "production quality", which is handled by a release gate and a fallback (analysis §5.4).

## References

Analysis §3, §5, §11. TODO V1–V8, D1.
