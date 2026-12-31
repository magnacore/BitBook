#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds the testers' guide (tester-guide.tex) as a PDF for one AppImage: its version, file name and SHA-256 are written
# into the guide, so testers can check the file they got. XeLaTeX (TeX Live) with the Inter font.
#
# Usage: docs/testers/build-guide.sh <BitBook-…-x86_64.AppImage> [<download page URL>]
# Environment: BITBOOK_MAC_FILE=<BitBook-…-macOS-arm64.dmg>, BITBOOK_WINDOWS_FILE=<BitBook-…-Windows-x64-Setup.exe> (a section each).
# Output: artifacts/docs/BitBook-tester-guide-<version>.pdf (a new file; an existing one is never overwritten).
set -euo pipefail

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
fail() { printf 'build-guide: %s\n' "$*" >&2; exit 1; }
[[ ($# -eq 1 || $# -eq 2) && -f "$1" ]] || fail "usage: build-guide.sh <BitBook-…-x86_64.AppImage> [<download page URL>]"
command -v xelatex > /dev/null || fail "xelatex isn't installed (TeX Live)"

readonly APPIMAGE="$(readlink -f "$1")"
readonly FILE="$(basename "${APPIMAGE}")"
[[ "${FILE}" =~ ^BitBook-(.+)-x86_64\.AppImage$ ]] || fail "${FILE} isn't named BitBook-<version>-x86_64.AppImage"
readonly VERSION="${BASH_REMATCH[1]}"
readonly HASH="$(sha256sum "${APPIMAGE}" | cut -d' ' -f1)"
readonly OUT="${REPO_ROOT}/artifacts/docs"
readonly PDF="${OUT}/BitBook-tester-guide-${VERSION}.pdf"
[[ ! -e "${PDF}" ]] || fail "${PDF} exists already"

work="${OUT}/build-${VERSION}-$(date +%H%M%S)"
mkdir -p "${work}"
# LaTeX needs underscores escaped in the file name; the rest is plain.
# A published build says where to download it (TODO 5.20); otherwise the guide says the file came from whoever invited them.
extra="$(printf '\\newcommand{\\BBIcon}{%s}' "${REPO_ROOT}/packaging/icons/bitbook-512.png")"
if [[ $# -eq 2 ]]; then
    [[ "$2" =~ ^https://[A-Za-z0-9./_-]+$ ]] || fail "the download page must be a plain https:// URL"
    extra+="$(printf '\\newcommand{\\BBGetIt}{which you can download from \\url{%s}, with this guide}' "$2")"
fi
# A test build with a Mac disk image or a Windows installer (TODO 5.7d, 5.7f) gets the guide's section for it, with that file's name and
# SHA-256: \BBMacFile and \BBMacHash, \BBWinFile and \BBWinHash.
platform() {      # <Mac|Win> <file, or empty>
    [[ -n "$2" ]] || return 0
    [[ -f "$2" ]] || fail "no file at $2"
    local name
    name="$(basename "$2")"
    [[ "${name}" =~ ^[A-Za-z0-9.~-]+\.(dmg|exe)$ ]] || fail "${name}: unexpected characters for the guide"
    printf '\\newcommand{\\BB%sFile}{%s}\\newcommand{\\BB%sHash}{%s}' "$1" "${name}" "$1" "$(sha256sum "$2" | cut -d' ' -f1)"
}
mac="$(platform Mac "${BITBOOK_MAC_FILE:-}")"
windows="$(platform Win "${BITBOOK_WINDOWS_FILE:-}")"
readonly SIZE="$((($(stat -c %s "${APPIMAGE}") + 500000) / 1000000))"
printf '\\newcommand{\\BBVersion}{%s}\n\\newcommand{\\BBFile}{%s}\n\\newcommand{\\BBHash}{%s}\n\\newcommand{\\BBSize}{%s}\n%s\n%s\n%s\n\\input{%s}\n' \
    "${VERSION}" "${FILE//_/\\_}" "${HASH}" "${SIZE}" "${extra}" "${mac}" "${windows}" "${REPO_ROOT}/docs/testers/tester-guide.tex" > "${work}/guide.tex"
for _ in 1 2; do
    (cd "${work}" && xelatex -interaction=nonstopmode -halt-on-error guide.tex > guide.build.log) || fail "xelatex failed (see ${work}/guide.build.log)"
done
cp "${work}/guide.pdf" "${PDF}"
printf 'Built %s\n' "${PDF}"
