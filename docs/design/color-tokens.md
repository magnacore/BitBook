# BitBook colour tokens (generated)

**Source of truth for colour values** (DESIGN.md §3.1). Generated on 2026-12-31 by `docs/design/palette` from:
- seed **BitBook Blue `#1F6FB2`**
- style `Vibrant`
- **MaterialColorUtilities 0.3.0** (Apache-2.0, a C# port of Google's material-color-utilities)

The same run writes the resources in `src/BitBook.App/Theme/Colors.axaml` and the base palettes in `Theme/FluentBase.axaml`. **Don't hand-edit the values.** To change them, regenerate (see the end), and commit all three together.

## Light and dark schemes

All the text and background pairings DESIGN.md uses pass **WCAG AA** in both schemes (49 each, checked by the generator: 4.5:1 for text, 3:1 for input borders).

| Role | Light | Dark |
|---|---|---|
| `Primary` | `#0061A3` | `#9ECAFF` |
| `OnPrimary` | `#FFFFFF` | `#003258` |
| `PrimaryContainer` | `#D1E4FF` | `#00497C` |
| `OnPrimaryContainer` | `#001D36` | `#D1E4FF` |
| `Secondary` | `#525E7D` | `#B9C6EA` |
| `OnSecondary` | `#FFFFFF` | `#23304D` |
| `SecondaryContainer` | `#D9E2FF` | `#3A4664` |
| `OnSecondaryContainer` | `#0D1B37` | `#D9E2FF` |
| `Tertiary` | `#575A8B` | `#C0C2FA` |
| `OnTertiary` | `#FFFFFF` | `#292C5A` |
| `TertiaryContainer` | `#E0E0FF` | `#404272` |
| `OnTertiaryContainer` | `#141643` | `#E0E0FF` |
| `Error` | `#BA1A1A` | `#FFB4AB` |
| `OnError` | `#FFFFFF` | `#690005` |
| `ErrorContainer` | `#FFDAD6` | `#93000A` |
| `OnErrorContainer` | `#410002` | `#FFB4AB` |
| `Background` | `#FDFCFF` | `#161C24` |
| `OnBackground` | `#161C24` | `#DDE3EE` |
| `Surface` | `#F8F9FF` | `#0D141C` |
| `OnSurface` | `#161C24` | `#DDE3EE` |
| `SurfaceVariant` | `#DBE3F1` | `#3F4753` |
| `OnSurfaceVariant` | `#414750` | `#C1C7D2` |
| `Outline` | `#717781` | `#8B919B` |
| `Shadow` | `#000000` | `#000000` |
| `InverseSurface` | `#2B3139` | `#DDE3EE` |
| `InverseOnSurface` | `#EBF1FD` | `#2B3139` |
| `InversePrimary` | `#9ECAFF` | `#0061A3` |
| `SurfaceDim` | `#D4DAE6` | `#0D141C` |
| `SurfaceBright` | `#F8F9FF` | `#333A42` |
| `SurfaceContainerLowest` | `#FFFFFF` | `#080F16` |
| `SurfaceContainerLow` | `#EEF4FF` | `#161C24` |
| `SurfaceContainer` | `#E8EEFA` | `#1A2028` |
| `SurfaceContainerHigh` | `#E3E8F4` | `#242A33` |
| `SurfaceContainerHighest` | `#DDE3EE` | `#2F353E` |
| `OutlineVariant` | `#C1C7D2` | `#414750` |
| `Person1` | `#C8DFFF` | `#0B497C` |
| `OnPerson1` | `#003259` | `#DCE9FF` |
| `Person2` | `#E8D5FF` | `#533A79` |
| `OnPerson2` | `#3C2361` | `#F1E3FF` |
| `Person3` | `#FFD1E0` | `#72304E` |
| `OnPerson3` | `#561938` | `#FFE0EA` |
| `Person4` | `#FFD4C0` | `#733510` |
| `OnPerson4` | `#562000` | `#FFE2D6` |
| `Person5` | `#F2DD78` | `#524700` |
| `OnPerson5` | `#393000` | `#FEE982` |
| `Person6` | `#9BEEC4` | `#005237` |
| `OnPerson6` | `#003824` | `#A6FACF` |
| `Page` | `#EEF4FF` | `#0D141C` |
| `Card` | `#FFFFFF` | `#1A2028` |

## Tonal palettes

The high-contrast schemes below, and any future roles, are built from these tones.

| Palette | Tones 0 · 10 · 20 · 30 · 40 · 50 · 60 · 70 · 80 · 90 · 95 · 98 · 99 · 100 |
|---|---|
| Primary | #000000 · #001D36 · #003258 · #00497C · #0061A3 · #007BCB · #0095F5 · #62B0FF · #9ECAFF · #D1E4FF · #E9F1FF · #F8F9FF · #FDFCFF · #FFFFFF |
| Secondary | #000000 · #0D1B37 · #23304D · #3A4664 · #525E7D · #6A7797 · #8490B2 · #9EABCE · #B9C6EA · #D9E2FF · #EDF0FF · #FAF8FF · #FEFBFF · #FFFFFF |
| Tertiary | #000000 · #141643 · #292C5A · #404272 · #575A8B · #7073A5 · #8A8CC1 · #A5A7DD · #C0C2FA · #E0E0FF · #F1EFFF · #FBF8FF · #FFFBFF · #FFFFFF |
| Neutral | #000000 · #161C24 · #2B3139 · #414750 · #585F68 · #717781 · #8B919B · #A5ACB6 · #C1C7D2 · #DDE3EE · #EBF1FD · #F8F9FF · #FDFCFF · #FFFFFF |
| NeutralVariant | #000000 · #141C26 · #29313C · #3F4753 · #575F6B · #6F7884 · #89919E · #A3ACB9 · #BFC7D5 · #DBE3F1 · #E9F1FF · #F8F9FF · #FDFCFF · #FFFFFF |
| Error | #000000 · #410002 · #690005 · #93000A · #BA1A1A · #DE3730 · #FF5449 · #FF897D · #FFB4AB · #FFDAD6 · #FFEDEA · #FFF8F7 · #FFFBFF · #FFFFFF |

## High-contrast schemes (derived)

MaterialColorUtilities 0.3 has no contrast-level support, so the high-contrast schemes are **derived by fixed tone rules** from the palettes above. Every pairing reaches **WCAG AAA (7:1 or better)**.

| Role | Light high-contrast (tone) | Dark high-contrast (tone) |
|---|---|---|
| `Primary`, `Secondary`, `Tertiary`, `Error` / their `On…` | own palette 20 / 100 | own palette 90 / 0 |
| their `…Container` / `On…Container` | own palette 90 / 0 | own palette 20 / 100 |
| `OnSurface`, `OnBackground` | Neutral 0 | Neutral 100 |
| `OnSurfaceVariant` | NeutralVariant 20 | NeutralVariant 90 |
| `Outline` | NeutralVariant 30 | NeutralVariant 80 |
| `Person1`–`6` / `OnPerson1`–`6` | own hue 90 / 0 | own hue 20 / 100 |
| Other roles | as the light scheme | as the dark scheme |

Measured: light 3.87–17.13:1, dark 5.17–14.95:1, light high-contrast 8.06–21.00:1, dark high-contrast 9.57–19.26:1.

## Regenerating

`dotnet run --project docs/design/palette -- 1F6FB2 Vibrant "BitBook Blue" <date>` (design-time only, not part of `./build.sh`). It writes nothing if a pairing misses its contrast target.
