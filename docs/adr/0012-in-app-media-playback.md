# ADR-0012: In-app audio and video playback (engine: libmpv or LibVLC)

- **Status:** Proposed. **V13 recommends libmpv** (docs/validation/V13.md), pending the owner's confirmation (TODO D4). The rest of the decision is agreed.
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
- **V13 decides.** When V13 is done, this ADR is updated to *Accepted*, naming the engine.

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
