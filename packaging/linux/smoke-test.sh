#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks a built .deb or AppImage without installing it (TODO 5.7). It unpacks the package into a new folder (an
# AppImage with its own --appimage-extract, and it also runs the AppImage itself, its runtime unpacking into the same
# folder, to check AppRun hands `bitbook` on) and runs what it carries from there, with HOME, the runtime directory and the BitBook folder inside that folder, and nothing that
# leaves the machine (no DHT, mDNS or relays in the folder's settings):
#   - the CLI runs, the desktop app loads (as far as asking for a display, which this check doesn't open), and the
#     daemon starts on the package's own .NET runtime, not the system's;
#   - the daemon starts the package's sidecar;
#   - an account is created through the CLI, and the daemon runs it;
#   - the private runtime can run plugins (its dotnet host lists both runtimes);
#   - an AppImage brings FFmpeg, which makes a profile photo, and a libmpv that loads (the .deb uses the system's).
# Nothing is deleted: the folder stays for a look (remove it yourself).
#
# Usage: smoke-test.sh <package.deb or .AppImage> [<new work folder>]
set -euo pipefail

fail() { printf 'smoke-test: FAIL: %s\n' "$*" >&2; exit 1; }
[[ $# -ge 1 && -f "$1" ]] || fail "usage: smoke-test.sh <package.deb or .AppImage> [<new work folder>]"
readonly PACKAGE="$(readlink -f "$1")"
readonly WORK="${2:-$(dirname "${PACKAGE}")/smoke-$(date +%Y%m%d-%H%M%S)}"
[[ ! -e "${WORK}" ]] || fail "${WORK} exists already"

# The runtime directory holds the daemon's socket, whose path must stay under 108 bytes: a short folder in the repository.
readonly RUN="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)/artifacts/.run/$(head -c 3 /dev/urandom | od -An -tx1 | tr -d ' \n')"
[[ ! -e "${RUN}" ]] || fail "${RUN} exists already"
mkdir -p "${WORK}/root" "${WORK}/home" "${RUN}"
chmod 0700 "${RUN}"
case "${PACKAGE}" in
    *.deb) dpkg-deb -x "${PACKAGE}" "${WORK}/root" ;;
    *.AppImage)
        (cd "${WORK}" && "${PACKAGE}" --appimage-extract > /dev/null) || fail "--appimage-extract"
        rmdir "${WORK}/root" && mv "${WORK}/squashfs-root" "${WORK}/root"
        ;;
    *) fail "not a .deb or .AppImage: ${PACKAGE}" ;;
esac
readonly BIN="${WORK}/root/usr/bin"
readonly LIB="${WORK}/root/usr/lib/bitbook"
readonly FOLDER="${WORK}/home/BitBook"
export HOME="${WORK}/home" XDG_RUNTIME_DIR="${RUN}" XDG_DATA_HOME="${WORK}/home/.local/share" XDG_CONFIG_HOME="${WORK}/home/.config"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
unset DOTNET_ROOT DOTNET_HOST_PATH

# Nothing leaves the machine: no DHT, no mDNS, no relays.
mkdir -p "${FOLDER}"
printf '[network]\nrelays = []\ndht = false\ndht_publish = false\ndht_public_bootstrap = false\nmdns = "off"\n' > "${FOLDER}/bitbook.toml"

echo "== the CLI runs"
"${BIN}/bitbook" --help > "${WORK}/help.txt" || fail "bitbook --help"
grep -q "invite" "${WORK}/help.txt" || fail "bitbook --help doesn't list its commands"

if [[ "${PACKAGE}" == *.AppImage ]]; then
    echo "== the AppImage hands bitbook on (AppRun)"
    mkdir -p "${WORK}/tmp"
    APPIMAGE_EXTRACT_AND_RUN=1 TMPDIR="${WORK}/tmp" "${PACKAGE}" bitbook --help > "${WORK}/apprun.txt" 2>&1 || fail "BitBook.AppImage bitbook --help: $(head -c 400 "${WORK}/apprun.txt")"
    grep -q "invite" "${WORK}/apprun.txt" || fail "BitBook.AppImage bitbook --help doesn't list its commands"
fi

if [[ "${PACKAGE}" == *.AppImage ]]; then
    echo "== the media libraries"
    [[ -x "${LIB}/ffmpeg" && -x "${LIB}/ffprobe" && -f "${LIB}/libmpv.so.2" ]] || fail "the AppImage lacks its media libraries"
    python3 -c 'import ctypes, sys; ctypes.CDLL(sys.argv[1]).mpv_client_api_version()' "${LIB}/libmpv.so.2" || fail "the AppImage's libmpv doesn't load"
