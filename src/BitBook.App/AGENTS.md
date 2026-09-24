# src/BitBook.App/AGENTS.md

## Purpose

The shared Avalonia UI: views, view models, navigation, styles, and the interfaces for platform services. Every platform head (`BitBook.Desktop` now, `BitBook.Android` later) hosts it unchanged (analysis §10.1, ADR-0007).

## Ownership

Everything in `src/BitBook.App/`. Platform implementations live in the heads, not here.

## Local Contracts

- **No platform-specific code.** No `System.Diagnostics.Process`, desktop-only APIs, OS file paths, `Avalonia.Desktop`, or references to any head (the architecture tests enforce the references).
- **Platform services go behind interfaces defined here**, implemented per head:
  - camera or QR scanning
  - file picking
  - notifications
  - background sync
  - folder location
  - launching files or URLs
  - clipboard
  - the daemon connection
- **Adaptive layouts:** every screen works at phone, tablet and desktop widths.
- **Touch-friendly:** no hover-only or right-click-only features.
- **Plugins contribute UI declaratively**, and this project renders it. Plugins never ship UI code (analysis §9.1).
- `BitBookApplication` supports both the desktop and the single-view lifetime.

## Work Guidance

- MVVM with CommunityToolkit.Mvvm. View models hold no references to views or controls.
- Compiled bindings are on by default (`AvaloniaUseCompiledBindingsByDefault`), so every view declares `x:DataType`.
- `.axaml` files start with `<!-- SPDX-License-Identifier: GPL-3.0-or-later -->`.

## Verification

- `./build.sh dotnet`
- UI tests at all three widths once they exist (TODO 4.12)

## Child DOX Index

None.
