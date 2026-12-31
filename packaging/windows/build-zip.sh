#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds BitBook for Windows (64-bit Intel or AMD) as a zip to unpack and run (TODO 5.7d), a test build: unsigned, so
# Windows asks once whether to run it. Runs on Windows in Git Bash (CI's Windows job); nothing is installed.
#
#   artifacts/windows/<version>/BitBook-<version>-Windows-x64.zip, holding one folder of the same name:
#     BitBook.cmd           starts it (and says so if Microsoft's C++ runtime is missing)
#     READ ME FIRST.txt
#     app/                  the four programs in one folder, with a private .NET runtime in app/dotnet/
#     doc/                  the user guide, and the licenses of everything bundled
#
# The layout of app/ follows the Linux and macOS packages (AppHostRelativeDotNet): nothing depends on a system .NET,
# plugins run on the daemon's own runtime, and the app finds bitbookd.exe next to itself and starts it.
#
# Microsoft's C++ runtime (VCRUNTIME140.dll) isn't bundled: the GPL's exception for system libraries ends where they're
# shipped with the program. The sidecar is linked without it; libsodium's official build is the one part that needs it.
#
# Environment: BITBOOK_VERSION (default 0.0.0~git<commit>), BITBOOK_DOTNET_ROOT (default: the dotnet on PATH), DOTNET.
set -euo pipefail

step() { printf '\n==> %s\n' "$*"; }
fail() { printf 'build-zip: %s\n' "$*" >&2; exit 1; }
case "$(uname -s)" in MINGW* | MSYS*) ;; *) fail "build the Windows zip on Windows, in Git Bash (CI's Windows job does)" ;; esac

# D:/… rather than /d/…: both Git Bash and Windows programs take it.
readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd -W)"
readonly HERE="${REPO_ROOT}/packaging/windows"
readonly DOTNET="${DOTNET:-dotnet}"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

readonly VERSION="${BITBOOK_VERSION:-0.0.0~git$(git -C "${REPO_ROOT}" rev-parse --short HEAD)}"
readonly DOTNET_ROOT_SRC="${BITBOOK_DOTNET_ROOT:-$(dirname "$(command -v "${DOTNET}")")}"
readonly OUT="${REPO_ROOT}/artifacts/windows/${VERSION}"
readonly NAME="BitBook-${VERSION//\~/-}-Windows-x64"
readonly ROOT="${OUT}/${NAME}"
readonly APP="${ROOT}/app"
readonly RID="win-x64"
readonly CARGO_TARGET="x86_64-pc-windows-msvc"

[[ ! -e "${OUT}" ]] || fail "${OUT} exists already"
mkdir -p "${APP}" "${ROOT}/doc" "${OUT}/publish"

step "Sidecar (release, ${CARGO_TARGET}, the C++ runtime linked in)"
RUSTFLAGS="-C target-feature=+crt-static" \
    cargo build --manifest-path "${REPO_ROOT}/native/bitbook-net/Cargo.toml" --release --locked --target "${CARGO_TARGET}"
cp "${REPO_ROOT}/native/bitbook-net/target/${CARGO_TARGET}/release/bitbook-net.exe" "${APP}/bitbook-net.exe"

