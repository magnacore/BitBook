# BitBook colour tokens (generated)

**Source of truth for colour values** (DESIGN.md §3.1). Generated on 2026-09-24 (TODO V14) from:
- seed **BitBook Teal `#00696B`**
- style `TonalSpot`
- **MaterialColorUtilities 0.3.0** (Apache-2.0, a C# port of Google's material-color-utilities)

Stage 4 (TODO 4.3f) turns these values into the resources in `src/BitBook.App/Theme/Tokens.axaml`. **Don't hand-edit the values.** To change them, regenerate with the procedure at the end, and commit this file and the resources together.

## Light and dark schemes

All the text/background pairings DESIGN.md uses pass **WCAG AA** in both schemes (26 of 26 checks, docs/validation/V14.md).

| Role | Light | Dark |
|---|---|---|
| `Primary` | `#00696B` | `#80D4D6` |
| `OnPrimary` | `#FFFFFF` | `#003738` |
| `PrimaryContainer` | `#9CF1F3` | `#004F51` |
| `OnPrimaryContainer` | `#002021` | `#9CF1F3` |
| `Secondary` | `#4A6363` | `#B0CCCC` |
| `OnSecondary` | `#FFFFFF` | `#1B3435` |
| `SecondaryContainer` | `#CCE8E8` | `#324B4C` |
| `OnSecondaryContainer` | `#041F20` | `#CCE8E8` |
| `Tertiary` | `#4C5F7C` | `#B4C8E9` |
| `OnTertiary` | `#FFFFFF` | `#1D314C` |
| `TertiaryContainer` | `#D4E3FF` | `#354863` |
| `OnTertiaryContainer` | `#061C36` | `#D4E3FF` |
| `Error` | `#BA1A1A` | `#FFB4AB` |
| `OnError` | `#FFFFFF` | `#690005` |
| `ErrorContainer` | `#FFDAD6` | `#93000A` |
| `OnErrorContainer` | `#410002` | `#FFB4AB` |
| `Background` | `#FAFDFC` | `#191C1C` |
| `OnBackground` | `#191C1C` | `#E0E3E2` |
| `Surface` | `#F7FAF9` | `#101414` |
| `OnSurface` | `#191C1C` | `#E0E3E2` |
| `SurfaceVariant` | `#DAE4E4` | `#3F4949` |
| `OnSurfaceVariant` | `#444747` | `#C4C7C6` |
| `Outline` | `#747877` | `#8E9191` |
| `Shadow` | `#000000` | `#000000` |
| `InverseSurface` | `#2D3131` | `#E0E3E2` |
| `InverseOnSurface` | `#EFF1F1` | `#2D3131` |
| `InversePrimary` | `#80D4D6` | `#00696B` |
| `SurfaceDim` | `#D8DADA` | `#101414` |
| `SurfaceBright` | `#F7FAF9` | `#363A3A` |
| `SurfaceContainerLowest` | `#FFFFFF` | `#0B0F0F` |
| `SurfaceContainerLow` | `#F2F4F3` | `#191C1C` |
| `SurfaceContainer` | `#ECEEEE` | `#1D2020` |
| `SurfaceContainerHigh` | `#E6E9E8` | `#272B2B` |
| `SurfaceContainerHighest` | `#E0E3E2` | `#323535` |
| `OutlineVariant` | `#C4C7C6` | `#444747` |

## Tonal palettes

The high-contrast schemes below, and any future roles, are built from these tones.

| Palette | Tones 0 · 10 · 20 · 30 · 40 · 50 · 60 · 70 · 80 · 90 · 95 · 98 · 99 · 100 |
|---|---|
| Primary | #000000 · #002021 · #003738 · #004F51 · #00696B · #278385 · #479D9F · #64B9BA · #80D4D6 · #9CF1F3 · #B4FEFF · #E2FFFF · #F1FFFF · #FFFFFF |
| Secondary | #000000 · #041F20 · #1B3435 · #324B4C · #4A6363 · #627C7C · #7B9696 · #95B0B1 · #B0CCCC · #CCE8E8 · #DAF6F6 · #E3FFFF · #F1FFFF · #FFFFFF |
| Tertiary | #000000 · #061C36 · #1D314C · #354863 · #4C5F7C · #657896 · #7E92B1 · #99ACCD · #B4C8E9 · #D4E3FF · #EBF1FF · #F9F9FF · #FDFCFF · #FFFFFF |
| Neutral | #000000 · #191C1C · #2D3131 · #444747 · #5B5F5F · #747877 · #8E9191 · #A9ACAB · #C4C7C6 · #E0E3E2 · #EFF1F1 · #F7FAF9 · #FAFDFC · #FFFFFF |
| NeutralVariant | #000000 · #141D1D · #293232 · #3F4949 · #566060 · #6F7979 · #899392 · #A3ADAD · #BEC8C8 · #DAE4E4 · #E9F3F2 · #F1FBFB · #F4FEFE · #FFFFFF |
| Error | #000000 · #410002 · #690005 · #93000A · #BA1A1A · #DE3730 · #FF5449 · #FF897D · #FFB4AB · #FFDAD6 · #FFEDEA · #FFF8F7 · #FFFBFF · #FFFFFF |

## High-contrast schemes (derived)

MaterialColorUtilities 0.3 has no contrast-level support, so the high-contrast schemes are **derived by fixed tone rules** from the palettes above. All the listed pairings reach **WCAG AAA (7:1 or better)**.

| Role | Light high-contrast (tone) | Dark high-contrast (tone) |
|---|---|---|
| `Primary` / `OnPrimary` | Primary 20 / Primary 100 | Primary 90 / Primary 0 |
| `PrimaryContainer` / `OnPrimaryContainer` | Primary 90 / Primary 0 | Primary 20 / Primary 100 |
| `Surface` / `OnSurface` | Neutral 98 / Neutral 0 | Neutral 6 / Neutral 100 |
| `OnSurfaceVariant` | NeutralVariant 20 | NeutralVariant 90 |
| `Outline` | NeutralVariant 30 | NeutralVariant 80 |
| `ErrorContainer` / `OnErrorContainer` | Error 90 / Error 0 | Error 20 / Error 100 |
| Other roles | as the standard scheme, with `On*` roles moved to tone 0 (light) or 100 (dark) | same rule |

Measured ratios: light high-contrast 8.85–20.00:1, dark high-contrast 10.85–18.55:1 (V14).

## Regenerating

1. In a scratch .NET 10 console project, reference `MaterialColorUtilities` 0.3.0.
2. Run `CorePalette.Of(0xFF<seed>, Style.TonalSpot)`, then `new LightSchemeMapper().Map(core)` and `new DarkSchemeMapper().Map(core)`, and print each `Scheme.Enumerate()` entry and palette tone.
3. Rerun the WCAG checks from docs/validation/V14.md (AA for the standard schemes, AAA for high contrast).
4. Replace this file and `Theme/Tokens.axaml` in the same commit.
