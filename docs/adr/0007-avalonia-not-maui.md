# ADR-0007: Avalonia, not MAUI, with a mobile-ready UI structure

- **Status:** Accepted
- **Date:** 2026-09-24

## Context

v1.0 is desktop-only (including Linux and Raspberry Pi), but a future Android phone and tablet app should reuse the UI. MAUI was suggested for easier Android support.

## Decision

- Use **Avalonia 12**.
- All views, view models, navigation and styles live in **`BitBook.App`**, with no platform code. Thin heads (`BitBook.Desktop` now, `BitBook.Android` later) supply platform services through interfaces.
- Layouts adapt to phone, tablet and desktop widths.
- The architecture tests enforce the boundaries.

## Alternatives considered

- **.NET MAUI:** no Linux desktop and no Raspberry Pi, and macOS only via Mac Catalyst.
- **A web UI:** excluded by the requirements.

## Consequences

- One UI codebase for every platform.
- Android minimum is 12 (API 31).
- The platform-service interfaces must be designed up front (TODO 4.3b).

## References

Analysis §10.1, §8.1. AGENTS.md → UI. TODO 4.3a–e.
