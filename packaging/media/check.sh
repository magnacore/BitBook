#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Checks a set of media libraries that build.sh made (TODO 4.6b): complete, needing nothing beyond what every supported
# system has, with nothing in them that reaches the network, and working (where this machine can run them; the Windows
# set runs in packaging/windows/smoke-test.ps1).
#
# Usage: packaging/media/check.sh <linux-x64|win-x64|osx-arm64> <folder>
set -euo pipefail

fail() { printf 'media check: FAIL: %s\n' "$*" >&2; exit 1; }
step() { printf '== %s\n' "$*"; }
[[ $# -eq 2 && -d "$2" ]] || fail "usage: check.sh <linux-x64|win-x64|osx-arm64> <folder>"
readonly TARGET="$1"
readonly FOLDER="$(cd "$2" && pwd)"

step "Complete"
case "${TARGET}" in
    linux-x64) expected=(ffmpeg ffprobe libmpv.so.2 'libavcodec.so.*' 'libavdevice.so.*' 'libavfilter.so.*' 'libavformat.so.*' 'libavutil.so.*' 'libswresample.so.*' 'libswscale.so.*' libva.so.2 libva-drm.so.2) ;;
    win-x64) expected=(ffmpeg.exe ffprobe.exe libmpv-2.dll 'avcodec-*.dll' 'avdevice-*.dll' 'avfilter-*.dll' 'avformat-*.dll' 'avutil-*.dll' 'swresample-*.dll' 'swscale-*.dll') ;;
    osx-arm64) expected=(ffmpeg ffprobe libmpv.2.dylib 'libavcodec.*.dylib' 'libavdevice.*.dylib' 'libavfilter.*.dylib' 'libavformat.*.dylib' 'libavutil.*.dylib' 'libswresample.*.dylib' 'libswscale.*.dylib') ;;
    *) fail "unknown target ${TARGET}" ;;
esac
for pattern in "${expected[@]}"; do
    [[ "$(find "${FOLDER}" -maxdepth 1 -type f -name "${pattern}" | wc -l)" -eq 1 ]] || fail "not exactly one ${pattern}"
done
[[ "$(find "${FOLDER}" -maxdepth 1 -type f | wc -l)" -eq "${#expected[@]}" ]] || fail "unexpected files: $(ls "${FOLDER}")"
[[ -s "${FOLDER}/licenses/SOURCES.txt" ]] || fail "no licenses/SOURCES.txt"

step "Needs only its own files and what the system has"
find "${FOLDER}" -maxdepth 1 -type f | while read -r file; do
    name="$(basename "${file}")"
    case "${TARGET}" in
        linux-x64)
            objdump -p "${file}" | awk '$1 == "NEEDED" { print $2 }' | while read -r needed; do
                case "${needed}" in
                    libc.so.6 | libm.so.6 | libpthread.so.0 | libdl.so.2 | librt.so.1 | ld-linux-x86-64.so.2 | libgcc_s.so.1 | libstdc++.so.6) ;;
                    libfontconfig.so.1 | libEGL.so.1 | libasound.so.2 | libpulse.so.0) ;;      # any Linux desktop
                    *) [[ -f "${FOLDER}/${needed}" ]] || fail "${name} needs ${needed}" ;;
                esac
            done
            newest="$(objdump -T "${file}" | grep -oE 'GLIBC_[0-9.]+' | sort -uV | tail -n 1)"
            [[ "$(printf '%s\nGLIBC_2.35\n' "${newest}" | sort -V | tail -n 1)" == "GLIBC_2.35" ]] || fail "${name} needs ${newest}, newer than Ubuntu 22.04's"
            ;;
        win-x64)
            x86_64-w64-mingw32-objdump -p "${file}" | awk '$1 == "DLL" && $2 == "Name:" { print tolower($3) }' | while read -r needed; do
                case "${needed}" in
                    libgcc* | libstdc++* | libwinpthread* | libssp* | vcruntime* | msvcp*) fail "${name} needs ${needed}" ;;
                    av*-*.dll | sw*-*.dll) [[ -f "${FOLDER}/${needed}" || "${needed}" == avrt.dll || "${needed}" == avicap32.dll ]] || fail "${name} needs ${needed}" ;;
                esac
            done
            ;;
        osx-arm64)
            otool -L "${file}" | awk 'NR > 1 { print $1 }' | while read -r needed; do
                case "${needed}" in
                    /usr/lib/* | /System/Library/*) ;;
                    @loader_path/*) [[ -f "${FOLDER}/${needed#@loader_path/}" ]] || fail "${name} needs ${needed}" ;;
                    *) fail "${name} needs ${needed}" ;;
                esac
            done
            minimum="$(otool -l "${file}" | awk '$1 == "minos" { print $2; exit }')"
            [[ "${minimum%%.*}" -le 12 ]] || fail "${name} needs macOS ${minimum}"
            codesign --verify --strict "${file}" || fail "${name}: its signature is broken"
            ;;
    esac
done

if [[ "${TARGET}" == "win-x64" ]]; then
    step "PASS (it runs on Windows only: packaging/windows/smoke-test.ps1)"
    exit 0
fi

step "Nothing that reaches the network"
"${FOLDER}/ffmpeg" -hide_banner -protocols > "${FOLDER}/.check" 2>&1
protocols="$(sed -n '/:$/d; s/^ *//p' "${FOLDER}/.check" | sort -u | tr '\n' ' ')"
rm -f "${FOLDER}/.check"
[[ "${protocols% }" == "file pipe" ]] || fail "protocols: ${protocols}"
! "${FOLDER}/ffmpeg" -hide_banner -demuxers 2> /dev/null | grep -wE 'hls|dash|concat|rtsp|sdp' || fail "a demuxer that opens other addresses"

