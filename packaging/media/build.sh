#!/usr/bin/env bash
# SPDX-License-Identifier: GPL-3.0-or-later
#
# Builds the media libraries BitBook ships (ADR-0012, TODO 4.6b and 5.7) from the pinned sources in sources.txt:
#   libmpv            plays audio and video inside the app (BitBook.Media.Mpv, which looks for it beside the app)
#   ffmpeg, ffprobe   thumbnails, 1080p copies, profile photos (the daemon) and webcam QR codes (the desktop app)
# with one shared FFmpeg behind both, and everything else inside them.
#
# They read files that friends send, so they carry little: no network, no playlists or streaming, no scripts, only the
# formats that phones, cameras and browsers make (the lists below). mpv's own Windows library (offered since 0.42) has
# all of that and is 160 MB.
#
# Usage: packaging/media/build.sh <linux-x64|win-x64|osx-arm64> [<work folder>]
#        packaging/media/build.sh --id      prints what identifies this build: a hash of the script, sources and tools
# Output: artifacts/media/<target>/: the files that go beside BitBook's programs, and licenses/ with the sources' list.
#         The folder must be new; the work folder (default artifacts/media/work-<target>) keeps sources and logs.
# Runs on GitHub (.github/workflows/media.yml), which has the tools the development machine lacks:
#   linux-x64   Ubuntu 22.04, so that the result runs on every Linux BitBook supports (glibc 2.35)
#   win-x64     Ubuntu 24.04 with mingw-w64 (cross-compiled, as mpv's own builds are)
#   osx-arm64   macOS 15, for macOS 12 and later
set -euo pipefail

fail() { printf 'media: %s\n' "$*" >&2; exit 1; }
step() { printf '\n==> %s\n' "$*"; }

readonly REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
readonly HERE="${REPO_ROOT}/packaging/media"
# (Without carriage returns, which a checkout on Windows may add; macOS has shasum instead of sha256sum.)
sha256() { if command -v sha256sum > /dev/null; then sha256sum; else shasum -a 256; fi; }
readonly ID="$(cat "${HERE}/build.sh" "${HERE}/sources.txt" "${HERE}/requirements.txt" | tr -d '\r' | sha256 | cut -c1-16)"
if [[ "${1:-}" == "--id" ]]; then
    echo "${ID}"
    exit 0
fi
readonly TARGET="${1:-}"
case "${TARGET}" in linux-x64 | win-x64 | osx-arm64) ;; *) fail "usage: build.sh <linux-x64|win-x64|osx-arm64> [<work folder>]" ;; esac
readonly OUT="${REPO_ROOT}/artifacts/media/${TARGET}"
readonly WORK="${2:-${REPO_ROOT}/artifacts/media/work-${TARGET}}"
readonly PREFIX="${WORK}/prefix"
[[ ! -e "${OUT}" ]] || fail "${OUT} exists already"
[[ ! -e "${PREFIX}" ]] || fail "${PREFIX} exists already"
mkdir -p "${OUT}/licenses" "${WORK}/src" "${WORK}/logs" "${WORK}/bin" "${PREFIX}/lib/pkgconfig" "${PREFIX}/include"

# --- The compiler, and how each build system hears of it.
JOBS="$(getconf _NPROCESSORS_ONLN)"
readonly JOBS
readonly HOST="x86_64-w64-mingw32"
cross=()            # meson
cmake_cross=()
export CFLAGS="-O2 -fPIC -fstack-protector-strong" LDFLAGS=""
case "${TARGET}" in
    linux-x64)
        export CC=gcc CXX=g++
        CFLAGS+=" -D_FORTIFY_SOURCE=2"
        LDFLAGS="-Wl,-z,relro,-z,now"
        ;;
    win-x64)
        # The posix variant has C++ threads. -static: no libgcc, libstdc++ or winpthread DLLs beside ours.
        export CC="${HOST}-gcc-posix" CXX="${HOST}-g++-posix" AR="${HOST}-ar" RANLIB="${HOST}-ranlib" STRIP="${HOST}-strip"
        CFLAGS="-O2 -fstack-protector-strong"
        LDFLAGS="-static -Wl,--dynamicbase,--nxcompat,--high-entropy-va"
        cat > "${WORK}/cross.ini" <<INI
