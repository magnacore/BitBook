# ADR-0009: Keep iroh-blobs 0.103 for blob transfer

- **Status:** Accepted
- **Date:** 2026-09-24
- **TODO:** D1 (from V5, V7)

## Context

iroh-blobs 0.103.0 is the only iroh-blobs line compatible with iroh 1.x, and its README says it's "not yet considered production quality". The alternatives were our own chunked BLAKE3 transfer over plain iroh streams, or downgrading to pre-1.0 iroh (analysis §5.4).

## Decision

**Keep iroh-blobs 0.103**, behind the sidecar's Blobs API, pinned exactly. Our own transfer stays the documented fallback.

## Evidence

V5 and V7 (docs/validation), at 4 GB on real endpoints with BitBook's access control:
- fallback between dying providers resumes at the missing offset
- 10 stop/restart cycles resume exactly
- **two SIGKILLs mid-write leave a store that recovers and holds a byte-identical file**
- 128 parts arrive in parallel from 3 providers and reassemble exactly
- peak memory is about 42 MiB for a single raw blob
- media can be referenced in place, with tampering detected

## Alternatives considered

- **Our own transfer:** more code, and would need its own hardening. It isn't needed, given the evidence.
- **iroh 0.35 + iroh-blobs 0.35:** gives up iroh 1.x.

## Consequences

- The **V5 soak suite is a regression gate**: it's rerun on every iroh or iroh-blobs upgrade (`./build.sh soak`), and nightly in CI once CI exists.
- The release gate in analysis §5.4 stays. Before v1.0, rerun V5 on the pinned version, and track the upstream durability PR.
- The sidecar shuts down through `Router::shutdown` only (V5 finding 1).

## References

docs/validation/V5.md, docs/validation/V7.md, analysis §5.4, ADR-0001.
