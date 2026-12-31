#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Gets the media libraries that GitHub built from this checkout's packaging/media/ (media.yml) into
# artifacts/media/<target>, and checks them. The development machine can't build them (no nasm, meson or cmake), and the
# Linux packages are built there. Does nothing if the right set is there already.
#
# Usage: packaging/media/fetch.sh <linux-x64|win-x64|osx-arm64>      (needs `gh`, signed in)
set -euo pipefail

fail() { printf 'media: %s\n' "$*" >&2; exit 1; }
readonly TARGET="${1:-}"
case "${TARGET}" in linux-x64 | win-x64 | osx-arm64) ;; *) fail "usage: fetch.sh <linux-x64|win-x64|osx-arm64>" ;; esac
readonly HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly MEDIA="$(cd "${HERE}/../.." && pwd)/artifacts/media"
readonly SET="${MEDIA}/${TARGET}"
readonly REPOSITORY="magnacore/BitBook"
readonly ID="$("${HERE}/build.sh" --id)"
if [[ -d "${SET}" ]]; then
    [[ "$(cat "${SET}/licenses/BUILD.txt" 2> /dev/null)" == "${ID}" ]] || fail "${SET} was built from other sources: move it away first"
    exit 0
fi

# Its name carries what it was built from, so any run of develop that has it will do. Of develop only, and of this
# repository's: a pull request from anywhere can run a changed build.sh that claims the same ID.
run="$(gh api "repos/${REPOSITORY}/actions/artifacts?name=bitbook-media-${TARGET}-${ID}&per_page=100" --jq '[.artifacts[]
    | select((.expired | not) and .workflow_run.head_branch == "develop" and .workflow_run.head_repository_id == .workflow_run.repository_id)
    | .workflow_run.id][0] // empty')"
[[ -n "${run}" ]] || fail "GitHub has no build of this checkout's packaging/media for ${TARGET}: push it, or start the \"Media libraries\" workflow"
mkdir -p "${MEDIA}"
work="$(mktemp -d "${MEDIA}/fetch-XXXXXX")"
trap 'rm -rf -- "${work}"' EXIT
gh run download "${run}" --repo "${REPOSITORY}" --name "bitbook-media-${TARGET}-${ID}" --dir "${work}"
tar -xzf "${work}/bitbook-media-${TARGET}.tar.gz" -C "${work}"
[[ "$(cat "${work}/${TARGET}/licenses/BUILD.txt")" == "${ID}" ]] || fail "the download isn't the build it's named after"
"${HERE}/check.sh" "${TARGET}" "${work}/${TARGET}"
mv "${work}/${TARGET}" "${SET}"
printf 'Fetched %s\n' "${SET}"
