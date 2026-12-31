#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds the Windows installer (TODO 5.7f) from the folder build-zip.sh made, with Inno Setup 6 (the owner's choice,
# 2026-12-31), which GitHub's Windows machines have. Unsigned until TODO 5.8.
#
#   artifacts/windows/<version>/BitBook-<version>-Windows-x64-Setup.exe
#
# Usage: build-setup.sh <artifacts/windows/<version>>     ISCC names another compiler than the usual place's.
set -euo pipefail
fail() { printf 'build-setup: %s\n' "$*" >&2; exit 1; }
[[ $# -eq 1 && -d "$1" ]] || fail "usage: build-setup.sh <artifacts/windows/<version>>"

readonly HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
readonly OUT="$(cd "$1" && pwd)"
readonly VERSION="$(basename "${OUT}")"
readonly NAME="BitBook-${VERSION//\~/-}-Windows-x64"
readonly COMPILER="${ISCC:-/c/Program Files (x86)/Inno Setup 6/ISCC.exe}"
[[ -f "${OUT}/${NAME}/app/BitBook.Desktop.exe" ]] || fail "${OUT}/${NAME} isn't there: run build-zip.sh first"
[[ ! -e "${OUT}/${NAME}-Setup.exe" ]] || fail "${NAME}-Setup.exe exists already"
[[ -f "${COMPILER}" ]] || fail "Inno Setup 6 isn't installed (${COMPILER})"

# Windows wants four numbers: 1.2.3 is 1.2.3.0, and the test build 0.0.0~test7 is 0.0.0.7.
[[ "${VERSION}" =~ ^([0-9]+)\.([0-9]+)\.([0-9]+)(~test([0-9]+))? ]] || fail "'${VERSION}' isn't a version"
readonly NUMBERS="${BASH_REMATCH[1]}.${BASH_REMATCH[2]}.${BASH_REMATCH[3]}.${BASH_REMATCH[5]:-0}"

# (Git Bash rewrites arguments that look like paths, and /D… does.)
MSYS2_ARG_CONV_EXCL='*' "${COMPILER}" /Qp "/DAppVersion=${VERSION//\~/-}" "/DFileVersion=${NUMBERS}" \
    "/DSource=$(cygpath -w "${OUT}/${NAME}")" "/DOutput=$(cygpath -w "${OUT}")" "/DName=${NAME}-Setup" "$(cygpath -w "${HERE}/BitBook.iss")"
[[ -f "${OUT}/${NAME}-Setup.exe" ]] || fail "no installer was made"
ls -lh "${OUT}/${NAME}-Setup.exe"
