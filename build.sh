#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Local build: runs the same checks CI will run (TODO P7).
#
# Usage: ./build.sh [all|dotnet|rust|soak|scale|package|tester [--publish]|clean]   (default: all)
#
#   soak  runs the heavy soaks (not part of `all`): the V5 iroh-blobs suite, then the daemon soak (TODO 3.8:
#         real daemons and sidecars, several providers, churn, kills; it writes about 9x the size to disk).
#         The size comes from BITBOOK_SOAK_MB (default 4096). Run it on every iroh or iroh-blobs upgrade
#         (ADR-0009). BITBOOK_SOAK_REPORT names a file for the daemon soak's timings.
#   scale runs the scale test (TODO 5.4, not part of `all`): one account with BITBOOK_SCALE_FRIENDS friends (default
#         150) and six months of their posts; it measures indexing, timeline latency, index size, memory and
#         starting again. BITBOOK_SCALE_REPORT names a file for the report (docs/validation/stage-5-scale.md).
#   package builds the Linux packages (TODO 5.7, not part of `all`) into artifacts/linux/<version>/ and smoke-tests
#         them by unpacking and running them (nothing is installed): the .deb, and the AppImage with APPIMAGE_RUNTIME. See packaging/AGENTS.md for BITBOOK_VERSION and
#         APPIMAGE_RUNTIME.
#   tester builds the next test build for testers (TODO 5.20, packaging/tester-release.sh): the packages, their smoke tests
#         and the testers' guide, then clears older builds from artifacts/. With --publish it also makes it a GitHub
#         pre-release (`testN`, from a clean, pushed develop) and removes the older test pre-releases, then runs clean.
#   clean removes the regenerable build outputs to give the space back (TODO 5.21): every bin/ and obj/, the Rust target/
#         folders and leftover test sockets, each only if git ignores it and nothing in it is tracked. artifacts/ (the
#         newest build and the AppImage runtime) stays. The next build recompiles everything (the package caches stay).
#
# Toolchains (AGENTS.md → Environment) can be overridden with environment variables:
#   DOTNET    path to the dotnet executable (default: dotnet on PATH, the apt install)
#   RUST_BIN  folder containing cargo and rustc (default: /opt/anaconda3/envs/rustvenv/bin)
set -euo pipefail

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly DOTNET="${DOTNET:-dotnet}"
readonly RUST_BIN="${RUST_BIN:-/opt/anaconda3/envs/rustvenv/bin}"
readonly SIDECAR_MANIFEST="${REPO_ROOT}/native/bitbook-net/Cargo.toml"
readonly CORE_COVERAGE_MIN=90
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

# A slip in a script that only the packages use would otherwise show up on GitHub, after the push (TODO 5.45a).
check_scripts() {
    step "Shell scripts: syntax"
    cd "${REPO_ROOT}"
    local script failed=0
    while IFS= read -r script; do
        bash -n "${script}" || failed=1
    done < <(git grep -lE '^#!/(usr/)?bin/(env )?(ba)?sh' -- ':!native/bitbook-net/vendor' | sort)
    (( failed == 0 )) || { echo "a shell script has a syntax error (above)" >&2; exit 1; }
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
    step "Sidecar binary for the .NET network tests (tests/BitBook.Net.Tests launch it)"
    cargo build --manifest-path "${SIDECAR_MANIFEST}" --locked
    step ".NET tests"
    "${DOTNET}" test --solution BitBook.slnx --no-build
    step ".NET Core line coverage (coverlet, at least ${CORE_COVERAGE_MIN}%)"
    local coverage_dir="${REPO_ROOT}/tests/BitBook.Core.Tests/bin/coverage"
    rm -rf "${coverage_dir}"
    "${DOTNET}" test --project tests/BitBook.Core.Tests --no-build --coverlet \
        --coverlet-include "[BitBook.Core]*" --coverlet-output-format cobertura --results-directory "${coverage_dir}" > /dev/null
    local report rate
    report="$(find "${coverage_dir}" -name 'coverage.cobertura*.xml' | head -n 1)"
    [[ -n "${report}" ]] || { echo "no coverage report in ${coverage_dir}" >&2; exit 1; }
    rate="$(sed -n 's/^<coverage line-rate="\([0-9.]*\)".*/\1/p' "${report}" | head -n 1)"
    # coverlet.MTP can't enforce a threshold yet, so the report is checked here (TODO Stage 1 exit criterion).
    awk -v rate="${rate}" -v min="${CORE_COVERAGE_MIN}" 'BEGIN {
        printf "BitBook.Core line coverage: %.1f%%\n", rate * 100
        if (rate * 100 < min) { printf "below the %d%% minimum\n", min; exit 1 }
    }'
}

