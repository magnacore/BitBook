# ADR-0005: SQLite is a disposable cache; the folder is the truth

- **Status:** Accepted
- **Date:** 2026-09-24

## Context

The GUI needs a fast timeline, search and counts over around 54,000 posts (150 friends × 6 months). Scanning Markdown files for every screen is too slow. But data must stay owned, readable and portable in the folder.

## Decision

`.local/index.db` (SQLite with FTS5) is a **derived, rebuildable cache**. The **daemon is its only writer**, updating it in the same code path as the folder. It reconciles against the folder at startup and rebuilds it if it's missing or corrupt.

## Alternatives considered

- **SQLite as the source of truth:** breaks "your data is a readable folder".
- **No index:** too slow.

## Consequences

- Losing the index loses only conveniences such as read state. Read markers also sync through the self feed.
- Every write path must update both the folder and the index.

## References

Analysis §7.11. SPEC §4.2. TODO 1.12.
