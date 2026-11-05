# ADR-0013: A custom Material 3 theme instead of Material.Avalonia

- **Status:** Accepted. It supersedes the *implementation* part of ADR-0011. The design language (Material 3 with tokens) is unchanged.
- **Date:** 2026-09-24
- **TODO:** V14, 4.3f

## Context

ADR-0011 chose Material 3 as the design language and Material.Avalonia as the implementation, *"the fallback if V14 finds Material.Avalonia's Material 3 fidelity insufficient"*. V14 found that Material.Avalonia 3.20 implements **Material Design 2's colour model**, with no Material 3 roles (no Tertiary, Surface containers, `*Container` pairs, OutlineVariant or Inverse* roles). It can't be driven by BitBook's Material 3 tokens without a lossy mapping.

## Decision

- BitBook ships **its own Material 3 theme** in `BitBook.App/Theme/`:
  - Avalonia `ControlTheme`s and styles for exactly the components in DESIGN.md §6, on Avalonia's standard controls
  - driven only by the design tokens (colours from docs/design/color-tokens.md, type, shape, spacing, motion)
- **Material.Icons.Avalonia** (MIT) is kept for Material Symbols icons. *Update 2026-11-05 (TODO 4.3):* the first build draws its 18 icons as geometries in `Theme/Icons.axaml`; views use icons only by key, so the package can supply them later by changing that file alone.
- *Update 2026-11-05 (TODO 4.3):* the components are **styles with classes on Avalonia's standard controls** (`Button.Filled`, `Border.Card`, `TextBlock.TitleMedium`) over Avalonia's Fluent theme as the base templates, its palette mapped to the tokens (`Theme/FluentBase.axaml`), rather than full `ControlTheme`s for each control. The same look, far less template code; a component that needs its own template later can get a `ControlTheme` without touching the views.
- **MaterialColorUtilities** is used only as a design-time generator for docs/design/color-tokens.md.

## Alternatives considered

- **Material.Avalonia with mapped colours:** a Material 2 look (shapes, states, elevation), and lossy role mapping, which contradicts "like Material Design" in its current form.
- **Semi.Avalonia or other themes:** different design languages.

## Consequences

- Full control over Material 3 fidelity and over plugin UI consistency (DESIGN.md §11).
- About 3–4 extra weeks in Stage 4, with a small, focused component set.
- The component-level work is testable with Avalonia headless rendering (TODO 4.12).

## References

docs/validation/V14.md, docs/design/color-tokens.md, ADR-0011, DESIGN.md §2–§6.
