# Research: Bailiwick (S0.2)

- **Studied:** 2026-09-24. Repository `swordsmanluke/bailiwick` (Kotlin/Android, GPL-3.0, early stage, last commit January 2026): `designs/design.md`, `docs/sync-system/blobs-workaround.md`, and the sync-system docs.
- **Ideas only:** no code was copied.

## What it is

A decentralized, privacy-focused social network for Android on **iroh** (via `iroh-ffi`). It uses a pull-based, RSS-style feed per poster, readable only by approved contacts. Its concepts: *Circle* (a subset of contacts a post is published to), *Friend* (a bidirectional subscription) and *Cluster* (a group of clients with mutual subscriptions, "typically a group of IRL friends or family").

## Key finding: iroh-docs sync is unreliable, while iroh-blobs worked

From `blobs-workaround.md`:
- Bailiwick used **iroh-docs** for content discovery. *"Initial sync works. Subsequent syncs don't propagate new entries. `syncWithAndWait()` returns success but data is stale."* Upstream issues **iroh-docs #51 and #56** are open.
- They tested `iroh-ffi` 0.28.1 and 0.35.0 and concluded the bug is *"fundamental to iroh-docs, not a version-specific regression"*.
- *"The Blobs API works correctly"*: BLAKE3 verified streaming, downloading from a peer by hash. This was on pre-1.0 versions.
- Their workaround options: **(A) a manifest blob** listing all post hashes, **(B) gossip** to announce new content, **(C) a single versioned manifest entry**, and **(D) a direct peer query** protocol.

## Other ideas

- **Cluster** equals BitBook's **mutual-friend mesh** (analysis §7.6), which is a good sign the concept is natural.
- **Circle** equals BitBook's **audience feeds**.
- **Social key recovery:** *"Keys may be updated by a plurality of a User's chosen Trusted Friends."* A threshold of trusted friends signs a key update.
- **Re-encrypting old posts on group removal:** *"a new Group (with new keys) is created … The new Group will have the OG set of Posts added to it, re-encrypted"*. It's costly and gives no real protection, because the removed member already had the old content.
- **Post signatures built by concatenating field values** (version, timestamp, text, files). This is ambiguous without delimiters or canonical encoding.

## Implications for BitBook

1. **It strongly validates our decision not to use iroh-docs** (ADR-0003). Our design is exactly their workarounds A, B and D combined:
   - **signed manifest batches and heads** (A, with incremental chains instead of whole-manifest re-downloads)
   - **gossip `HEAD_ANNOUNCE`** (B)
   - **`HEADS_QUERY`** (D)
   - The gossip "ephemeral, missed messages are lost" concern is covered by `HEADS_QUERY` on reconnect (SPEC §9.3–9.4).
2. **iroh-blobs worked for them**, but on pre-1.0 versions. It doesn't settle D1 for 0.103 on iroh 1.2 (V5 still decides), but it's a positive signal for the protocol design.
3. **Keep our canonical signing** (JCS and exact-bytes Markdown with domain separation, SPEC §2.3–2.5). Bailiwick's concatenation scheme is the pitfall this avoids.
4. **Don't re-encrypt old content on removal.** Our epoch model already only protects future posts. The analysis's "unfriending isn't retroactive" stays honest.
5. **Social recovery by a threshold of trusted friends** is a promising **post-1.0** option for the case where all devices are lost without a backup (SPEC §3.6). Record it as a future idea, not a v1.0 change.
