#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds BitBook's Linux packages (TODO 5.7) into artifacts/linux/<version>/:
#   bitbook_<version>_amd64.deb            always
#   BitBook-<version>-x86_64.AppImage      when APPIMAGE_RUNTIME names an AppImage type-2 runtime file
#
# Nothing is installed on this machine, and nothing is deleted: each version gets a new folder, and the script stops
# if it exists already. Check a package with packaging/linux/smoke-test.sh.
#
# The four programs (BitBook, bitbook, bitbookd, bitbook-net) share one folder, /usr/lib/bitbook, with a private .NET
# runtime in its dotnet/ subfolder: the programs find it next to themselves (AppHostRelativeDotNet), plugins run on it
# (the daemon's own runtime, PluginManager.Dotnet), and nothing depends on a system .NET.
#
# Environment:
#   BITBOOK_VERSION      package version (default 0.0.0~git<commit>)
#   BITBOOK_MAINTAINER   the .deb's Maintainer field (default: a placeholder until the project has an address)
#   BITBOOK_DOTNET_ROOT  where the runtime is copied from (default: the dotnet on PATH, resolved)
#   APPIMAGE_RUNTIME     the AppImage type-2 runtime file pinned in appimage-runtime.sha256 (release 20251108 of
#                        github.com/AppImage/type2-runtime); without it, no AppImage (appimagetool would download one)
#   DOTNET, RUST_BIN     as in build.sh
set -euo pipefail

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
readonly HERE="${REPO_ROOT}/packaging/linux"
readonly DOTNET="${DOTNET:-dotnet}"
readonly RUST_BIN="${RUST_BIN:-/opt/anaconda3/envs/rustvenv/bin}"
export PATH="${RUST_BIN}:${PATH}" DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

readonly VERSION="${BITBOOK_VERSION:-0.0.0~git$(git -C "${REPO_ROOT}" rev-parse --short HEAD)}"
readonly MAINTAINER="${BITBOOK_MAINTAINER:-BitBook maintainers <maintainers@bitbook.invalid>}"
readonly DOTNET_ROOT_SRC="${BITBOOK_DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v "${DOTNET}")")")}"
readonly OUT="${REPO_ROOT}/artifacts/linux/${VERSION}"
readonly STAGE="${OUT}/stage"
readonly LIB="${STAGE}/usr/lib/bitbook"

step() { printf '\n==> %s\n' "$*"; }
fail() { printf 'build-packages: %s\n' "$*" >&2; exit 1; }

[[ "$(uname -m)" == "x86_64" ]] || fail "only x86_64 packages are built here (arm64 comes with the 5.3 matrix)"
[[ ! -e "${OUT}" ]] || fail "${OUT} exists already: remove it, or set BITBOOK_VERSION to another version"
[[ -z "${APPIMAGE_RUNTIME:-}" ]] || "${REPO_ROOT}/packaging/media/fetch.sh" linux-x64      # before the long build, not after
mkdir -p "${LIB}" "${OUT}/publish"

step "Sidecar (release)"
cargo build --manifest-path "${REPO_ROOT}/native/bitbook-net/Cargo.toml" --release --locked
install -m 0755 "${REPO_ROOT}/native/bitbook-net/target/release/bitbook-net" "${LIB}/bitbook-net"

