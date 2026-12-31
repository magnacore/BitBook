# ADR-0012: In-app audio and video playback (engine: libmpv or LibVLC)

- **Status:** Accepted (2026-09-25). **Engine: libmpv**, as recommended by V13 (docs/validation/V13.md) and confirmed by the owner (TODO D4).
- **Date:** 2026-09-24
- **TODO:** V13, D4, 4.6a–4.6b

## Context

Media must play inside the BitBook interface, audio and video alike, with clean Material-style controls. Avalonia has no built-in media playback. The shared UI must stay platform-neutral (ADR-0007), and a future Android app must be able to reuse it.

## Decision

- **Media plays in-app** with **BitBook's own Material controls drawn over the video** (DESIGN.md §7). There's no autoplay, and playback starts only once the file is verified.
- `BitBook.App` defines **`IMediaEngine` / `IMediaPlayer`**. The engine lives in its own project (`BitBook.Media.Mpv` or `BitBook.Media.Vlc`), registered by each platform head.
- **Engine candidates:**
  - **libmpv**, via its render API, drawing into our surface
  - **LibVLC**, via LibVLCSharp, with frame callbacks into an Avalonia surface because its Avalonia control targets Avalonia 11.3 and doesn't allow overlays
- **Engine: libmpv** via its render API into an `OpenGlControlBase` surface, in `BitBook.Media.Mpv`, with our own thin P/Invoke wrapper. V13 showed about half of LibVLC 3's CPU, because LibVLC 3's frame callbacks force software decoding and CPU copies. **BitBook builds and ships libmpv itself**, with FFmpeg, for its Windows, macOS and AppImage packages (`packaging/media/`, TODO 4.6b). Since mpv 0.42.0 (2026-11-05) the mpv project publishes its own Windows build of libmpv. BitBook still builds its own: theirs is a 160 MB library with network, disc and streaming support that a player of friends' files is safer without, and there is none for macOS. LibVLC stays the fallback behind `IMediaEngine`, and can be revisited once LibVLC 4 is released.

## Alternatives considered

- **Opening an external player (the `mpv` or `vlc` command):** no in-app experience, and no Material controls.
- **A custom FFmpeg-based player:** far more work (A/V sync, audio output) for no gain.
- **Web-view playback:** there's no web stack, and a web view would conflict with the "not a web app" requirement.

## Consequences

- A native library ships with the app on every platform. Packaging is part of V13's evaluation, and later of TODO 5.7.
- The licenses are GPL-compatible either way: libmpv is GPL-2.0-or-later, and LibVLC is LGPL-2.1+.
- The engine can be swapped behind `IMediaEngine` without touching the UI.
- The dev machine needs the chosen engine's runtime library for V13 (`libmpv2`, or `libvlc5` plus `vlc-plugin-base`), installed by the owner.

## References

DESIGN.md §7. ADR-0007. TODO V13, D4, 4.6a, 4.6b.
