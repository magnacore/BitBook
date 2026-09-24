# Research: Secure Scuttlebutt (S0.3)

- **Studied:** 2026-09-24, from the *Scuttlebutt Protocol Guide* (ssbc.github.io) plus the ecosystem history summarized in analysis §12.
- **Ideas only.**

## Protocol facts (confirmed in the guide)

1. **Feeds:** *"Each message (except the first one) references the ID of the previous message, allowing a chain to be constructed back to the first message."* The guide assumes linear chains and gives no fork resolution.
2. **Private messages:** private-box encrypts the message key *"one to each recipient (max 7)"*.
3. **Secret handshake** uses a fixed 32-byte **network identifier** (caps key), so peers confirm they're in the same network.
4. **Blobs** are separate from feeds, referenced from messages and exchanged by **want/have** signalling.
5. **Replication:** classic `createHistoryStream`, and **Epidemic Broadcast Trees (EBT)**.
6. **Deletion:** none for classic feeds. Tombstones exist only in the later metafeeds.

## Lessons from SSB's history

- **Forks are fatal.** Using one key on two devices forks the feed, and peers stop replicating it. SSB's later answer was **metafeeds**: a root identity with sub-feeds per device or purpose.
- **Append-only forever** makes storage grow without bound, rules out real deletion, and makes initial sync heavy. Partial replication (index feeds, metafeeds) was added late to fix it.
- **Blobs were second-class.** They were often not replicated, so images went missing.
- **Public by default:** follow graphs and posts were visible to the network. Private groups came later (box2).
- **Onboarding friction:** pub invites were confusing, and non-technical users struggled with "pubs" and "rooms".
- **Spam and moderation** needed blocking lists and careful replication limits, because gossip spreads whatever is accepted.

## Implications for BitBook

1. **Per-device chains under one identity** (SPEC §3, §8.3) are BitBook's version of metafeeds, designed in from day one, which is the lesson learned. **Fork detection and quarantine** (SPEC §8.4) and the **move-vs-copy check** (SPEC §3.7) prevent SSB's fatal fork.
2. **Snapshots plus retention** (SPEC §8.1, §13) address unbounded growth and heavy initial sync: new friends start from the latest snapshot.
3. **Blobs are first-class**: they're in the manifest with hashes and sizes, have a media policy, progress, a mesh, and parallel parts (DESIGN.md §7, SPEC §6.8).
4. **Private-box's 7-recipient cap:** BitBook's audiences are enforced by **access control** (only members can fetch), not by per-recipient encryption. Encryption appears only for storage nodes, via one epoch key wrapped per member (SPEC §12), so there's no small recipient cap.
5. **No network-wide gossip:** BitBook gossips only within an audience, among friends (SPEC §9.4, §11.3), so spam can't enter from strangers. **Spam is limited to friends by design.**
6. **Onboarding:** our face-to-face QR plus a required relay per circle (DESIGN.md §9) is simpler than pubs, but it's still the step most likely to confuse people. Test it with non-developers (TODO 5.9, Stage 6).
7. **EBT vs iroh-gossip:** iroh-gossip already implements epidemic broadcast trees. V8 measures it at our scale.
