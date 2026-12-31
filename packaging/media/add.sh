#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Puts the media libraries (build.sh) into a package that's being built: the files beside BitBook's programs, which look
# for them there, and their licenses with the other third-party ones.
#
# Usage: packaging/media/add.sh <linux-x64|win-x64|osx-arm64> <programs' folder> <third-party documents' folder>
# Takes artifacts/media/<target>, which must have been built from this checkout's sources and script.
set -euo pipefail

fail() { printf 'media: %s\n' "$*" >&2; exit 1; }
[[ $# -eq 3 && -d "$2" && -d "$3" ]] || fail "usage: add.sh <target> <programs' folder> <third-party documents' folder>"
readonly HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly SET="$(cd "${HERE}/../.." && pwd)/artifacts/media/$1"
[[ -d "${SET}" ]] || fail "${SET} is missing: packaging/media/fetch.sh $1 gets it from GitHub"
[[ "$(cat "${SET}/licenses/BUILD.txt")" == "$("${HERE}/build.sh" --id)" ]] || fail "${SET} was built from other sources than this checkout's: move it away and fetch it again"

while read -r file; do
    [[ ! -e "$2/${file}" ]] || fail "$2/${file} is there already"
    cp -p "${SET}/${file}" "$2/${file}"
done < <(cd "${SET}" && find . -maxdepth 1 -type f | sed 's|^\./||')
mkdir -p "$3/media"
cp -R "${SET}/licenses/." "$3/media/"
printf '\n== Media libraries (licenses in media/, sources in media/SOURCES.txt) ==\n' >> "$3/INDEX.txt"
sed -n '4,$p' "${SET}/licenses/SOURCES.txt" >> "$3/INDEX.txt"
