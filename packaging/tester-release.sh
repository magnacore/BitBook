#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# A test build for friends who help test BitBook (TODO 5.20), from the commit checked out (which must be clean):
#   1. the next test number N (one more than any local build, local tag or, when publishing, GitHub release `testN`);
#   2. `./build.sh package` as BitBook 0.0.0~testN: the .deb and the AppImage, each smoke-tested without installing;
#   3. the testers' guide for that AppImage (docs/testers/build-guide.sh), and the AppImage's .sha256 file;
#   4. only then, the older builds and guides in artifacts/ are deleted, and the new build's working folders, so only
#      the newest is left (artifacts/appimage-runtime/ always stays);
#   5. with --publish: the tag `testN` on this commit, pushed, and a GitHub *pre-release* `testN` with the AppImage, its
#      checksum and the guide; then the older `testK` pre-releases and their tags are deleted. Nothing goes into the
#      repository's files: the builds live on the release page only;
#   6. after publishing, `./build.sh clean` gives back the space the build took (TODO 5.21): bin/, obj/, the Rust
#      target/ folders. artifacts/ keeps this build.
#
# Usage: packaging/tester-release.sh [--publish]      (or ./build.sh tester [--publish])
# Needs: the AppImage runtime in artifacts/appimage-runtime/ (or APPIMAGE_RUNTIME), xelatex; for --publish, `gh` signed
# in, the branch `develop` checked out and pushed (testers get what's public).
set -euo pipefail

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
readonly ARTIFACTS="${REPO_ROOT}/artifacts"
readonly REPOSITORY="magnacore/BitBook"
fail() { printf 'tester-release: %s\n' "$*" >&2; exit 1; }
say() { printf '\n==> %s\n' "$*"; }

publish=false
case "${1:-}" in
    "") ;;
    --publish) publish=true ;;
    *) fail "usage: tester-release.sh [--publish]" ;;
esac

# --- Preconditions: a clean commit, the runtime file, and (publishing) a public develop.
cd "${REPO_ROOT}"
[[ -z "$(git status --porcelain)" ]] || fail "the working tree has changes: commit or stash them, so the build matches a commit"
export APPIMAGE_RUNTIME="${APPIMAGE_RUNTIME:-${ARTIFACTS}/appimage-runtime/20251108/runtime-x86_64}"
[[ -f "${APPIMAGE_RUNTIME}" ]] || fail "no AppImage runtime at ${APPIMAGE_RUNTIME} (packaging/AGENTS.md)"
command -v xelatex > /dev/null || fail "xelatex isn't installed (TeX Live)"
readonly COMMIT="$(git rev-parse HEAD)"
if ${publish}; then
    command -v gh > /dev/null || fail "gh isn't installed"
    gh auth status > /dev/null 2>&1 || fail "gh isn't signed in"
    [[ "$(git branch --show-current)" == "develop" ]] || fail "publish from develop (check it out first)"
    git fetch --quiet origin develop
    [[ "$(git rev-parse origin/develop)" == "${COMMIT}" ]] || fail "push develop first: testers get what's on GitHub"
fi

# --- 1. The next number.
highest=0
note() { [[ "$1" =~ ^[0-9]+$ ]] && (( $1 > highest )) && highest=$1 || true; }
for dir in "${ARTIFACTS}"/linux/0.0.0~test*; do
    [[ -d "${dir}" ]] && note "${dir##*~test}"
done
while read -r tag; do note "${tag#test}"; done < <(git tag -l 'test[0-9]*')
if ${publish}; then
    while read -r tag; do note "${tag#test}"; done < <(gh release list --repo "${REPOSITORY}" --limit 200 --json tagName --jq '.[].tagName' | grep -E '^test[0-9]+$' || true)
