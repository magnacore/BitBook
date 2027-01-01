# src/BitBook.App/AGENTS.md

## Purpose

The shared Avalonia UI: views, view models, navigation, styles, and the interfaces for platform services. Every platform head (`BitBook.Desktop` now, `BitBook.Android` later) hosts it unchanged (analysis §10.1, ADR-0007).

## Ownership

Everything in `src/BitBook.App/`. Platform implementations live in the heads, not here.

## Local Contracts

- **[DESIGN.md](../../DESIGN.md) is the UI specification**: Material 3, the components in §6, media behaviour in §7, and screens in §9. Changes to the look or behaviour go into DESIGN.md first.
- **Tokens only:** views reference the design tokens in `Theme/` (colour roles, type scale, shape, spacing, motion). No hard-coded colours, font sizes, radii or durations in views (DESIGN.md §3–§4). `UiRulesTests` enforces it for every `.axaml` outside `Theme/` (TODO 4.3g).
- **`Theme/`** holds everything with a value:
  - `Colors.axaml`: written by the palette generator (`docs/design/palette`) with docs/design/color-tokens.md, never hand-edited; brushes are role names (`Primary`), colours add `Color` (`PrimaryColor`). Four schemes: Light, Dark, `HighContrastLight`, `HighContrastDark` (`BitBookThemes`). A test compares it with the token file. `Page` is behind everything, `Card` is every raised surface on it, `Person1`–`6` are the avatars' colours.
  - `Metrics.axaml`: type sizes and line heights, shapes, spacing (`Space*`, `Pad*`, `PadPage`), elevation (`Elevation0`–`3`), touch target, motion.
  - `Icons.axaml`: Material Design Icons (Pictogrammers, Apache-2.0) as 24×24 geometries, each with an invisible 24×24 frame so `PathIcon` doesn't stretch it (see the file's header for adding one), used as `<PathIcon Data="{StaticResource IconHome}" />`. Views name icons only by key, so the set can be swapped in this one file.
  - `FluentBase.axaml`: Avalonia's Fluent theme as the base control templates, its palette mapped to the tokens. `Styles.axaml`: BitBook's Material 3 components as classes on standard controls (`Button.Filled`, `Border.Card`, `TextBlock.TitleMedium`, `ListBox.Chips`…).
- **Media playback** goes only through `IMediaEngine` / `IMediaPlayer` (`PlatformServices.Media`, optional: without one, media opens in the system's player). This project never references an engine (`BitBook.Media.*`, ADR-0012; `ProjectReferenceTests`). `MediaViewModel` holds a player's state and makes the engine's player at the first Play (no autoplay); `MediaHub` (one per app) keeps one playing at a time, drives the mini player and fullscreen (the picture's control moves between `InlineSurface` and `FullscreenSurface`, as a control has one parent), and asks the shell to show pictures (`ImageViewerViewModel`). Escape closes the picture, then fullscreen, then the detail.
- **No platform-specific code.** No `System.Diagnostics.Process`, desktop-only APIs, OS file paths, `Avalonia.Desktop`, or references to any head. `UiRulesTests` checks the source for desktop-only APIs and allows only portable packages (Avalonia, Fluent, CommunityToolkit.Mvvm, QRCoder, ZXing.Net); `ProjectReferenceTests` checks the references.
- What every head shares lives here, built on Avalonia's own cross-platform services: `AvaloniaFilePicker`, `AvaloniaLauncher`, `AvaloniaClipboard` (through `AppTopLevel`), `QrDecoder` (ZXing.Net: a picture or a greyscale camera frame), `PictureFormat` (sniffs file signatures: Avalonia's decoder throws on non-pictures; and `CanDecode` reads the size from the header: 41 KB can ask for 775 MB of memory, so no picture reaches the decoder unchecked), `OpenRules` (which files may be opened with the system: an allowlist, everything else is only shown in its folder, TODO 5.43) and `DaemonConnection` (reconnects with backoff, asks the head to start a daemon once per outage; connected only once the first event is there, so pages load with nothing missed, TODO 5.37).
- **Platform services go behind interfaces defined here**, implemented per head:
  - camera or QR scanning
  - file picking
  - notifications
  - background sync
  - starting at sign-in (`IStartAtSignIn`, optional: Settings shows its switch only where the head has it)
  - folder location
  - launching files or URLs
  - clipboard
  - the daemon connection
