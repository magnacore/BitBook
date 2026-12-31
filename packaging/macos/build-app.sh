#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds BitBook.app for macOS on Apple Silicon (TODO 5.7d), a test build: unsigned except for the ad-hoc signature
# Apple Silicon requires, so macOS asks the user to allow it once (System Settings → Privacy & Security → Open Anyway).
# Runs on a Mac (CI's macOS job); nothing is installed.
#
#   artifacts/macos/<version>/BitBook.app
#   artifacts/macos/<version>/BitBook-<version>-macOS-arm64.dmg     (the app, and a link to Applications to drag it to)
#
# The layout follows the Linux package: the four programs (BitBook, bitbook, bitbookd, bitbook-net) in one folder,
# Contents/MacOS, with a private .NET runtime in its dotnet/ subfolder (AppHostRelativeDotNet), so nothing depends on a
# system .NET, plugins run on the daemon's own runtime, and the app finds bitbookd next to itself and starts it.
#
# Environment: BITBOOK_VERSION (default 0.0.0~git<commit>), BITBOOK_DOTNET_ROOT (default: the dotnet on PATH), DOTNET.
set -euo pipefail

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
readonly HERE="${REPO_ROOT}/packaging/macos"
readonly DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

readonly VERSION="${BITBOOK_VERSION:-0.0.0~git$(git -C "${REPO_ROOT}" rev-parse --short HEAD)}"
readonly DOTNET_ROOT_SRC="${BITBOOK_DOTNET_ROOT:-$(cd "$(dirname "$(readlink -f "$(command -v "${DOTNET}")")")" && pwd)}"
readonly OUT="${REPO_ROOT}/artifacts/macos/${VERSION}"
readonly APP="${OUT}/BitBook.app"
readonly MACOS="${APP}/Contents/MacOS"
readonly RID="osx-arm64"
readonly CARGO_TARGET="aarch64-apple-darwin"

step() { printf '\n==> %s\n' "$*"; }
fail() { printf 'build-app: %s\n' "$*" >&2; exit 1; }

[[ "$(uname -s)" == "Darwin" ]] || fail "build the macOS app on a Mac (CI's macOS job does)"
[[ "$(uname -m)" == "arm64" ]] || fail "this builds for Apple Silicon (arm64)"
[[ ! -e "${OUT}" ]] || fail "${OUT} exists already"
mkdir -p "${MACOS}" "${APP}/Contents/Resources" "${OUT}/publish"

step "Sidecar (release, ${CARGO_TARGET})"
cargo build --manifest-path "${REPO_ROOT}/native/bitbook-net/Cargo.toml" --release --locked --target "${CARGO_TARGET}"
cp "${REPO_ROOT}/native/bitbook-net/target/${CARGO_TARGET}/release/bitbook-net" "${MACOS}/bitbook-net"
chmod 0755 "${MACOS}/bitbook-net"