# Portable, framework-dependent publishes (no RID: the lock files stay as they are), each into its own folder, then
# merged: a file two programs both carry must be byte-identical. Only linux-x64's native files are taken.
for project in BitBook.Daemon BitBook.Cli BitBook.Desktop; do
    step "Publish ${project}"
    "${DOTNET}" publish "${REPO_ROOT}/src/${project}" -c Release --no-self-contained -nologo \
        -p:RestoreLockedMode=true -p:AppHostRelativeDotNet=dotnet -p:DebugType=none -p:DebugSymbols=false \
        -o "${OUT}/publish/${project}"
    (
        cd "${OUT}/publish/${project}"
        find . -type f ! -name '*.xml' | while read -r file; do
            case "${file}" in
                ./runtimes/linux-x64/* | ./runtimes/linux/* | ./runtimes/unix/*) ;;
                ./runtimes/*) continue ;;
            esac
            target="${LIB}/${file#./}"
            if [[ -e "${target}" ]]; then
                cmp -s "${file}" "${target}" || fail "${file#./} differs between the programs that carry it"
            else
                mkdir -p "$(dirname "${target}")"
                cp -p "${file}" "${target}"
            fi
        done
    )
done

step "Private .NET runtime from ${DOTNET_ROOT_SRC}"
runtime="$(find "${DOTNET_ROOT_SRC}/shared/Microsoft.NETCore.App" -mindepth 1 -maxdepth 1 -type d -name '10.*' -printf '%f\n' | sort -V | tail -n 1)"
[[ -n "${runtime}" ]] || fail "no .NET 10 runtime under ${DOTNET_ROOT_SRC}"
for dir in "host/fxr/${runtime}" "shared/Microsoft.NETCore.App/${runtime}" "shared/Microsoft.AspNetCore.App/${runtime}"; do
    [[ -d "${DOTNET_ROOT_SRC}/${dir}" ]] || fail "${DOTNET_ROOT_SRC}/${dir} is missing"
    mkdir -p "${LIB}/dotnet/${dir}"
    cp -rp "${DOTNET_ROOT_SRC}/${dir}/." "${LIB}/dotnet/${dir}/"
done
install -m 0755 "${DOTNET_ROOT_SRC}/dotnet" "${LIB}/dotnet/dotnet"
install -m 0644 "${DOTNET_ROOT_SRC}/LICENSE.txt" "${DOTNET_ROOT_SRC}/ThirdPartyNotices.txt" "${LIB}/dotnet/"

step "Desktop integration, service, documents"
mkdir -p "${STAGE}/usr/bin"
ln -s ../lib/bitbook/bitbook "${STAGE}/usr/bin/bitbook"
ln -s ../lib/bitbook/bitbookd "${STAGE}/usr/bin/bitbookd"
ln -s ../lib/bitbook/BitBook.Desktop "${STAGE}/usr/bin/bitbook-desktop"
install -D -m 0644 "${HERE}/bitbook.desktop" "${STAGE}/usr/share/applications/bitbook.desktop"
for size in 16 24 32 48 64 128 256 512; do
    install -D -m 0644 "${REPO_ROOT}/packaging/icons/bitbook-${size}.png" "${STAGE}/usr/share/icons/hicolor/${size}x${size}/apps/bitbook.png"
done
install -D -m 0644 "${HERE}/bitbookd.service" "${STAGE}/usr/lib/systemd/user/bitbookd.service"
install -m 0644 "${REPO_ROOT}/deploy/node/bitbook-box.service" "${STAGE}/usr/lib/systemd/user/bitbook-box.service"
doc="${STAGE}/usr/share/doc/bitbook"
install -D -m 0644 "${REPO_ROOT}/LICENSE" "${doc}/LICENSE"
install -m 0644 "${REPO_ROOT}/README.md" "${REPO_ROOT}/SECURITY.md" "${doc}/"
cp -r "${REPO_ROOT}/docs/user" "${doc}/user-guide"
"${HERE}/third-party-notices.sh" "${OUT}/publish" "${doc}/third-party"
install -m 0644 "${HERE}/deb/copyright" "${doc}/copyright"

step "Debian package"
# Libraries the native files link to, as this system's packages (dpkg-shlibdeps), plus what's opened by name: ICU
# (globalization) and OpenSSL (TLS, crypto) by .NET, X11 with ICE and SM by Avalonia.
# The runtime's LTTng tracing hook is left out: .NET loads it only where LTTng is installed, and runs without it.
shlibs="${OUT}/shlibs"
mkdir -p "${shlibs}/debian" "${STAGE}/DEBIAN"
printf 'Source: bitbook\n\nPackage: bitbook\nArchitecture: amd64\n' > "${shlibs}/debian/control"
mapfile -t elves < <(find "${LIB}" -type f \( -name '*.so' -o -name '*.so.*' -o -perm -u+x \) ! -name 'libcoreclrtraceptprovider.so' \
    -exec sh -c 'head -c 4 "$1" | grep -q "ELF" && echo "$1"' _ {} \;)
private=()
while read -r dir; do private+=("-l${dir}"); done < <(printf '%s\n' "${elves[@]}" | xargs -n 1 dirname | sort -u)
linked="$(cd "${shlibs}" && dpkg-shlibdeps -O --ignore-missing-info "${private[@]}" "${elves[@]}" 2>"${OUT}/shlibdeps.log" | sed -n 's/^shlibs:Depends=//p')" \
    || fail "dpkg-shlibdeps failed (see ${OUT}/shlibdeps.log)"
depends="${linked:+${linked}, }libicu76 | libicu74 | libicu72, libssl3t64 | libssl3, libx11-6, libice6, libsm6"
sed -e "s|@VERSION@|${VERSION}|" -e "s|@ARCH@|amd64|" -e "s|@MAINTAINER@|${MAINTAINER}|" \
    -e "s|@SIZE@|$(du -sk --exclude=DEBIAN "${STAGE}" | cut -f1)|" -e "s#@DEPENDS@#${depends}#" \
    -e "/^Homepage: @HOMEPAGE@$/d" "${HERE}/deb/control.in" > "${STAGE}/DEBIAN/control"
deb="${OUT}/bitbook_${VERSION}_amd64.deb"
dpkg-deb --root-owner-group -Zxz --build "${STAGE}" "${deb}"

if [[ -n "${APPIMAGE_RUNTIME:-}" ]]; then
    step "AppImage"
    (cd "$(dirname "${APPIMAGE_RUNTIME}")" && sha256sum --quiet -c <(sed "s|runtime-x86_64|$(basename "${APPIMAGE_RUNTIME}")|" "${HERE}/appimage-runtime.sha256")) \
        || fail "${APPIMAGE_RUNTIME} isn't the pinned runtime (appimage-runtime.sha256)"
    appdir="${OUT}/BitBook.AppDir"
    mkdir -p "${appdir}"
    cp -rp "${STAGE}/usr" "${appdir}/usr"
    # An AppImage can't ask for packages, so it brings its own libmpv and FFmpeg. The .deb recommends the distribution's
    # instead, which get their security updates with the system.
    "${REPO_ROOT}/packaging/media/add.sh" linux-x64 "${appdir}/usr/lib/bitbook" "${appdir}/usr/share/doc/bitbook/third-party"
    install -m 0755 "${HERE}/AppRun" "${appdir}/AppRun"
    install -m 0644 "${HERE}/bitbook.desktop" "${appdir}/"
    install -m 0644 "${REPO_ROOT}/packaging/icons/bitbook-256.png" "${appdir}/bitbook.png"
    ln -s bitbook.png "${appdir}/.DirIcon"
    ARCH=x86_64 appimagetool --no-appstream --runtime-file "${APPIMAGE_RUNTIME}" "${appdir}" "${OUT}/BitBook-${VERSION//\~/-}-x86_64.AppImage"
else
    step "AppImage skipped: set APPIMAGE_RUNTIME to an AppImage type-2 runtime file"
fi

step "Done: ${OUT}"
ls -lh "${OUT}"/*.deb "${OUT}"/*.AppImage 2>/dev/null || true