step "FFmpeg makes what BitBook needs"
work="$(mktemp -d)"
trap 'rm -rf -- "${work}"' EXIT
run() { "${FOLDER}/$1" -hide_banner -loglevel error "${@:2}"; }
run ffmpeg -nostdin -f lavfi -i testsrc=size=4000x3000 -frames:v 1 "${work}/photo.jpg"
run ffmpeg -nostdin -f lavfi -i testsrc=size=2560x1440:rate=25 -f lavfi -i sine=frequency=440 -t 1 -pix_fmt yuv420p "${work}/wide.mov"
for source in photo.jpg wide.mov; do
    run ffmpeg -nostdin -protocol_whitelist file -i "${work}/${source}" -frames:v 1 \
        -vf "scale='min(512,iw)':'min(512,ih)':force_original_aspect_ratio=decrease" -c:v libwebp -quality 75 -f webp "${work}/${source}.webp"
    [[ "$(head -c 12 "${work}/${source}.webp" | tail -c 4)" == "WEBP" ]] || fail "no thumbnail of ${source}"
done
run ffmpeg -nostdin -i "${work}/wide.mov" -vf scale=1920:1080 -c:v libx264 -preset medium -crf 23 -pix_fmt yuv420p -c:a aac -b:a 160k -movflags +faststart -f mp4 "${work}/copy.mp4"
size="$("${FOLDER}/ffprobe" -v error -select_streams v:0 -show_entries stream=width,height -of csv=p=0:s=x "${work}/copy.mp4")"
[[ "${size}" == "1920x1080" ]] || fail "the 1080p copy is ${size}"
run ffmpeg -nostdin -i "${work}/copy.mp4" -an -vf "fps=5,scale=640:480:force_original_aspect_ratio=decrease,pad=640:480:(ow-iw)/2:(oh-ih)/2" -pix_fmt gray -f rawvideo "${work}/frames"
[[ "$(wc -c < "${work}/frames")" -eq $((640 * 480 * 5)) ]] || fail "the webcam frames have the wrong size"

step "libmpv loads"
library="$(find "${FOLDER}" -maxdepth 1 -name 'libmpv.*')"
version="$(python3 -c 'import ctypes, sys
library = ctypes.CDLL(sys.argv[1])
library.mpv_client_api_version.restype = ctypes.c_ulong
print(library.mpv_client_api_version() >> 16)' "${library}")"
[[ "${version}" == "2" ]] || fail "libmpv speaks client API ${version}, not 2"
step "PASS"
