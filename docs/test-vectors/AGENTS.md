# docs/test-vectors/AGENTS.md

## Purpose

Golden test vectors for `format: 1` (SPEC §17.3), and the independent generator that computes them. Every implementation (the C# core in Stage 1, and any later one) MUST reproduce every valid vector byte for byte and reject every invalid one.

## Ownership

- `v1/`: generated vector files. **Never hand-edit them.**
- `generator/`: the Rust crate that writes `v1/` (`bitbook-testvec`). It isn't part of the sidecar.
- SPEC.md stays owned by the root. The BIP39 word list lives in `src/BitBook.Core/Resources/Bip39/english.txt` (one copy, shared).

## Local Contracts

- **Byte-exact.** `.gitattributes` marks `docs/test-vectors/**` as `-text -eol`. No tool may reformat, re-indent, re-encode or change line endings in `v1/`.
- **Test-only seeds.** Every key comes from `BLAKE3("BitBook TEST VECTOR ONLY: " || label)` and is public. Never reuse one for a real identity.
- **Independence.** The generator uses iroh's own Rust crypto crates (`blake3`, `ed25519-dalek`, `curve25519-dalek`) and shares no code with `BitBook.Core`. Keep it that way: vectors computed by the code under test prove nothing.
- **Self-checks first.** The generator asserts the published vectors (RFC 8032, RFC 7748, BLAKE3, BIP-350, BIP39, the ULID README) and verifies every document it writes, including that each `files/invalid/` document fails for its stated reason.
- **Format changes** update SPEC.md, the generator and `v1/` in the same commit. A new format version gets a new `vN/` folder, and `v1/` stays frozen.
- Dependencies are exact pins, the same versions the sidecar builds through iroh (owner approval 2026-09-25). Changing them needs the owner (AGENTS.md → Ask before).

## Work Guidance

- Regenerate: `cargo run --manifest-path docs/test-vectors/generator/Cargo.toml --locked -- generate docs/test-vectors/v1` (with `/opt/anaconda3/envs/rustvenv/bin` on `PATH`).
- Add a vector by adding it to the generator, not to `v1/`. Keep labels stable, because they seed the keys.
- `v1/documents.json` indexes every signed file: its tag, the key that verifies it, the payload, the signature and the hash. `chains` lists the batch chains, and `invalid` lists the files that must be rejected, each with the rule it breaks.
- Clippy pedantic with `-D warnings`, rustfmt, no `unsafe`, SPDX headers, like the sidecar.

## Verification

`./build.sh rust` runs the generator's fmt check, clippy and tests, then `check docs/test-vectors/v1`, which fails if any committed file differs from a fresh run, or if a file is missing or unexpected.

## Child DOX Index

None.
