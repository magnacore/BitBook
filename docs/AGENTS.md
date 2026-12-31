# docs/AGENTS.md

## Purpose

Durable project documentation that isn't one of the root documents: architecture decision records, research notes, design specs, validation reports and the golden test vectors.

## Ownership

Everything under `docs/`. The root documents (`feasability_analysis.md`, `SPEC.md`, `TODO.md`, `AGENTS.md`, `README.md`) stay owned by the root `AGENTS.md`.

## Local Contracts

- **`adr/`:** one decision per ADR, copied from `0000-template.md` and numbered sequentially. Accepted ADRs are **never edited**. A change of decision is a new ADR that supersedes the old one, and both statuses are updated. Keep `adr/README.md` current.
- **`research/`**: notes on studied projects (`p2panda.md`, `bailiwick.md`, `ssb.md`). Each note ends with "Implications for BitBook". Ideas only: no code is copied from other projects unless its license allows it, with attribution.
- **`design/`**: detailed design specs that are too specific for the root documents.
  - `color-tokens.md` is **generated** by `palette/` (`dotnet run --project docs/design/palette -- <seed> <style> <name> <date>`): it's the source of truth for colour values, **never hand-edited**. The same run writes `Colors.axaml` and `FluentBase.axaml` in `src/BitBook.App/Theme/`, and stops without writing when a text and background pairing misses its contrast target. `palette/` isn't part of `BitBook.slnx` or `./build.sh`.
  - `plugin-api.md` is **authored**: the plugin contract (`bitbook.plugin.v1`), changed together with `BitBook.Plugins.*` and `plugin.proto`.
  - `friend-group-node.md` is **authored**: how one always-on box serves a circle of friends (TODO 5.10), changed together with `src/BitBook.Daemon/Box/`, `box.proto` and `deploy/node/`.
- **`validation/`** (Stage 0, V1–V14): one report per experiment (`Vn.md`), covering the goal, setup, results, verdict and follow-ups. Negative results need a control that shows the same setup succeeding. Later stage checks use the same shape under a descriptive name: `spec-1.0-review.md` (TODO 2.18), `stage-3-soak.md` (TODO 3.8), `stage-5-scale.md` (TODO 5.4).
  - `spec-1.0-review.md` (TODO 2.18): the review of SPEC 1.0 against the implementation, with what isn't implemented yet. Update it when one of its planned or unimplemented items is done.
  - Spike code that isn't a test of an existing project goes in `Vn-spike/` next to its report, with SPDX headers and its raw results. It's **not** part of `BitBook.slnx` or `./build.sh`: its own empty `Directory.Build.props` and `Directory.Packages.props` shield it from the repository build settings. Currently `V13-spike/` (media engines).
- **`user/`** (TODO 5.11): the user guide, for people using BitBook, not developers: plain words, the app's own labels, the command line as a second way. Every step must match the app as it is; a change to a screen, a default or a flow updates the page that describes it. Limits are stated honestly (the threat model's §1, in user terms, is `privacy.md`).
- **`testers/`**: the guide for friends who help test a pre-release (`tester-guide.tex`, LaTeX). `build-guide.sh <AppImage> [<download page>]` writes that AppImage's version, file name and SHA-256 (and, for a published test build, where to download it, and a section each for the Mac's disk image and the Windows installer given in `BITBOOK_MAC_FILE` and `BITBOOK_WINDOWS_FILE`) into it and builds `artifacts/docs/BitBook-tester-guide-<version>.pdf` with XeLaTeX and Inter (the app's font); the icon is the app's (`packaging/icons/`). Same rules as `user/`: plain words, the app's labels, every step true to the build it ships with. Rebuild it for each AppImage given to testers; `./build.sh tester` does (TODO 5.20).
- **`images/`**: pictures the docs show. `screenshots/` holds the README's screenshots, generated only, never edited by hand: `images/update-screenshots.sh` renders them headless (`tests/BitBook.App.Tests/ReadmePictures.cs`, sample people only, no emoji since the renderer has none) and copies them here. Rerun it after a visible UI change, and look at every picture before committing.
- **`test-vectors/`**: golden vectors and their generator, with byte-exact rules. See its own AGENTS.md.

## Work Guidance

- Reference the analysis, SPEC and TODO by section or task ID. Don't copy their content.

## Verification

None yet.

## Child DOX Index

| Path | Contents |
|---|---|
| [test-vectors/AGENTS.md](test-vectors/AGENTS.md) | Golden vectors for `format: 1` (`v1/`, generated and byte-exact) and the independent Rust generator (`generator/`) |
