# ADR-0011: Material 3 design language with BitBook design tokens

- **Status:** Accepted. Its *implementation* (Material.Avalonia) is **superseded by ADR-0013**, because V14 found Material.Avalonia is Material 2. The design language decision stands.
- **Date:** 2026-09-24
- **TODO:** P10, V14, 4.3f–4.3g

## Context

The owner wants a GUI "like Material Design: clean, simple to use and minimal, with light and dark mode", on desktop now and phone and tablet later. Consistency must survive many screens and plugin UI contributions.

## Decision

- Use **Material Design 3** as the design language, specified in [DESIGN.md](../../DESIGN.md).
- Views reference **design tokens only** (colour roles, type scale, shape, spacing, elevation, motion), defined in `BitBook.App/Theme/`. An architecture test forbids hard-coded colours and font sizes in views.
- **Colours:** the light, dark and high-contrast schemes are generated from one **seed colour, `#00696B`** ("BitBook Teal", proposed and changeable), using **MaterialColorUtilities** (Apache-2.0), and committed as resources.
- **Implementation:** **Material.Avalonia** (MIT, Avalonia 12) and **Material.Icons.Avalonia** (MIT), driven by our tokens.
- **Layouts** follow Material window size classes (compact, medium, expanded, large).

## Alternatives considered

- **Avalonia's default Fluent look:** it isn't Material.
- **Semi.Avalonia:** a different design language.
- **Fully hand-built styles without a library:** more work. It remains the fallback if V14 finds Material.Avalonia's Material 3 fidelity insufficient, and the tokens make that swap local to `Theme/`.

## Consequences

- One consistent look, with light and dark mode for free, and plugins limited to the same components.
- There's a dependency on Material.Avalonia's quality and on its keeping pace with Avalonia (checked by V14, pinned centrally).
- The seed colour and schemes can change without touching views.

## References

DESIGN.md §2–§6, §11. ADR-0007. TODO V14, 4.3f, 4.3g.