[binaries]
c = '${CC}'
cpp = '${CXX}'
ar = '${HOST}-ar'
nm = '${HOST}-nm'
ranlib = '${HOST}-ranlib'
strip = '${HOST}-strip'
windres = '${HOST}-windres'
dlltool = '${HOST}-dlltool'
nasm = 'nasm'
pkg-config = '${WORK}/bin/pkg-config'
[host_machine]
system = 'windows'
cpu_family = 'x86_64'
cpu = 'x86_64'
endian = 'little'
INI
        cross=(--cross-file "${WORK}/cross.ini")
        cmake_cross=(-DCMAKE_SYSTEM_NAME=Windows -DCMAKE_SYSTEM_PROCESSOR=x86_64 -DCMAKE_RC_COMPILER="${HOST}-windres" -DCMAKE_FIND_ROOT_PATH="${PREFIX}")
        ;;
    osx-arm64)
        export CC=clang CXX=clang++ MACOSX_DEPLOYMENT_TARGET=12.0
        LDFLAGS="-Wl,-headerpad_max_install_names"
        ;;
esac
export CXXFLAGS="${CFLAGS}"

# What's built here is static, so its private dependencies are part of linking it; FFmpeg, libva and the system's
# libraries are shared, and theirs aren't. pkg-config has one switch for all, so this wrapper decides per library.
# Linux alone also sees the system's own libraries (sound, fonts, EGL); Homebrew's or Ubuntu's must not slip in elsewhere.
real_pkg_config="$(command -v pkg-config)" || fail "pkg-config is missing"
cat > "${WORK}/bin/pkg-config" <<SH
#!/bin/sh
name=
for arg; do case "\${arg}" in -*) ;; *) name="\${arg%% *}"; break ;; esac; done
case "\${name}" in libav* | libsw* | libva*) exec "${real_pkg_config}" "\$@" ;; esac
[ -f "${PREFIX}/lib/pkgconfig/\${name}.pc" ] && exec "${real_pkg_config}" --static "\$@"
exec "${real_pkg_config}" "\$@"
SH
chmod +x "${WORK}/bin/pkg-config"
export PATH="${WORK}/bin:${PATH}" PKG_CONFIG="${WORK}/bin/pkg-config"
if [[ "${TARGET}" == "linux-x64" ]]; then
    export PKG_CONFIG_PATH="${PREFIX}/lib/pkgconfig"
else
    export PKG_CONFIG_LIBDIR="${PREFIX}/lib/pkgconfig"
fi