# Portable, framework-dependent publishes (no RID: the lock files stay as they are), merged as on Linux: a file two
# programs carry must be byte-identical, and only Windows's native files are taken.
for project in BitBook.Daemon BitBook.Cli BitBook.Desktop; do
    step "Publish ${project}"
    "${DOTNET}" publish "${REPO_ROOT}/src/${project}" -c Release --no-self-contained -nologo \
        -p:RestoreLockedMode=true -p:AppHostRelativeDotNet=dotnet -p:DebugType=none -p:DebugSymbols=false \
        -o "${OUT}/publish/${project}"
    (
        cd "${OUT}/publish/${project}"
        find . -type f ! -name '*.xml' | while read -r file; do
            case "${file}" in
                ./runtimes/${RID}/* | ./runtimes/win/*) ;;
                ./runtimes/*) continue ;;
            esac
            target="${APP}/${file#./}"
            if [[ -e "${target}" ]]; then
                cmp -s "${file}" "${target}" || fail "${file#./} differs between the programs that carry it"
            else
                mkdir -p "$(dirname "${target}")"
                cp -p "${file}" "${target}"
            fi
        done
    )
done
for program in BitBook.Desktop bitbookd bitbook bitbook-net; do
    [[ -f "${APP}/${program}.exe" ]] || fail "${program}.exe is missing"
done

step "Private .NET runtime from ${DOTNET_ROOT_SRC}"
runtime="$(find "${DOTNET_ROOT_SRC}/shared/Microsoft.NETCore.App" -mindepth 1 -maxdepth 1 -type d -name '10.*' -exec basename {} \; | sort -t. -k1,1n -k2,2n -k3,3n | tail -n 1)"
[[ -n "${runtime}" ]] || fail "no .NET 10 runtime under ${DOTNET_ROOT_SRC}"
for dir in "host/fxr/${runtime}" "shared/Microsoft.NETCore.App/${runtime}" "shared/Microsoft.AspNetCore.App/${runtime}"; do
    [[ -d "${DOTNET_ROOT_SRC}/${dir}" ]] || fail "${DOTNET_ROOT_SRC}/${dir} is missing"
    mkdir -p "${APP}/dotnet/${dir}"
    cp -Rp "${DOTNET_ROOT_SRC}/${dir}/." "${APP}/dotnet/${dir}/"
done
cp -p "${DOTNET_ROOT_SRC}/dotnet.exe" "${APP}/dotnet/dotnet.exe"
cp -p "${DOTNET_ROOT_SRC}/LICENSE.txt" "${DOTNET_ROOT_SRC}/ThirdPartyNotices.txt" "${APP}/dotnet/"

# A library's imports name the DLLs it needs, in plain ASCII. The runner has Microsoft's C++ runtime installed, so only
# this check, not the smoke test, notices a second part that would fail on a computer without it.
step "Who needs Microsoft's C++ runtime"
needy="$(cd "${APP}" && find . -type f \( -name '*.dll' -o -name '*.exe' \) -exec grep -liaE 'vcruntime140(_1)?\.dll|msvcp140\.dll' {} + | sort || true)"
printf '%s\n' "${needy:-(nothing)}"
while read -r file; do
    case "${file}" in
        "" | */libsodium.dll) ;;
        *) fail "${file} needs Microsoft's C++ runtime, which only libsodium.dll is known to (BitBook.cmd, the guide)" ;;
    esac
done <<< "${needy}"

step "Start file, documents, licenses"
for file in BitBook.cmd "READ ME FIRST.txt"; do
    # Windows line endings, once: git already checks a .cmd out with them.
    sed -e 's/\r$//' -e "s|@VERSION@|${VERSION}|g" -e 's/$/\r/' "${HERE}/${file}" > "${ROOT}/${file}"
done
cp "${REPO_ROOT}/LICENSE" "${REPO_ROOT}/README.md" "${REPO_ROOT}/SECURITY.md" "${ROOT}/doc/"
cp -R "${REPO_ROOT}/docs/user" "${ROOT}/doc/user-guide"
# The runner's Python is called python, not python3.
mkdir -p "${OUT}/tools"
printf '#!/usr/bin/env bash\nexec python "$@"\n' > "${OUT}/tools/python3"
chmod +x "${OUT}/tools/python3"
PATH="$(cygpath -u "${OUT}/tools"):${PATH}" CARGO_PLATFORM="${CARGO_TARGET}" \
    "${REPO_ROOT}/packaging/linux/third-party-notices.sh" "${OUT}/publish" "${ROOT}/doc/third-party"

step "Media libraries"
"${REPO_ROOT}/packaging/media/add.sh" win-x64 "${APP}" "${ROOT}/doc/third-party"

step "Zip"
readonly ZIP="${OUT}/${NAME}.zip"
# (Under names of their own: bash refuses to pass on a readonly variable under its own name.)
ZIP_FROM="${ROOT}" ZIP_TO="${ZIP}" pwsh -NoProfile -Command \
    '$ErrorActionPreference = "Stop"; [IO.Compression.ZipFile]::CreateFromDirectory($env:ZIP_FROM, $env:ZIP_TO, [IO.Compression.CompressionLevel]::Optimal, $true)'
[[ -f "${ZIP}" ]] || fail "no zip was made"
step "Done: ${ZIP}"
ls -lh "${ZIP}"