# Portable, framework-dependent publishes (no RID: the lock files stay as they are), merged as on Linux: a file two
# programs carry must be byte-identical, and only this Mac's native files are taken.
for project in BitBook.Daemon BitBook.Cli BitBook.Desktop; do
    step "Publish ${project}"
    "${DOTNET}" publish "${REPO_ROOT}/src/${project}" -c Release --no-self-contained -nologo \
        -p:RestoreLockedMode=true -p:AppHostRelativeDotNet=dotnet -p:DebugType=none -p:DebugSymbols=false \
        -o "${OUT}/publish/${project}"
    (
        cd "${OUT}/publish/${project}"
        find . -type f ! -name '*.xml' | while read -r file; do
            case "${file}" in
                ./runtimes/${RID}/* | ./runtimes/osx/* | ./runtimes/unix/*) ;;
                ./runtimes/*) continue ;;
            esac
            target="${MACOS}/${file#./}"
            if [[ -e "${target}" ]]; then
                cmp -s "${file}" "${target}" || fail "${file#./} differs between the programs that carry it"
            else
                mkdir -p "$(dirname "${target}")"
                cp -p "${file}" "${target}"
            fi
        done
    )
done
[[ -x "${MACOS}/BitBook.Desktop" && -x "${MACOS}/bitbookd" && -x "${MACOS}/bitbook" ]] || fail "a program's launcher is missing"

step "Private .NET runtime from ${DOTNET_ROOT_SRC}"
runtime="$(find "${DOTNET_ROOT_SRC}/shared/Microsoft.NETCore.App" -mindepth 1 -maxdepth 1 -type d -name '10.*' -exec basename {} \; | sort -t. -k1,1n -k2,2n -k3,3n | tail -n 1)"
[[ -n "${runtime}" ]] || fail "no .NET 10 runtime under ${DOTNET_ROOT_SRC}"
for dir in "host/fxr/${runtime}" "shared/Microsoft.NETCore.App/${runtime}" "shared/Microsoft.AspNetCore.App/${runtime}"; do
    [[ -d "${DOTNET_ROOT_SRC}/${dir}" ]] || fail "${DOTNET_ROOT_SRC}/${dir} is missing"
    mkdir -p "${MACOS}/dotnet/${dir}"
    cp -Rp "${DOTNET_ROOT_SRC}/${dir}/." "${MACOS}/dotnet/${dir}/"
done
cp -p "${DOTNET_ROOT_SRC}/dotnet" "${MACOS}/dotnet/dotnet"
cp -p "${DOTNET_ROOT_SRC}/LICENSE.txt" "${DOTNET_ROOT_SRC}/ThirdPartyNotices.txt" "${MACOS}/dotnet/"

step "Bundle: Info.plist, documents, licenses"
sed -e "s|@VERSION@|${VERSION}|g" -e "s|@SHORT_VERSION@|${VERSION%%~*}|g" "${HERE}/Info.plist.in" > "${APP}/Contents/Info.plist"
cp "${REPO_ROOT}/packaging/icons/bitbook.icns" "${APP}/Contents/Resources/bitbook.icns"
plutil -lint "${APP}/Contents/Info.plist" > /dev/null || fail "Info.plist isn't valid"
doc="${APP}/Contents/Resources/doc"
mkdir -p "${doc}"
cp "${REPO_ROOT}/LICENSE" "${REPO_ROOT}/README.md" "${REPO_ROOT}/SECURITY.md" "${doc}/"
cp -R "${REPO_ROOT}/docs/user" "${doc}/user-guide"
CARGO_PLATFORM="${CARGO_TARGET}" "${REPO_ROOT}/packaging/linux/third-party-notices.sh" "${OUT}/publish" "${doc}/third-party"

step "Media libraries"
"${REPO_ROOT}/packaging/media/add.sh" osx-arm64 "${MACOS}" "${doc}/third-party"

# Apple Silicon runs only signed code: every program and library carries a signature. Most already do (Microsoft's
# runtime and app hosts, the vendors' native libraries, and the linker's ad-hoc one on the sidecar); any without one
# gets an ad-hoc signature (no identity, no notarization). The bundle itself isn't sealed: codesign takes the runtime's
# folder Microsoft.NETCore.App for a nested app (macOS ignores case) and refuses it. A real signature, and sealing the
# bundle, need an Apple Developer account (TODO 5.8); until then macOS asks the user to allow the app once.
# Each file is checked and signed as a copy outside the bundle: inside it, codesign takes the bundle's main program
# (BitBook.Desktop) for the whole bundle, and refuses it because of the unsigned .dll files beside it.
step "Signatures"
readonly SIGNING="${OUT}/signing"
mkdir -p "${SIGNING}"
signed=0
while read -r file; do
    copy="${SIGNING}/$(basename "${file}")"
    cp -p "${file}" "${copy}"
    if ! codesign --verify "${copy}" 2> /dev/null; then
        codesign --force --sign - --timestamp=none "${copy}"
        codesign --verify "${copy}" || fail "${file#"${APP}/"} can't be signed"
        cp -p "${copy}" "${file}"
        signed=$((signed + 1))
    fi
done < <(find "${MACOS}" -type f -exec sh -c 'file -b "$1" | grep -q "Mach-O" && echo "$1"' _ {} \;)
printf '  %s files ad-hoc signed here; every program and library verifies\n' "${signed}"

# What the user opens: the app beside a link to Applications, to drag it there. Compressed and read-only, made with
# macOS's own hdiutil.
step "Disk image"
readonly DMG="${OUT}/BitBook-${VERSION//\~/-}-macOS-arm64.dmg"
mkdir -p "${OUT}/image"
ditto "${APP}" "${OUT}/image/BitBook.app"
ln -s /Applications "${OUT}/image/Applications"
# hdiutil now and then finds its own new volume busy on GitHub's machines: once more, then it's an error.
for attempt in 1 2 3; do
    hdiutil create -volname BitBook -srcfolder "${OUT}/image" -fs HFS+ -format UDZO -ov "${DMG}" && break
    [[ "${attempt}" != 3 ]] || fail "hdiutil made no disk image"
    sleep 5
done
hdiutil verify "${DMG}"
step "Done: ${DMG}"
ls -lh "${DMG}"