# --- Sources: one commit each, nothing else of their history.
echo "${ID}" > "${OUT}/licenses/BUILD.txt"
printf 'The media libraries in this folder were built from these sources by packaging/media/build.sh in BitBook'"'"'s\nrepository (https://github.com/magnacore/BitBook), which has the build options too:\n\n' > "${OUT}/licenses/SOURCES.txt"
while read -r name version targets license commit repository files; do
    [[ -n "${name}" && "${name}" != \#* ]] || continue
    [[ "${targets}" == "all" || ",${targets}," == *",${TARGET},"* ]] || continue
    step "Source: ${name} ${version}"
    src="${WORK}/src/${name}"
    if [[ ! -d "${src}" ]]; then
        git init -q "${src}.part"
        for try in 1 2 3; do
            git -C "${src}.part" fetch -q --depth 1 "${repository}" "${commit}" && break
            [[ "${try}" -lt 3 ]] || fail "can't fetch ${name} from ${repository}"
            sleep 10
        done
        git -C "${src}.part" -c advice.detachedHead=false checkout -q FETCH_HEAD
        [[ "$(git -C "${src}.part" rev-parse HEAD)" == "${commit}" ]] || fail "${name}: not the pinned commit"
        mv "${src}.part" "${src}"
    fi
    mkdir -p "${OUT}/licenses/${name}"
    for file in ${files//,/ }; do cp "${src}/${file}" "${OUT}/licenses/${name}/"; done
    printf '%-16s %-9s %-26s %s (commit %s)\n' "${name}" "${version}" "${license}" "${repository}" "${commit}" >> "${OUT}/licenses/SOURCES.txt"
done < "${HERE}/sources.txt"
# libplacebo's own pinned submodules: its shader generator (Python), a header-only number parser, and the Vulkan headers,
# which it includes even when built without Vulkan.
git -C "${WORK}/src/libplacebo" submodule update -q --init --depth 1 3rdparty/jinja 3rdparty/markupsafe 3rdparty/fast_float 3rdparty/Vulkan-Headers
cp "${WORK}/src/libplacebo/3rdparty/fast_float/LICENSE-MIT" "${OUT}/licenses/libplacebo/fast_float-LICENSE-MIT"

# --- Building one library: its output goes to a log, whose end is shown if it fails.
build() {      # <name> <function>
    step "Build: $1"
    local log="${WORK}/logs/$1.log" code
    # (Not as an `if` condition: bash ignores set -e in there, and a step that failed halfway would pass.)
    set +e
    (set -e; cd "${WORK}/src/$1"; "$2") > "${log}" 2>&1
    code=$?
    set -e
    if [[ "${code}" -ne 0 ]]; then
        tail -n 80 "${log}" >&2
        [[ "$1" != "ffmpeg" ]] || tail -n 60 "${WORK}/src/ffmpeg/ffbuild/config.log" >&2 || true
        fail "$1 failed (${log})"
    fi
}
with_meson() {      # <options...>
    meson setup out ${cross[@]+"${cross[@]}"} --prefix "${PREFIX}" --libdir lib --buildtype release --default-library static \
        --wrap-mode nodownload "$@"
    meson compile -C out -j "${JOBS}"
    meson install -C out --no-rebuild
}

zlib() {
    if [[ "${TARGET}" == "win-x64" ]]; then export CHOST="${HOST}"; fi
    ./configure --static --prefix="${PREFIX}"
    make -j "${JOBS}" libz.a
    make install
}
x264() {
    local args=(--prefix="${PREFIX}" --enable-static --enable-pic --disable-cli --disable-opencl --bit-depth=8)
    if [[ "${TARGET}" == "win-x64" ]]; then args+=(--host="${HOST}" --cross-prefix="${HOST}-"); fi
    ./configure "${args[@]}"
    make -j "${JOBS}"
    make install
}
dav1d() { with_meson -Denable_tools=false -Denable_tests=false; }
libwebp() {
    cmake -S . -B out -G Ninja ${cmake_cross[@]+"${cmake_cross[@]}"} -DCMAKE_BUILD_TYPE=Release -DCMAKE_INSTALL_PREFIX="${PREFIX}" \
        -DCMAKE_INSTALL_LIBDIR=lib -DBUILD_SHARED_LIBS=OFF -DWEBP_BUILD_ANIM_UTILS=OFF -DWEBP_BUILD_CWEBP=OFF -DWEBP_BUILD_DWEBP=OFF \
        -DWEBP_BUILD_GIF2WEBP=OFF -DWEBP_BUILD_IMG2WEBP=OFF -DWEBP_BUILD_VWEBP=OFF -DWEBP_BUILD_WEBPINFO=OFF -DWEBP_BUILD_WEBPMUX=OFF \
        -DWEBP_BUILD_EXTRAS=OFF
    cmake --build out -j "${JOBS}"
    cmake --install out
}
libdrm() { with_meson -Dauto_features=disabled -Dtests=false -Dudev=false; }
# Shared, as FFmpeg and mpv must use one and the same; the drivers are the system's, wherever it keeps them.
libva() {
    with_meson --default-library shared -Dwith_x11=no -Dwith_glx=no -Dwith_wayland=no -Denable_docs=false \
        -Ddriverdir=/usr/lib/x86_64-linux-gnu/dri:/usr/lib64/dri:/usr/lib/dri
}
libdisplay_info() { with_meson; }
freetype() { with_meson -Dbrotli=disabled -Dbzip2=disabled -Dharfbuzz=disabled -Dpng=disabled -Dtests=disabled -Dzlib=internal; }
fribidi() { with_meson -Ddocs=false -Dbin=false -Dtests=false; }
harfbuzz() {
    with_meson -Dauto_features=disabled -Dfreetype=enabled -Dtests=disabled -Dutilities=disabled -Dsubset=disabled \
        -Draster=disabled -Dvector=disabled -Dgpu=disabled
}
libass() {
    local fonts="fontconfig"
    [[ "${TARGET}" != "win-x64" ]] || fonts="directwrite"
    [[ "${TARGET}" != "osx-arm64" ]] || fonts="coretext"
    with_meson -Dauto_features=disabled -Dasm=enabled "-D${fonts}=enabled"
}
libplacebo() {
    with_meson -Dauto_features=disabled -Dvulkan=disabled -Dopengl=disabled -Dd3d11=disabled -Ddemos=false -Dtests=false -Dbench=false
    # It has a little C++, which its .pc file doesn't mention, and mpv is linked as C.
    local cxx="-lstdc++" pc="${PREFIX}/lib/pkgconfig/libplacebo.pc"
    [[ "${TARGET}" != "osx-arm64" ]] || cxx="-lc++"
    if [[ "${TARGET}" == "win-x64" ]]; then
        # By their full names: for -lstdc++ meson takes the import library of libstdc++-6.dll, even with -static.
        local library path
        cxx=""
        for library in libstdc++.a libwinpthread.a; do
            path="$("${CXX}" -print-file-name="${library}")"
            [[ -f "${path}" ]] || { echo "no ${library}"; return 1; }
            cxx+=" $(readlink -f "${path}")"
        done
    fi
    if grep -q '^Libs.private:' "${pc}"; then
        sed -i.bak "s|^Libs.private:.*|& ${cxx}|" "${pc}"
    else
        echo "Libs.private: ${cxx}" >> "${pc}"
    fi
}

# The formats: what phones, cameras, browsers and messengers make and send.
readonly DECODERS=h264,hevc,av1,libdav1d,vp8,vp9,mpeg4,mpeg1video,mpeg2video,h263,theora,prores,mjpeg,png,apng,gif,webp,bmp,tiff,rawvideo,wrapped_avframe,aac,aac_latm,mp2,mp3,opus,vorbis,flac,alac,ac3,eac3,amrnb,amrwb,adpcm_ms,adpcm_ima_wav,adpcm_ima_qt,pcm_s16le,pcm_s16be,pcm_s24le,pcm_s24be,pcm_s32le,pcm_s32be,pcm_u8,pcm_s8,pcm_f32le,pcm_f32be,pcm_mulaw,pcm_alaw,ass,ssa,srt,subrip,movtext,webvtt
readonly DEMUXERS=mov,matroska,avi,ogg,wav,flac,mp3,aac,ac3,eac3,amr,aiff,caf,mpegts,mpegps,gif,apng,image2,image_bmp_pipe,image_gif_pipe,image_jpeg_pipe,image_png_pipe,image_tiff_pipe,image_webp_pipe,rawvideo
readonly PARSERS=h264,hevc,av1,vp8,vp9,mpeg4video,mpegvideo,h263,mjpeg,png,gif,webp,bmp,aac,aac_latm,mpegaudio,opus,vorbis,flac,ac3,amr
readonly FILTERS=scale,fps,pad,crop,format,transpose,hflip,vflip,rotate,xstack,null,setpts,trim,select,aresample,aformat,anull,atrim,asetpts,volume,testsrc,color,sine
# What BitBook makes: thumbnails and photos (WebP), 1080p copies (H.264 and AAC in MP4), raw webcam frames; and the
# pictures and clips its tests start from.
readonly ENCODERS=libwebp,libx264,aac,png,mjpeg,rawvideo,wrapped_avframe,pcm_s16le
readonly MUXERS=webp,mp4,mov,image2,rawvideo,null,wav
hwaccels() {      # <suffix>
    printf 'h264_%s,hevc_%s,vp9_%s,av1_%s,mpeg2_%s' "$1" "$1" "$1" "$1" "$1"
}
ffmpeg() {
    local args=(--prefix="${PREFIX}" --cc="${CC}" --cxx="${CXX}" --pkg-config="${PKG_CONFIG}" --enable-shared --disable-static --enable-pic
        --enable-gpl --disable-autodetect --disable-doc --disable-debug --disable-network --disable-ffplay --disable-everything
        --enable-zlib --enable-libx264 --enable-libdav1d --enable-libwebp
        --enable-decoder="${DECODERS}" --enable-demuxer="${DEMUXERS}" --enable-parser="${PARSERS}" --enable-filter="${FILTERS}"
        --enable-encoder="${ENCODERS}" --enable-muxer="${MUXERS}" --enable-protocol=file,pipe
        --extra-cflags="-I${PREFIX}/include" --extra-ldflags="-L${PREFIX}/lib ${LDFLAGS}")
    case "${TARGET}" in
        linux-x64) args+=(--enable-libdrm --enable-vaapi --enable-indev=lavfi,v4l2 --enable-hwaccel="$(hwaccels vaapi)") ;;
        win-x64) args+=(--enable-cross-compile --target-os=mingw32 --arch=x86_64 --cross-prefix="${HOST}-" --enable-w32threads
            --enable-d3d11va --enable-indev=lavfi,dshow --enable-hwaccel="$(hwaccels d3d11va),$(hwaccels d3d11va2)") ;;
        osx-arm64) args+=(--enable-videotoolbox --enable-avfoundation --enable-indev=lavfi,avfoundation
            --enable-hwaccel="$(hwaccels videotoolbox)") ;;
    esac
    # (LDFLAGS from the environment would be added a second time.)
    LDFLAGS="" ./configure "${args[@]}" 2>&1 | tee configure.out
    if grep -E "did not match anything|not all dependencies are satisfied" configure.out; then return 1; fi      # only warnings there
    make -j "${JOBS}"
    make install
    # Linking with -static looks for lib<name>.a only: the import libraries under that name are just that.
    if [[ "${TARGET}" == "win-x64" ]]; then
        local library
        for library in "${PREFIX}"/lib/lib{av,sw}*.dll.a; do cp "${library}" "${library%.dll.a}.a"; done
    fi
}
# Changes one line of a source; stops if it isn't there (any more), so that an upgrade can't drop the change unnoticed.
amend() {      # <file> <text> <replacement>
    grep -qF -- "$2" "$1" || { echo "amend: $1 has no \"$2\""; return 1; }
    python3 -c 'import sys
path, old, new = sys.argv[1:]
text = open(path, encoding="utf-8").read()
open(path, "w", encoding="utf-8", newline="\n").write(text.replace(old, new, 1))' "$1" "$2" "$3"
}
# Every optional part is off unless named: no scripts, no disc or network input, no window of its own (BitBook draws the
# picture through the render API with its own OpenGL).
mpv() {
    # mpv 0.42.0's build rules leave out two files that these parts need, unless others we don't want are on (its
    # Direct3D window, its Mac window). b_lundef: a missing function stops the build, not the user's player.
    amend meson.build "'video/filter/vf_d3d11vpp.c')" "'video/filter/vf_d3d11vpp.c', 'video/out/gpu/d3d11_helpers.c')"
    amend meson.build "files('audio/out/ao_coreaudio_chmap.c'," "files('osdep/utils-mac.c', 'audio/out/ao_coreaudio_chmap.c',"
    local args=(-Db_lundef=true -Dauto_features=disabled -Dgpl=true -Dcplayer=false -Dlibmpv=true -Dbuild-date=false -Dtests=false -Dgl=enabled
        -Dplain-gl=enabled -Dzlib=enabled)
    case "${TARGET}" in
        linux-x64) args+=(-Degl=enabled -Ddrm=enabled -Dvaapi=enabled -Dvaapi-drm=enabled -Dalsa=enabled -Dpulse=enabled) ;;
        win-x64) args+=(-Dwasapi=enabled -Dd3d-hwaccel=enabled -Dwin32-threads=enabled) ;;
        osx-arm64) args+=(-Dcoreaudio=enabled) ;;
    esac
    with_meson --default-library shared "${args[@]}"
}