fi

echo "== the private runtime"
"${LIB}/dotnet/dotnet" --list-runtimes > "${WORK}/runtimes.txt" || fail "the bundled dotnet host doesn't run"
grep -q "^Microsoft.NETCore.App 10\..* \[${LIB}/dotnet/shared/Microsoft.NETCore.App\]" "${WORK}/runtimes.txt" || fail "the bundled host doesn't find its own runtime"
grep -q "^Microsoft.AspNetCore.App 10\." "${WORK}/runtimes.txt" || fail "the bundled host doesn't find ASP.NET Core"

echo "== the desktop app loads (no display here: it must get as far as asking X11 for one)"
bash -c 'env -u DISPLAY -u WAYLAND_DISPLAY timeout 60 "$1" > "$2" 2>&1' _ "${BIN}/bitbook-desktop" "${WORK}/desktop.txt" 2>/dev/null || true
grep -q "XOpenDisplay failed" "${WORK}/desktop.txt" || fail "the desktop app stopped before Avalonia's X11 setup: $(head -c 400 "${WORK}/desktop.txt")"

echo "== the daemon starts"
"${BIN}/bitbookd" --folder "${FOLDER}" > "${WORK}/daemon.log" 2>&1 &
daemon=$!
trap 'kill "${daemon}" 2>/dev/null || true' EXIT
for _ in $(seq 1 60); do
    "${BIN}/bitbook" --folder "${FOLDER}" status > "${WORK}/status.txt" 2>&1 && break
    kill -0 "${daemon}" 2>/dev/null || fail "the daemon exited (see ${WORK}/daemon.log)"
    sleep 1
done
grep -q "State: no identity" "${WORK}/status.txt" || fail "unexpected status: $(cat "${WORK}/status.txt")"
grep -q "${LIB}/dotnet/shared/Microsoft.NETCore.App/" "/proc/${daemon}/maps" || fail "the daemon doesn't run on the package's runtime"
! grep -q "/usr/share/dotnet/shared/" "/proc/${daemon}/maps" || fail "the daemon loaded the system's .NET"

echo "== an account, through the CLI"
printf 'smoke test passphrase\nsmoke test passphrase\n' | "${BIN}/bitbook" --folder "${FOLDER}" init --name Smoke --device-name "Smoke box" > "${WORK}/init.txt" 2>&1 \
    || fail "bitbook init: $(cat "${WORK}/init.txt")"
"${BIN}/bitbook" --folder "${FOLDER}" status > "${WORK}/status.txt" 2>&1
grep -q "State: running" "${WORK}/status.txt" || fail "not running after init: $(cat "${WORK}/status.txt")"

echo "== the daemon runs the package's sidecar"
sidecar=""
for _ in $(seq 1 30); do
    for child in $(pgrep -P "${daemon}" || true); do
        [[ "$(readlink -f "/proc/${child}/exe")" == "${LIB}/bitbook-net" ]] && sidecar="${child}"
    done
    [[ -n "${sidecar}" ]] && break
    sleep 1
done
[[ -n "${sidecar}" ]] || fail "no bitbook-net from the package runs under the daemon"

if [[ -x "${LIB}/ffmpeg" ]]; then
    echo "== photos: the package's own FFmpeg"
    "${LIB}/ffmpeg" -hide_banner -loglevel error -nostdin -f lavfi -i testsrc=size=1200x900 -frames:v 1 "${WORK}/photo.png" || fail "the package's ffmpeg doesn't run"
    "${BIN}/bitbook" --folder "${FOLDER}" profile set --name Smoke --photo "${WORK}/photo.png" > "${WORK}/photo.txt" 2>&1 || fail "bitbook profile set --photo: $(cat "${WORK}/photo.txt")"
    [[ -n "$(find "${FOLDER}/feeds/main" -name '*.webp')" ]] || fail "the profile photo wasn't made"
fi

echo "== the daemon stops"
kill -TERM "${daemon}"
for _ in $(seq 1 30); do kill -0 "${daemon}" 2>/dev/null || break; sleep 1; done
! kill -0 "${daemon}" 2>/dev/null || fail "the daemon didn't stop on SIGTERM"
trap - EXIT

echo "PASS (${WORK}, runtime directory ${RUN})"
