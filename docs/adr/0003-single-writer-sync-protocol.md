# ADR-0003: BitBook's own single-writer sync protocol

- **Status:** Accepted
- **Date:** 2026-09-24

## Context

No existing tool syncs a private, Markdown-based social folder the way BitBook needs. Multi-writer sync means merge conflicts, which is the hardest problem in sync.

## Decision

- Every feed has **exactly one author**, and each of the author's devices writes its **own hash-chained batch chain**.
- Content files have unique ULID names and are **never edited in place**.
- Friends track **signed heads**, fetch missing batches and blobs, and start from **snapshots** when far behind.
- Private state that several devices change (the self feed) is an **event log** with defined merge rules.

## Alternatives considered

- **Multi-writer CRDT stores (iroh-docs):** unnecessary for single-writer feeds.
- **Syncthing folder sync:** see ADR-0001.

## Consequences

- No merge conflicts in feeds.
- Retention works through snapshots.
- The sync engine is ours to build and test thoroughly (property tests on chains, fake-transport tests).

## References

Analysis §6. SPEC §7.5, §8. TODO 1.9–1.10, 2.7–2.9.