fi
readonly NUMBER=$(( highest + 1 ))
readonly TAG="test${NUMBER}"
readonly VERSION="0.0.0~${TAG}"
readonly DIR="${ARTIFACTS}/linux/${VERSION}"
readonly APPIMAGE="${DIR}/BitBook-0.0.0-${TAG}-x86_64.AppImage"
readonly GUIDE="${ARTIFACTS}/docs/BitBook-tester-guide-0.0.0-${TAG}.pdf"
readonly PAGE="https://github.com/${REPOSITORY}/releases/tag/${TAG}"
say "Test build ${NUMBER} (BitBook ${VERSION}) from ${COMMIT:0:7}"

# --- 2. Build and smoke-test the packages.
BITBOOK_VERSION="${VERSION}" "${REPO_ROOT}/build.sh" package
[[ -f "${APPIMAGE}" ]] || fail "the AppImage wasn't built"

# --- 3. The guide (naming the download page when published) and the checksum file.
say "The testers' guide"
if ${publish}; then
    "${REPO_ROOT}/docs/testers/build-guide.sh" "${APPIMAGE}" "${PAGE}"
else
    "${REPO_ROOT}/docs/testers/build-guide.sh" "${APPIMAGE}"
fi
(cd "${DIR}" && sha256sum "$(basename "${APPIMAGE}")" > "$(basename "${APPIMAGE}").sha256")

# --- 4. Only the newest build stays (generated files only, all under artifacts/).
say "Clearing older builds"
for dir in "${ARTIFACTS}"/linux/*; do
    [[ -e "${dir}" && "${dir}" != "${DIR}" ]] && rm -rf -- "${dir}"
done
for item in BitBook.AppDir publish stage shlibs shlibdeps.log; do
    rm -rf -- "${DIR:?}/${item}"
done
rm -rf -- "${DIR}"/smoke-*
for item in "${ARTIFACTS}"/docs/*; do
    [[ -e "${item}" && "${item}" != "${GUIDE}" ]] && rm -rf -- "${item}"
done
rm -rf -- "${ARTIFACTS}"/.run/*
du -sh "${ARTIFACTS}"

# --- 5. Publish: a pre-release on GitHub, and the older test pre-releases gone.
if ${publish}; then
    say "Publishing ${TAG} as a GitHub pre-release"
    git tag -a "${TAG}" -m "BitBook test build ${NUMBER}" "${COMMIT}"
    git push --quiet origin "refs/tags/${TAG}"
    notes="$(mktemp)"
    trap 'rm -f "${notes}"' EXIT
    cat > "${notes}" <<EOF
A **test build** of BitBook for friends who help test it: not a release, and not for everyday use yet. Linux, 64-bit Intel or AMD.

1. Download **$(basename "${APPIMAGE}")** and the guide (**$(basename "${GUIDE}")**) below.
2. Check the file: \`sha256sum $(basename "${APPIMAGE}")\` must print
   \`$(cut -d' ' -f1 "${APPIMAGE}.sha256")\`
3. Follow the guide: it takes about 20 minutes, with the person who invited you.

Built from ${COMMIT:0:7} on \`develop\`. Older test builds are removed when a new one comes out.
EOF
    gh release create "${TAG}" --repo "${REPOSITORY}" --verify-tag --prerelease --title "BitBook test build ${NUMBER}" --notes-file "${notes}" \
        "${APPIMAGE}" "${APPIMAGE}.sha256" "${GUIDE}"
    while read -r old; do
        [[ "${old}" =~ ^test[0-9]+$ && "${old}" != "${TAG}" ]] || continue
        say "Removing the older pre-release ${old}"
        gh release delete "${old}" --repo "${REPOSITORY}" --cleanup-tag --yes
        git tag -d "${old}" > /dev/null 2>&1 || true
    done < <(gh release list --repo "${REPOSITORY}" --limit 200 --json tagName,isPrerelease --jq '.[] | select(.isPrerelease) | .tagName')
    say "Published: ${PAGE}"

    # 6. The release is up: the build outputs are regenerable, so they give their space back.
    "${REPO_ROOT}/build.sh" clean
fi

say "Ready: ${APPIMAGE}"
printf '    %s\n' "$(cat "${APPIMAGE}.sha256")" "${GUIDE}"
