---
name: bitbook-media
description: How to embed video and audio playback in BitBook's Avalonia 12 UI (libmpv render API or LibVLC), with the pitfalls found in V13 (thread rules, frame pacing, native library trees, measuring). Use when working on IMediaEngine, BitBook.Media.*, the video player (TODO 4.6a/4.6b), or when rerunning the V13 spike.
---

# Media playback in Avalonia 12

Evidence and numbers: [docs/validation/V13.md](../../../docs/validation/V13.md). Spike code: `docs/validation/V13-spike/` (not in the solution).

## libmpv render API in an `OpenGlControlBase`

1. **Create everything in `OnOpenGlInit`**, where Avalonia's GL context is current: `mpv_create`, the options (`vo=libmpv`, `hwdec`, `config=no`, `terminal=no`), `mpv_initialize`, then `mpv_render_context_create` with `API_TYPE="opengl"` and `OPENGL_INIT_PARAMS { get_proc_address → gl.GetProcAddress(name) }`. Keep the delegates in fields, because native code holds the pointers.
2. **Render** in `OnOpenGlRender(gl, fb)`: `mpv_render_context_update`, then `mpv_render_context_render` with `OPENGL_FBO { fb, w, h }` (pixel size = `Bounds × TopLevel.GetTopLevel(this).RenderScaling`), `FLIP_Y = 1` and **`BLOCK_FOR_TARGET_TIME = 0`** (never let mpv block Avalonia's thread), then `mpv_render_context_report_swap`.
3. **Update callback** (on an mpv thread): only `Dispatcher.UIThread.Post(RequestNextFrameRendering)`. Never call mpv from it. Rendering on every vsync instead costs more CPU and brings no gain.
4. **Never call `mpv_get_property` (or synchronous `mpv_command`) on the UI or render thread.** They wait for mpv's core thread, which cut delivery to about 20 fps in V13. Use `mpv_observe_property` plus an event thread (`mpv_wait_event`), and `mpv_command_async`.
5. **Quality profile:** the default scaler saturates integrated GPUs at 4K60. Use `profile=fast` there (adaptive by GPU and video size).
6. **Zero-copy hwdec** needs a libmpv **built with EGL** (Linux) or ANGLE (Windows, Avalonia's default GL there). conda-forge's libmpv has no EGL, so it only offers `vaapi-copy`. Check with `strings libmpv.so.2 | grep eglGetCurrentContext`. On Linux it also needs the render node (`MPV_RENDER_PARAM_DRM_DISPLAY_V2`) and an EGL context, and Avalonia's X11 default is GLX, so BitBook copies (`vaapi-copy`): fine up to 1080p60, far too slow at 4K60, where `MpvPlayer` asks only for decoding without copies. **Never change `hwdec` under way**: before the first frame is shown it costs the picture until the next key frame (it passes alone and fails under load). Choose it in the `on_preloaded` hook, where `track-list/N/demux-h` is known, with synchronous property calls on the event thread (the only place for them), and always `mpv_hook_continue`. The 4K test skips while the screen is locked: Linux then gives `/dev/dri` to the login screen (`getfacl /dev/dri/renderD128`), so nothing is decoded by the card. Measure without a window with `docs/validation/V13-spike/zero-copy.c`.
7. Tear down in `OnOpenGlDeinit`: clear the update callback, `mpv_render_context_free`, then `mpv_terminate_destroy`.

## The product engine (`src/BitBook.Media.Mpv`, TODO 4.6b)

- **Never call `mpv_terminate_destroy` while another thread waits in `mpv_wait_event` on the handle**: it hangs. Stop the event loop first (a flag, `mpv_wakeup`, join), then destroy. And destroy only after every render context of the handle is freed (`MpvPlayer.AttachRenderer`/`DetachRenderer`).
- Commands go through `mpv_command_async` only; state comes from `mpv_observe_property` (time-pos, duration, pause, eof-reached, height, container-fps) on the event thread.
- The analyzers refuse `[MarshalAs(LPUTF8Str)] string` in `DllImport` (CA2101): pass `IntPtr` and marshal UTF-8 by hand (`MpvNative.SetOption`, `Observe`, `CommandAsync`). No `unsafe`, no `LibraryImport` generator.
- Load paused (`pause=yes`), `keep-open=yes`, `idle=yes`, `config=no`, `input-default-bindings=no`. Tests use `vo=null`, `ao=null` (`new MpvEngine(headless: true)`) with a clip made by FFmpeg (`testsrc` + `sine`), and conda's libmpv through `BITBOOK_LIBMPV`: fine in a test process without Skia, not in the GUI (the fontconfig clash below).
- **mpv decides what a file is by its content, not its name**: `#EXTM3U`, `# mpv EDL v0` or `[playlist]` in a "video.mp4" makes it open whatever address is inside. `MpvPlayer.OnlyTheFile` prevents that (`demuxer=lavf`, `demuxer-lavf-o=protocol_whitelist=file`, `access-references=no`, no autoloaded files); every new way of opening media needs the same, and `AFileNamingAWebAddressContactsNobody` checks it. When trying mpv options by hand, include a control that must connect: an unknown option makes mpv exit before it opens anything, which looks like "no contact".
- **Our own libmpv and FFmpeg** (`packaging/media/`, built on GitHub): get the Linux set with `packaging/media/fetch.sh linux-x64`, then run the media tests on it with `BITBOOK_LIBMPV=…/libmpv.so.2` and its folder first on `PATH`. It has only what BitBook uses: no `testsrc2`, for example, so make test clips with the system's FFmpeg.
- `profile=fast` is applied with the `apply-profile` command once the video turns out 4K, or 1440p above 30 fps.

## LibVLC 3 (fallback)

- The only way to overlay our controls is `libvlc_video_set_callbacks` plus `set_format("RV32", w, h, pitch)`, copying into a `WriteableBitmap`. **That forces software decoding**: VAAPI surfaces can't be converted to RV32 ("Failed to create video converter").
- `Image.Render` is sealed in Avalonia 12, so draw the bitmap from a custom `Control.Render` with `DrawImage`.
- GPU embedding needs LibVLC 4 output callbacks (unreleased as of 2026-09).

## Native libraries

- **Never mix library trees in one process.** Skia loads the system fontconfig first, so a conda or bundled libmpv whose pango needs a newer one fails with `undefined symbol: FcConfigSetDefaultSubstitute`. Ship libmpv with a consistent, minimal dependency set, and load it with `NativeLibrary.SetDllImportResolver`.
- **Building mpv with few parts on:** `auto_features=disabled` needs care with 0.42.0, because some files compile only with parts we leave out: Direct3D's helpers with a D3D window, `utils-mac.c` with Cocoa. `build.sh` adds them to `meson.build` with `amend`, which stops when the line isn't there any more. On macOS a missing function shows only when the library loads: `b_lundef=true` makes it fail at link time.
- libplacebo needs its Vulkan-Headers submodule even with Vulkan off, and its `.pc` needs the C++ library (`-lstdc++`, `-lc++`) for static linking.
- libmpv needs `LC_NUMERIC=C` (.NET leaves the C locale alone, so it's fine unless something calls `setlocale`).

## Measuring

- Count a frame when it reaches **Avalonia's render** (vsync-aligned), not when the engine delivers it, or the engines aren't comparable.
- Stop recording at the end of the window (pausing afterwards looks like a 1 s stall), and don't take `import`/`xwd` screenshots during a measured run (they stall X11 for about 1 s).
- `gpu_busy_percent` includes the desktop compositor. Subtract the idle-window baseline (about 22% here).
- Mute with `volume=0` (mpv) or `--gain=0` (VLC). The audio clock keeps running, so A/V sync is still measured.