- **Every user-visible text comes from `Localization/Strings.resx`** (TODO 4.11): views use `{x:Static l:Strings.Key}` (also inside `StringFormat`), code uses `Strings.Key` or `Loc.Format(Strings.Key, …)` for texts with values. `Strings.cs` is checked in (one property per name; `StringsTests` checks it matches the `.resx`), because `dotnet format` never sees a class generated at build time. A translation is `Strings.<culture>.resx` with the same names. `UiRulesTests` fails on a literal text attribute in a view. (Setting rules and refusal reasons come from the daemon in English.)
- **Accessible** (DESIGN.md §10): every button, toggle, text field, list item and image a screen reader meets has a name (its text, a placeholder, or `AutomationProperties.Name`), checked on every screen at every width by `LayoutTests`. Keyboard: Escape closes the detail, Ctrl+N writes a post, Ctrl+1–4 go to a destination, F5 syncs; the shell takes focus when shown so the keys work at once.
- **Adaptive layouts:** every screen works at phone, tablet and desktop widths.
- **Layout rhythm (DESIGN.md §5.1):** a page puts its content in `Classes="Column"` (the centred `ContentMaxWidth` column; `ColumnInset` for side insets only), so it shares its left edge with the shell's top bar (`ColumnBar`); the shell marks itself `Compact` below 600 px and the column's insets follow. Lists are a `Border.Group` of `Button.Row`s (or `DockPanel.Row`s whose actions sit in a `MenuFlyout` behind a ⋯ `Button.Icon`), rows that open something end with `PathIcon.Chevron`, fields have a `TextBlock.FieldLabel` above them. Navigation destinations are `StackPanel.NavItem` with a `Border.NavIndicator` around the icon's two shapes (`PathIcon.Off` outline, `PathIcon.On` filled); `DockPanel.Sidebar` is the rail, and with `Wide` (large) the labelled sidebar, restyled from the same items. Everything raised is a `Border.Card` or `Border.Group`; gates sit in the shell's `Border.GateCard`. Avatars are `views:AvatarView` bound to an `AvatarViewModel` from `PlatformServices.Avatars` (one per person, photo or initials, reloaded when that person's `main` feed changes); `AvatarLarge` is the profile's size, `AvatarSmall` a comment's; the colour behind initials (`Tone`) comes from the identity, never from the name.
- **Touch-friendly:** no hover-only or right-click-only features.
- **Plugins contribute UI declaratively**, and this project renders it. Plugins never ship UI code (analysis §9.1). A tree from the daemon is read again with `UiTree.TryParse` and becomes `PluginNode` view models (`PluginNodes.cs`), drawn only by `PluginNodesView`'s templates with the app's components and tokens (DESIGN.md §9.1, §11). Actions go through `IPluginActions` with the contribution's field values; the plugin's answer is a snackbar or the page's error. Plugin management (`PluginViewModels.cs`: the plugins page, a plugin's page with its permissions and settings page, the consent dialog, a panel) is reached from Me → Plugins; post actions sit on the post page.
- `BitBookApplication` supports both the desktop and the single-view lifetime.

- **`Assets/`** holds the app's icon, written by `packaging/icons/make-icons.py`: never edit the pictures by hand.

## Work Guidance

- MVVM with CommunityToolkit.Mvvm (partial properties). View models hold no references to views or controls, and take an `IUiThread` so tests run them inline.
- `ShellViewModel` follows the daemon's state to a screen (connecting, no daemon, onboarding, unlock, the §3.7 prompts, the app) and the window width to a size class (<600 compact, <840 medium, <1200 expanded, else large). Pages are `PageViewModel`s, found by `ViewLocator` (a type-to-view table, no reflection); pages that follow daemon events implement `IFollowsEvents`.
- **A `LoadAsync` makes its daemon calls in one `RunLoadAsync`** and shows the answer without awaiting in between: loads overlap, and it drops an answer older than the one shown (TODO 5.40, `LoadOrderTests`). Everything else the user starts uses `RunAsync`.
- Text inherits its colour (no `Foreground` on the base `TextBlock` style), so text inside a filled button or a banner takes that component's on-colour.
- Compiled bindings are on by default (`AvaloniaUseCompiledBindingsByDefault`), so every view declares `x:DataType`.
- `.axaml` files start with `<!-- SPDX-License-Identifier: GPL-3.0-or-later -->`.

## Verification

- `./build.sh dotnet`
- `tests/BitBook.App.Tests`: view models against a fake daemon, and every key screen rendered headless at 400, 720 and 1280 px, the destinations also in the dark scheme (`LayoutTests`, pictures in the test output's `layouts/`, `Dark-*`)

## Child DOX Index

None.
