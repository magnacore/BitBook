#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks a built BitBook-…-macOS-arm64.dmg without installing it (TODO 5.7d, 5.7f), as packaging/linux/smoke-test.sh
# checks the Linux packages: it opens the disk image, copies the app into a new folder (as a user drags it to
# Applications) and runs what it carries from there, with HOME, the runtime directory (TMPDIR) and the BitBook folder
# inside it, and nothing that leaves the machine:
#   - the image holds the app and a link to Applications;
#   - every program and library in it is signed (ad-hoc at least: Apple Silicon runs nothing else);
#   - the CLI runs, and the bundled .NET host finds its own runtimes;
#   - the daemon starts on the bundle's runtime, not a system one, and starts the bundle's sidecar;
#   - an account is created through the CLI, and the daemon runs it;
#   - the desktop app starts and keeps running (CI's Mac has a window server), and starts its daemon from the bundle.
# Nothing is deleted: the folder stays for a look.
#
# Usage: smoke-test.sh <BitBook-…-macOS-arm64.dmg> [<new work folder>]
set -euo pipefail

fail() { printf 'smoke-test: FAIL: %s\n' "$*" >&2; exit 1; }
[[ $# -ge 1 && -f "$1" ]] || fail "usage: smoke-test.sh <BitBook-…-macOS-arm64.dmg> [<new work folder>]"
[[ "$(uname -s)" == "Darwin" ]] || fail "run it on a Mac"
readonly PACKAGE="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
readonly WORK="${2:-$(dirname "${PACKAGE}")/smoke-$(date +%Y%m%d-%H%M%S)}"
[[ ! -e "${WORK}" ]] || fail "${WORK} exists already"

# The daemon's socket lives in $TMPDIR/bitbook on macOS, and a socket path has at most 103 bytes: a short folder.
readonly RUN="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/artifacts/.run/$(od -An -N3 -tx1 /dev/urandom | tr -d ' \n')"
mkdir -p "${WORK}/root" "${WORK}/home" "${RUN}"
chmod 0700 "${RUN}"
readonly APP="${WORK}/root/BitBook.app"
readonly BIN="${APP}/Contents/MacOS"
readonly FOLDER="${WORK}/home/BitBook"
export HOME="${WORK}/home" TMPDIR="${RUN}/" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
unset DOTNET_ROOT DOTNET_HOST_PATH
pids=()
cleanup() { for pid in "${pids[@]}"; do kill "${pid}" 2>/dev/null || true; done; pkill -f "${BIN}/bitbookd" 2>/dev/null || true; }
trap cleanup EXIT

echo "== the disk image holds the app and a link to Applications"
readonly IMAGE="${WORK}/image"
hdiutil attach "${PACKAGE}" -nobrowse -readonly -mountpoint "${IMAGE}" > "${WORK}/attach.txt" || fail "the disk image doesn't open"
[[ "$(readlink "${IMAGE}/Applications")" == "/Applications" ]] || fail "no link to Applications in the disk image"
ditto "${IMAGE}/BitBook.app" "${APP}" || fail "copying the app out of the disk image"
for _ in 1 2 3 4 5; do hdiutil detach "${IMAGE}" > /dev/null 2>&1 && break; sleep 2; done
[[ ! -d "${IMAGE}/BitBook.app" ]] || fail "the disk image doesn't close"

echo "== every program and library is signed (Apple Silicon runs nothing else)"
mkdir -p "${WORK}/signatures"
while read -r file; do
    # A copy outside the bundle: inside it, codesign takes the main program for the whole (unsealed) bundle.
    copy="${WORK}/signatures/$(basename "${file}")"
    cp -p "${file}" "${copy}"
    codesign --verify "${copy}" 2> /dev/null || fail "${file#"${APP}/"} isn't signed"
done < <(find "${BIN}" -type f -exec sh -c 'file -b "$1" | grep -q "Mach-O" && echo "$1"' _ {} \;)

# Nothing leaves the machine: no DHT, no mDNS, no relays.
mkdir -p "${FOLDER}"
printf '[network]\nrelays = []\ndht = false\ndht_publish = false\ndht_public_bootstrap = false\nmdns = "off"\n' > "${FOLDER}/bitbook.toml"

echo "== the CLI runs"
"${BIN}/bitbook" --help > "${WORK}/help.txt" || fail "bitbook --help"
grep -q "invite" "${WORK}/help.txt" || fail "bitbook --help doesn't list its commands"

echo "== the private runtime"
"${BIN}/dotnet/dotnet" --list-runtimes > "${WORK}/runtimes.txt" || fail "the bundled dotnet host doesn't run"
grep -q "^Microsoft.NETCore.App 10\." "${WORK}/runtimes.txt" || fail "the bundled host doesn't find its runtime"
grep -q "^Microsoft.AspNetCore.App 10\." "${WORK}/runtimes.txt" || fail "the bundled host doesn't find ASP.NET Core"

echo "== the daemon starts"
"${BIN}/bitbookd" --folder "${FOLDER}" > "${WORK}/daemon.log" 2>&1 &
daemon=$!
pids+=("${daemon}")
for _ in $(seq 1 60); do
    "${BIN}/bitbook" --folder "${FOLDER}" status > "${WORK}/status.txt" 2>&1 && break
    kill -0 "${daemon}" 2>/dev/null || fail "the daemon exited (see ${WORK}/daemon.log)"
    sleep 1
done
grep -q "State: no identity" "${WORK}/status.txt" || fail "unexpected status: $(cat "${WORK}/status.txt")"
lsof -p "${daemon}" > "${WORK}/daemon-files.txt" 2>/dev/null || true
grep -q "${BIN}/dotnet/shared/Microsoft.NETCore.App/.*libcoreclr.dylib" "${WORK}/daemon-files.txt" || fail "the daemon doesn't run on the bundle's runtime"

echo "== an account, through the CLI"
printf 'smoke test passphrase\nsmoke test passphrase\n' | "${BIN}/bitbook" --folder "${FOLDER}" init --name Smoke --device-name "Smoke Mac" > "${WORK}/init.txt" 2>&1 \
    || fail "bitbook init: $(cat "${WORK}/init.txt")"
"${BIN}/bitbook" --folder "${FOLDER}" status > "${WORK}/status.txt" 2>&1
grep -q "State: running" "${WORK}/status.txt" || fail "not running after init: $(cat "${WORK}/status.txt")"

echo "== the daemon runs the bundle's sidecar"
sidecar=""
for _ in $(seq 1 30); do
    for child in $(pgrep -P "${daemon}" || true); do
        [[ "$(ps -o command= -p "${child}")" == "${BIN}/bitbook-net"* ]] && sidecar="${child}"
    done
    [[ -n "${sidecar}" ]] && break
    sleep 1
done
[[ -n "${sidecar}" ]] || fail "no bitbook-net from the bundle runs under the daemon"

echo "== the bundle's own media libraries"
[[ -x "${BIN}/ffmpeg" && -x "${BIN}/ffprobe" && -f "${BIN}/libmpv.2.dylib" ]] || fail "the media libraries are missing"
python3 -c 'import ctypes, sys; ctypes.CDLL(sys.argv[1]).mpv_client_api_version()' "${BIN}/libmpv.2.dylib" || fail "the bundle's libmpv doesn't load"
if [[ -x "${BIN}/ffmpeg" ]]; then
    echo "== photos: the package's own FFmpeg"
    "${BIN}/ffmpeg" -hide_banner -loglevel error -nostdin -f lavfi -i testsrc=size=1200x900 -frames:v 1 "${WORK}/photo.png" || fail "the package's ffmpeg doesn't run"
    "${BIN}/bitbook" --folder "${FOLDER}" profile set --name Smoke --photo "${WORK}/photo.png" > "${WORK}/photo.txt" 2>&1 || fail "bitbook profile set --photo: $(cat "${WORK}/photo.txt")"
    [[ -n "$(find "${FOLDER}/feeds/main" -name '*.webp')" ]] || fail "the profile photo wasn't made"
fi

echo "== the daemon stops"
kill -TERM "${daemon}"
for _ in $(seq 1 30); do kill -0 "${daemon}" 2>/dev/null || break; sleep 1; done
! kill -0 "${daemon}" 2>/dev/null || fail "the daemon didn't stop on SIGTERM"

echo "== the desktop app starts, and starts its daemon from the bundle"
"${BIN}/BitBook.Desktop" > "${WORK}/desktop.log" 2>&1 &
desktop=$!
pids+=("${desktop}")
started=""
for _ in $(seq 1 45); do
    kill -0 "${desktop}" 2>/dev/null || fail "the desktop app exited: $(head -c 600 "${WORK}/desktop.log")"
    pgrep -f "${BIN}/bitbookd" > /dev/null && started=yes
    [[ -n "${started}" ]] && break
    sleep 1
done
[[ -n "${started}" ]] || fail "the desktop app didn't start bitbookd from the bundle"
sleep 5
kill -0 "${desktop}" 2>/dev/null || fail "the desktop app stopped: $(head -c 600 "${WORK}/desktop.log")"

echo "PASS (${WORK}, runtime directory ${RUN})"
