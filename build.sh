#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Local build: runs the same checks CI will run (TODO P7).
#
# Usage: ./build.sh [all|dotnet|rust|soak]   (default: all)
#
#   soak  runs the heavy V5 iroh-blobs soak suite (not part of `all`). The size comes from
#         BITBOOK_SOAK_MB (default 4096). Run it on every iroh or iroh-blobs upgrade (ADR-0009).
#
# Toolchains (AGENTS.md → Environment) can be overridden with environment variables:
#   DOTNET    path to the dotnet executable (default: /opt/anaconda3/envs/dotnet/lib/dotnet/dotnet)
#   RUST_BIN  folder containing cargo and rustc (default: /opt/anaconda3/envs/rustvenv/bin)
set -euo pipefail

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly DOTNET="${DOTNET:-/opt/anaconda3/envs/dotnet/lib/dotnet/dotnet}"
readonly RUST_BIN="${RUST_BIN:-/opt/anaconda3/envs/rustvenv/bin}"
readonly SIDECAR_MANIFEST="${REPO_ROOT}/native/bitbook-net/Cargo.toml"
readonly VECTORS_MANIFEST="${REPO_ROOT}/docs/test-vectors/generator/Cargo.toml"
readonly TARGET="${1:-all}"

# No telemetry, ever (AGENTS.md invariant 7).
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export PATH="${RUST_BIN}:${PATH}"

step() {
    printf '\n==> %s\n' "$*"
}

require() {
    if ! command -v "$1" > /dev/null 2>&1 && [[ ! -x "$1" ]]; then
        printf 'error: %s not found. See AGENTS.md → Environment.\n' "$1" >&2
        exit 1
    fi
}

build_dotnet() {
    require "${DOTNET}"
    cd "${REPO_ROOT}"
    step ".NET restore (locked: lock files must be up to date)"
    "${DOTNET}" restore BitBook.slnx --locked-mode
    step ".NET build (warnings are errors, code style enforced)"
    "${DOTNET}" build BitBook.slnx --no-restore -nologo
    step ".NET format check"
    "${DOTNET}" format BitBook.slnx --verify-no-changes --no-restore
    step ".NET tests"
    "${DOTNET}" test --solution BitBook.slnx --no-build
}

build_rust() {
    require cargo
    step "Rust format check"
    cargo fmt --manifest-path "${SIDECAR_MANIFEST}" --check
    step "Rust clippy (warnings are errors)"
    cargo clippy --manifest-path "${SIDECAR_MANIFEST}" --all-targets --locked -- -D warnings
    step "Rust tests"
    cargo test --manifest-path "${SIDECAR_MANIFEST}" --locked
    step "Rust build"
    cargo build --manifest-path "${SIDECAR_MANIFEST}" --locked
    step "Test-vector generator: format, clippy, tests"
    cargo fmt --manifest-path "${VECTORS_MANIFEST}" --check
    cargo clippy --manifest-path "${VECTORS_MANIFEST}" --all-targets --locked -- -D warnings
    cargo test --manifest-path "${VECTORS_MANIFEST}" --locked
    step "Test vectors are reproducible (docs/test-vectors/v1 matches a fresh run)"
    cargo run --manifest-path "${VECTORS_MANIFEST}" --locked --quiet -- check "${REPO_ROOT}/docs/test-vectors/v1"
}

build_soak() {
    require cargo
    step "Rust soak suite (V5, BITBOOK_SOAK_MB=${BITBOOK_SOAK_MB:-4096})"
    cargo test --manifest-path "${SIDECAR_MANIFEST}" --release --locked --test soak -- --ignored --nocapture --test-threads=1
}

case "${TARGET}" in
    all)
        build_dotnet
        build_rust
        ;;
    dotnet)
        build_dotnet
        ;;
    rust)
        build_rust
        ;;
    soak)
        build_soak
        ;;
    *)
        printf 'usage: %s [all|dotnet|rust|soak]\n' "$0" >&2
        exit 2
        ;;
esac

step "All checks passed (${TARGET})."