build zlib zlib
build x264 x264
build dav1d dav1d
build libwebp libwebp
if [[ "${TARGET}" == "linux-x64" ]]; then
    build libdrm libdrm
    build libva libva
    build libdisplay-info libdisplay_info
fi
build freetype freetype
build fribidi fribidi
build harfbuzz harfbuzz
build libass libass
build ffmpeg ffmpeg
build libplacebo libplacebo
build mpv mpv

# --- What ships: the programs and the shared libraries side by side, finding each other there.
step "Collect"
case "${TARGET}" in
    linux-x64)
        cp "${PREFIX}/bin/ffmpeg" "${PREFIX}/bin/ffprobe" "${OUT}/"
        for library in "${PREFIX}"/lib/lib{avcodec,avdevice,avfilter,avformat,avutil,swresample,swscale,va,va-drm,mpv}.so; do
            soname="$(objdump -p "${library}" | awk '$1 == "SONAME" { print $2 }')"
            cp "$(readlink -f "${library}")" "${OUT}/${soname}"
        done
        find "${OUT}" -maxdepth 1 -type f -exec strip --strip-unneeded {} \; -exec patchelf --set-rpath '$ORIGIN' {} \;
        ;;
    win-x64)
        cp "${PREFIX}"/bin/{ffmpeg.exe,ffprobe.exe,avcodec-*.dll,avdevice-*.dll,avfilter-*.dll,avformat-*.dll,avutil-*.dll,swresample-*.dll,swscale-*.dll,libmpv-2.dll} "${OUT}/"
        find "${OUT}" -maxdepth 1 -type f -exec "${STRIP}" --strip-unneeded {} \;
        ;;
    osx-arm64)
        cp "${PREFIX}/bin/ffmpeg" "${PREFIX}/bin/ffprobe" "${OUT}/"
        for library in "${PREFIX}"/lib/lib{avcodec,avdevice,avfilter,avformat,avutil,swresample,swscale,mpv}.dylib; do
            id="$(otool -D "${library}" | tail -n 1)"
            cp -L "${library}" "${OUT}/$(basename "${id}")"
        done
        chmod u+w "${OUT}"/*
        find "${OUT}" -maxdepth 1 -type f | while read -r file; do
            strip -x "${file}" 2> /dev/null
            install_name_tool -id "@loader_path/$(basename "${file}")" "${file}" 2> /dev/null || true
            otool -L "${file}" | awk -v prefix="${PREFIX}/" 'NR > 1 && index($1, prefix) == 1 { print $1 }' | while read -r needed; do
                install_name_tool -change "${needed}" "@loader_path/$(basename "${needed}")" "${file}" 2> /dev/null
            done
            codesign --force --sign - "${file}"      # changed, so its signature is void; the app's build signs it for real
        done
        ;;
esac
chmod 0755 "$(find "${OUT}" -maxdepth 1 -name 'ffmpeg*')" "$(find "${OUT}" -maxdepth 1 -name 'ffprobe*')"

"${HERE}/check.sh" "${TARGET}" "${OUT}"
step "Done: ${OUT}"
ls -l "${OUT}"
