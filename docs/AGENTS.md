# docs/AGENTS.md

## Purpose

Durable project documentation that isn't one of the root documents: architecture decision records now, and later research notes, validation reports and golden test vectors.

## Ownership

Everything under `docs/`. The root documents (`feasability_analysis.md`, `SPEC.md`, `TODO.md`, `AGENTS.md`, `README.md`) stay owned by the root `AGENTS.md`.

## Local Contracts

- **`adr/`:** one decision per ADR, copied from `0000-template.md` and numbered sequentially. Accepted ADRs are **never edited**. A change of decision is a new ADR that supersedes the old one, and both statuses are updated. Keep `adr/README.md` current.
- **`research/`**: notes on studied projects (`p2panda.md`, `bailiwick.md`, `ssb.md`). Each note ends with "Implications for BitBook". Ideas only: no code is copied from other projects unless its license allows it, with attribution.
- **`design/`**: generated design artifacts. `color-tokens.md` is the source of truth for colour values, is **regenerated, never hand-edited**, and is changed together with `src/BitBook.App/Theme/`.
- **`validation/`** (Stage 0, V1–V14): one report per experiment (`Vn.md`), covering the goal, setup, results, verdict and follow-ups. Negative results need a control that shows the same setup succeeding.
- **`test-vectors/`** (Stage 0, S0.9): gets its own child AGENTS.md when created, because its files are **byte-exact** (`.gitattributes` marks them `-text -eol`).

## Work Guidance

- Reference the analysis, SPEC and TODO by section or task ID. Don't copy their content.

## Verification

None yet.

## Child DOX Index

None yet. `test-vectors/AGENTS.md` is planned (TODO S0.9).