build_rust() {
    require cargo
    step "Rust format check"
    cargo fmt --manifest-path "${SIDECAR_MANIFEST}" --check
    step "Rust clippy (warnings are errors)"
    cargo clippy --manifest-path "${SIDECAR_MANIFEST}" --all-targets --locked --no-deps -- -D warnings  # not vendor/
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
    require "${DOTNET}"
    export BITBOOK_SOAK_MB="${BITBOOK_SOAK_MB:-4096}"
    step "Rust soak suite (V5, BITBOOK_SOAK_MB=${BITBOOK_SOAK_MB})"
    cargo test --manifest-path "${SIDECAR_MANIFEST}" --release --locked --test soak -- --ignored --nocapture --test-threads=1
    step "Daemon soak (TODO 3.8, BITBOOK_SOAK_MB=${BITBOOK_SOAK_MB})"
    cd "${REPO_ROOT}"
    cargo build --manifest-path "${SIDECAR_MANIFEST}" --locked
    "${DOTNET}" build BitBook.slnx -nologo
    "${DOTNET}" test --project tests/BitBook.Integration.Tests --no-build -- --filter-class "*SoakTests"
}

build_scale() {
    require "${DOTNET}"
    export BITBOOK_SCALE_FRIENDS="${BITBOOK_SCALE_FRIENDS:-150}"
    step "Scale test (TODO 5.4, BITBOOK_SCALE_FRIENDS=${BITBOOK_SCALE_FRIENDS})"
    cd "${REPO_ROOT}"
    "${DOTNET}" build BitBook.slnx -nologo
    "${DOTNET}" test --project tests/BitBook.Integration.Tests --no-build -- --filter-class "*ScaleTests"
}

build_package() {
    require cargo
    require "${DOTNET}"
    require dpkg-deb
    step "Linux packages (TODO 5.7)"
    "${REPO_ROOT}/packaging/linux/build-packages.sh"
    local version="${BITBOOK_VERSION:-0.0.0~git$(git -C "${REPO_ROOT}" rev-parse --short HEAD)}"
    step "Smoke test of the .deb"
    "${REPO_ROOT}/packaging/linux/smoke-test.sh" "${REPO_ROOT}/artifacts/linux/${version}/bitbook_${version}_amd64.deb"
    local appimage="${REPO_ROOT}/artifacts/linux/${version}/BitBook-${version//\~/-}-x86_64.AppImage"
    if [[ -f "${appimage}" ]]; then
        step "Smoke test of the AppImage"
        "${REPO_ROOT}/packaging/linux/smoke-test.sh" "${appimage}"
    fi
}

build_clean() {
    step "Removing regenerable build outputs (TODO 5.21)"
    cd "${REPO_ROOT}"
    local before
    before="$(du -sh . | cut -f1)"
    local -a outputs=()
    mapfile -d '' outputs < <(find . -path ./.git -prune -o -path ./artifacts -prune -o -type d \( -name bin -o -name obj \) -print0)
    outputs+=(./native/bitbook-net/target ./docs/test-vectors/generator/target ./tests/.run ./artifacts/.run)
    local dir
    for dir in "${outputs[@]}"; do
        [[ -d "${dir}" ]] || continue
        # Only what git ignores and tracks nothing in: never a source folder that happens to be called bin.
        if ! git check-ignore -q "${dir}" || [[ -n "$(git ls-files -- "${dir}")" ]]; then
            printf '  kept %s (not a build output)\n' "${dir}"
            continue
        fi
        rm -rf -- "${dir}"
    done
    printf '  %s before, %s now (artifacts/ kept)\n' "${before}" "$(du -sh . | cut -f1)"
}

case "${TARGET}" in
    all)
        check_scripts
        build_dotnet
        build_rust
        ;;
    dotnet)
        check_scripts
        build_dotnet
        ;;
    rust)
        build_rust
        ;;
    soak)
        build_soak
        ;;
    scale)
        build_scale
        ;;
    package)
        check_scripts
        build_package
        ;;
    tester)
        "${REPO_ROOT}/packaging/tester-release.sh" "${@:2}"
        exit 0
        ;;
    clean)
        build_clean
        ;;
    *)
        printf 'usage: %s [all|dotnet|rust|soak|scale|package|tester [--publish]|clean]\n' "$0" >&2
        exit 2
        ;;
esac

step "All checks passed (${TARGET})."
