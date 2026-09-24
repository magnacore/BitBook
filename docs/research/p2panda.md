# Research: p2panda (S0.1)

- **Studied:** 2026-09-24. `p2panda-core`, `p2panda-sync` and `p2panda-encryption` v0.7.1 (21 August 2026), plus the encryption README and the design post "Group encryption" (p2panda.org, 24 February 2025).
- **License:** MIT OR Apache-2.0.
- **Status:** pre-1.0, "not yet considered stable for production use".

## What it is

A Rust toolkit for local-first, peer-to-peer applications on **iroh 1.x**: signed append-only logs, log sync, networking and gossip, group encryption and permissions. It's the closest technical relative of BitBook's design (analysis §12.1).

## Log format (`p2panda-core`)

- An **operation** is a **header** plus a **body**. The header holds the author's Ed25519 public key, a signature, `seq_num`, a **backlink** (the hash of the previous operation), a timestamp, the payload hash and size, and **extensions**. The body holds the application bytes.
- **The header and body are separated** so headers can travel first and bodies load lazily, and *"payload deletion [is possible] without compromising log integrity"*.
- **Pruning** uses a `PruneFlag` extension, which marks an operation as a new starting point so earlier operations can be deleted.
- Encoding is CBOR, hashing is BLAKE3, and signatures are Ed25519.
- Log identity is left to applications (a `LogId` trait).

## Sync (`p2panda-sync`)

- It provides data-type-agnostic traits: a two-party `Protocol` over a sink and stream, and a `Manager` that orchestrates concurrent sync sessions per topic. Concrete implementations sync append-only logs for a topic.

## Group encryption (`p2panda-encryption`)

- **Key agreement:** the **2SM** protocol from Weidner et al., *"Key Agreement for Decentralized Secure Group Messaging with Strong Security Guarantees"* (DCGKA). It costs O(n) per change. Initial contact uses **X3DH**, and later rotations use **HPKE**. Members publish **key bundles** (identity keys plus prekeys).
- **Two schemes:**
  - **Data encryption:** one symmetric **group key** (XChaCha20-Poly1305), **rotated on member removal** (post-compromise security). **Late joiners can read earlier content.** Forward secrecy is optional, by deleting old keys.
  - **Message encryption:** a Double-Ratchet-style scheme with per-message keys and strong forward secrecy. It needs one-time prekeys, which are hard to guarantee in decentralized settings.
- **Concurrent membership changes:** a "strong removal" CRDT. A removed member can't add anyone, even concurrently, and two members who remove each other both leave. This needs **causal ordering**: operations form a DAG by hash references.
- **Sized for** groups of roughly **128 members**.
- **Warnings, quoted:**
  - *"This crate has not yet received a security audit."* An audit by Radically Open Security was announced.
  - *"We currently cannot recommend using this technology for high-risk use-cases when you cannot fully guarantee control over all devices and transport channels."*
  - Control messages reveal group membership metadata.

## Implications for BitBook

1. **Header and body separation matches our design.** Batches (headers) carry hashes, and blobs (bodies) are fetched by media policy. p2panda's point that **deleting a body shouldn't break verification** confirms SPEC §8: a batch hash-chains *batches*, not file contents, so a removed blob doesn't break the chain.
2. **Pruning via a flag is equivalent to our snapshots.** A snapshot batch is our "prune point" (SPEC §8.1). No change needed, but the `snapshot` flag plays the same role as `PruneFlag`.
3. **Per-audience encryption (SPEC §12): adopt the "data encryption" model and don't invent our own key agreement.** Our epoch key plus sealed boxes is a simplified version of the same idea, with key rotation on removal and late joiners able to read. **Recommendation for S0.7:**
   - Keep the **epoch-key model** (it matches data encryption semantically). BitBook's audiences are owner-controlled (only the owner adds or removes members), so there are **no concurrent membership changes** and no need for DCGKA's CRDT or causal ordering. The owner is the single writer of `audience.json`.
   - Wrap epoch keys for members with **HPKE (RFC 9180)** rather than raw sealed boxes. It's a standardized construction, and p2panda uses it for the same job. If NSec lacks HPKE, sealed boxes stay acceptable (V10 decides).
   - Use a **streaming AEAD** for blobs (libsodium `secretstream` XChaCha20-Poly1305, or an equivalent STREAM construction) rather than a hand-made chunk format.
   - Revisit `p2panda-encryption` after its 1.0 and audit, as an option inside the sidecar if BitBook ever needs multi-admin groups.
4. **Message encryption (a Double Ratchet) isn't needed in v1.0.** Chats already travel only between the two friends over TLS 1.3, and storage nodes aren't used for chats (SPEC §11.4). Note forward secrecy for chats at rest as a post-1.0 idea.
5. **The metadata warning applies to us too:** `audience.json` reveals membership to members. That's already in the threat model.
