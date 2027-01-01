# BitBook GUI Design

**Status:** draft 0.2 (2026-12-31: the icon's blue, elevation, the Material icon set and the sidebar, TODO 5.23; §5.1's layout rhythm came with TODO 5.16). **Scope:** the Avalonia GUI (`src/BitBook.App`) on desktop now, and on phone and tablet later.

**Companion documents:**
- [SPEC.md](SPEC.md): what the protocol does
- [feasability_analysis.md](feasability_analysis.md): why
- [TODO.md](TODO.md): when
- [AGENTS.md](AGENTS.md) and [src/BitBook.App/AGENTS.md](src/BitBook.App/AGENTS.md): the UI code rules

SPEC defines the protocol. **This document defines the interface.** Where a screen shows protocol concepts (audiences, devices, sync), SPEC is the authority on their meaning.

Items marked **[OPEN]** are resolved by the Stage 0 spikes V13 and V14 (§12).

---

## 1. Principles

1. **Clean and minimal.** One primary action per screen, plenty of white space, and no clutter. If a feature isn't needed on a screen, it's not on that screen.
2. **Content first.** Posts, photos and videos are the interface. Chrome (toolbars, borders, badges) recedes.
3. **Calm by design.** The timeline is **chronological**, with no algorithmic feed. There's **no autoplay**, no infinite-scroll traps, no red-dot pressure, and no "engagement" counters beyond what friends actually did. It matches BitBook's no-ads, no-tracking purpose.
4. **Honest about privacy and sync.** Every post shows who can see it. Sync state is visible but quiet. Nothing is hidden behind a "something went wrong".
5. **One design, every size.** The same screens adapt from phone to tablet to desktop (§5). The desktop is never a stretched phone, and the phone is never a squeezed desktop.
6. **Accessible by default** (§10).
7. **Material 3** is the design language, via BitBook's own design tokens (§3) and one component set (§6).

---

## 2. Design language: Material 3

BitBook follows **Material Design 3** (Material You): colour roles, tonal elevation, the type scale, shape and motion.

- **Implementation:** **BitBook's own Material 3 theme** (ADR-0013): Avalonia `ControlTheme`s for the §6 components, driven only by our tokens. Icons: Material Symbols shapes as 24×24 geometries in `Theme/Icons.axaml`, named by key, so Material.Icons.Avalonia (MIT, approved in D7) can supply them later by changing that file alone.
- **Colours:** **MaterialColorUtilities** (Apache-2.0, a C# port of Google's official library) generates the palettes from the seed colour (§3.1).

**Resolved by V14:** Material.Avalonia 3.20 turned out to implement **Material Design 2's** colour model, with no Material 3 roles, so BitBook builds its own Material 3 theme from the tokens (ADR-0013). The tokens and components in this document are unchanged.

---

## 3. Design tokens

**Views use tokens only: no hard-coded colours, font sizes, radii or durations.** Tokens are Avalonia resources, defined once in `BitBook.App/Theme/`.

### 3.1 Colour

- **Seed colour: BitBook Blue `#1F6FB2`**, the blue of the app's icon, in Material's `Vibrant` style (owner's choice, 2026-12-31; it was teal `#00696B`): a clear blue accent, navy-tinted dark surfaces like the icon's ground, and violet as the third colour, like its pages' edges. One command regenerates everything from another seed (docs/design/color-tokens.md).
- **Schemes:** MaterialColorUtilities generates the **light** and **dark** schemes from the seed as Material 3 tonal palettes. **High-contrast** schemes are derived by fixed tone rules, because the library has no contrast levels. **All values are in [docs/design/color-tokens.md](docs/design/color-tokens.md)**, and they're committed as resources rather than computed at run time. V14 verified WCAG **AA** for the standard schemes (26 of 26 pairings) and **AAA** for high contrast.
- **Colour roles used by BitBook**, which are the only colours views may reference:

| Role | Used for |
|---|---|
| `Primary` / `OnPrimary` | The compose button, primary buttons, active navigation, links |
| `PrimaryContainer` / `OnPrimaryContainer` | Selected chips, the "your post" accent |
| `Secondary` / `OnSecondary`, `SecondaryContainer` | Filters, secondary actions |
| `Tertiary` / `TertiaryContainer` | Accents: reactions, audience badges |
| `Page` | The window's ground, behind cards: lightly tinted in light, the darkest surface in dark |
| `Card` | Cards, grouped lists and sheets on `Page`: white in light, one step lighter in dark |
| `Person1`–`6` / `OnPerson1`–`6` | Avatars without a photo: each person always has the same one, from their identity |
| `Surface`, `SurfaceContainerLowest` … `SurfaceContainerHighest` | Backgrounds, cards, sheets, dialogs (tonal elevation) |
| `OnSurface`, `OnSurfaceVariant` | Text and icons |
| `Outline`, `OutlineVariant` | Dividers, input borders |
| `Error` / `OnError`, `ErrorContainer` | Verification failures, errors |
| `InverseSurface` / `InverseOnSurface` | Snackbars |
| `Scrim` | Behind modal dialogs and the media viewer |

- **Theme mode:** **System** (the default, following the OS light or dark setting live), **Light** or **Dark**. The choice is the shared setting `ui.theme` (`system`, `light`, `dark`), which syncs through the self feed (SPEC §15, 1.1). Whenever the OS asks for high contrast, the high-contrast scheme of the chosen mode is used.
- **High contrast:** follows the OS high-contrast setting and uses the generated high-contrast schemes.

### 3.2 Typography

The font is **Inter** (bundled, already referenced by the desktop head) with Material 3's type scale. Sizes are in device-independent pixels, and they scale with the OS text size.

| Token | Size / line height | Weight | Used for |
|---|---|---|---|
| `DisplaySmall` | 36 / 44 | 400 | Onboarding hero text |
| `HeadlineMedium` | 28 / 36 | 400 | Screen titles on expanded layouts |
| `HeadlineSmall` | 24 / 32 | 400 | Screen titles on compact layouts |
| `TitleLarge` | 22 / 28 | 400 | Dialog titles, profile names |
| `TitleMedium` | 16 / 24 | 500 | Card titles, the author name on a post |
| `TitleSmall` | 14 / 20 | 500 | Section headers |
| `BodyLarge` | 16 / 24 | 400 | **Post text**, chat messages |
| `BodyMedium` | 14 / 20 | 400 | Secondary text, comments |
| `BodySmall` | 12 / 16 | 400 | Timestamps, metadata |
| `LabelLarge` | 14 / 20 | 500 | Buttons |
| `LabelMedium` | 12 / 16 | 500 | Chips, navigation labels |
| `LabelSmall` | 11 / 16 | 500 | Badges |

### 3.3 Shape, spacing, elevation, motion

- **Corner radius:** `None` 0 · `ExtraSmall` 4 · `Small` 8 · `Medium` 12 (blocks inside a card) · `Large` 16 (cards, lists, sheets) · `ExtraLarge` 28 (dialogs, the compose button) · `Full` (chips, avatars)
- **Spacing:** a 4-pixel grid. The tokens are `Space1` 4 · `Space2` 8 · `Space3` 12 · `Space4` 16 (the default padding) · `Space6` 24 · `Space8` 32 · `Space12` 48.
- **Elevation:** a card on the page has both a tone (`Card` on `Page`) and a soft shadow, Material 3's elevated card: `Elevation1` (cards, lists), `Elevation2` (a card under the pointer, the new-posts pill, the welcome card), `Elevation3` (the compose button, menus, snackbars). Shadows stay faint: depth, not decoration.
- **Motion:** Material 3 durations (`Short` 100 ms, `Medium` 250 ms, `Long` 400 ms) and easings (`Standard`, `Emphasized`). **Reduced motion** (the OS setting) replaces movement with fades or nothing.
- **Icons:** Material Design Icons (Apache-2.0, D7), 24 px, as geometries in `Theme/Icons.axaml` (used through `PathIcon`, coloured by the surrounding component). The chosen destination shows the filled shape, the others the outline.
- **State layers:** what can be pressed answers the pointer with a colour that fades in over `Short`; a post card also rises to `Elevation2`.
- **Touch targets:** at least 48 × 48 px on every size class, even when the visible icon is smaller.

---

## 4. Theming mechanics

- `BitBook.App/Theme/Colors.axaml` defines the colours (light, dark and high-contrast resource dictionaries, switched by `ThemeVariant`), and `Theme/Metrics.axaml` type, shape, spacing and motion.
- `BitBookApplication` applies the theme mode (`ThemeChoice`) once the daemon runs and whenever `ui.theme` changes, and follows the OS's mode and contrast live.
- The base control templates (Avalonia's Fluent theme, `Theme/FluentBase.axaml`) take their colours **from our tokens**, never from a named palette.
- **Enforcement:** an architecture test (TODO 4.3g) fails the build if an `.axaml` view contains a hard-coded colour (`#…`, a named colour) or a literal font size outside `Theme/`.

---

## 5. Adaptive layout

Layouts follow Material's **window size classes**, based on the window's width, not the device type:

| Size class | Width | Navigation | Content | Typical device |
|---|---|---|---|---|
| **Compact** | < 600 | Bottom **navigation bar** | One pane | Phone (portrait), narrow desktop window |
| **Medium** | 600–839 | **Navigation rail** | One pane, or list and detail on demand | Tablet (portrait), small window |
| **Expanded** | 840–1199 | Navigation rail | **List and detail** (two panes) | Tablet (landscape), laptop |
| **Large** | ≥ 1200 | Navigation rail (or drawer) | List and detail, with a supporting pane (for example sync or friends) | Desktop |

**Destinations** (the same on every size class): **Timeline · Chats · Friends · Me** (profile, devices, settings). **Compose** is a floating action button on compact and medium, and a rail action on expanded and large.

**Wireframes:**

```
Compact (phone)                      Expanded / Large (desktop)
┌──────────────────────────┐         ┌────┬────────────────────────┬──────────────────────┐
│ Timeline          ⟳ ◉    │         │ ✎  │ Timeline          ⟳ ◉  │  Post / chat detail  │
├──────────────────────────┤         │    ├────────────────────────┤                      │
│ ┌──────────────────────┐ │         │ ⌂  │ ┌────────────────────┐ │  ┌────────────────┐  │
│ │ ◯ Anna · 2h · 👥     │ │         │ ✉  │ │ ◯ Anna · 2h · 👥   │ │  │ media / text   │  │
│ │ Road trip!           │ │         │ 👥 │ │ Road trip!         │ │  └────────────────┘  │
│ │ ┌──────────────────┐ │ │         │ ◯  │ │ [▶ video 4:12]     │ │  comments…           │
│ │ │ ▶  video 4:12    │ │ │         │    │ │ ♡ 3   💬 2         │ │                      │
│ │ └──────────────────┘ │ │         │    │ └────────────────────┘ │                      │
│ │ ♡ 3   💬 2           │ │         │    │ ┌────────────────────┐ │                      │
│ └──────────────────────┘ │         │    │ │ …                  │ │                      │
│                     (✎)  │         │    │                        │                      │
├──────────────────────────┤         └────┴────────────────────────┴──────────────────────┘
│  ⌂      ✉      👥     ◯  │          rail │ list pane               │ detail pane
└──────────────────────────┘
 ⟳ = sync status   ◉ = connection   👥 = audience badge   ✎ = compose
```

### 5.1 Layout rhythm (TODO 5.16)

The details that make the screens feel finished. Every screen follows them, at every size class.

- **One content column.** A destination's content sits in a centred column at most `ContentMaxWidth` (720) wide, with 24 px on each side (16 on compact). **The page's title sits in the same column**, so the title, the cards and the lists start on one left edge. Scroll bars stay at the window's edge. The detail pane uses the same column rules inside its own width.
- **Top bars** are `TopBarHeight` (64) tall, with the title centred vertically, in the main area and the detail pane alike, so titles beside each other line up. Titles are `HeadlineMedium` from medium up and `HeadlineSmall` on compact, in weight 600 (Material 3's emphasized type).
- **Navigation, large (≥ 1200):** a 240 px sidebar (Material 3's expanded rail) on `Page`: the app's icon and name level with the page's title, a labelled **New post** button, then the destinations as rows, icon and label side by side, the chosen one in a full pill (`SecondaryContainer`).
- **Navigation, medium and expanded:** the rail is 80 px wide, with the compose button at its top. Each destination is an icon and a label, centred in the rail. The selected destination shows a **pill indicator** (56 × 32, `SecondaryContainer`) behind its icon only, never a block across the rail; its label turns `OnSurface` and weight 600, others stay `OnSurfaceVariant`. The navigation bar (compact) uses the same pill, 64 × 32; there the compose button floats over the timeline only, since elsewhere it would cover rows.
- **Lists** (chats, friends, devices, Me's links) are **grouped**: rows on one raised `Card` (`Large` radius). A row is at least 56 px tall: avatar or icon, a title, optional supporting text, and a trailing element. A row that opens something ends with a **chevron**. Secondary or destructive actions on a row (unfriend, block) go in a **"More" menu (⋯)**, never as a row of text buttons.
- **Forms** label their fields above them (`LabelLarge`, `OnSurfaceVariant`), not only with a placeholder, which disappears once there's text.
- **Gate screens** (onboarding, unlock, the §3.7 prompts) are one raised card (`ExtraLarge` radius), centred, at most 560 wide; on compact the card fills the window without its edges. The welcome and unlock screens show the app's icon.
- **The timeline starts with a "What's new?" bar** (your avatar and a rounded prompt), which opens the composer.
- **Writing a line** (a comment, a chat message) uses a rounded field (`Pill`) with a filled round send button.
- **"Older posts"** shows only while there may be more.

---

## 6. Components

BitBook uses **one component set**. Screens and plugin UI (§11) compose these, and nothing else.

| Component | Material 3 basis | Notes |
|---|---|---|
| **Post card** | Elevated card (`Large` radius) | Avatar, author (`TitleMedium`), then one quiet line under the author: relative time · the **audience** (a people icon and its name; tapping or hovering says who can see it), then a row with a **heart** (gives your ❤; filled when it's there, and the next tap takes it back) and the **comments** (count), body (`BodyLarge`, Markdown), media block (§7), actions (react, comment, more). Edited posts show "edited". |
| **Media block** | Card content | 1 item: full width. 2–4 items: grid. More than 4: grid with a "+N" overlay. Aspect ratio preserved. |
| **Composer** | Full-screen dialog (compact) or side sheet (expanded) | Text field, attachments row, **audience selector** (required, defaults to the last used), post button |
| **Audience selector** | Chips (single select) | "Friends", "Close friends", …, with the member count, which opens the member list |
| **Chat bubble** | Surface container shapes | Own messages use `PrimaryContainer`, the other person's use `Card`. Timestamps are grouped. |
| **Avatar** | Circular image (`Full` radius) | The person's profile photo once it's in the folder, else their initials on their own colour (`Person1`–`6`). One per person (`AvatarView`), so a new photo shows everywhere at once (TODO 5.18). |
| **Sync indicator** | A small status pill plus a sheet | Quiet in the top bar: `SurfaceContainerHigh`, `OnSurfaceVariant`; a warning turns it `TertiaryContainer`. States: synced ✓ / syncing ⟳ with progress / offline ⚠ / no relay ⚠ (§8) |
| **Connection badge** | Small icon | Direct or relayed, per friend and per transfer |
| **Snackbar** | Snackbar (`InverseSurface`) | Short events: "3 new posts", "Posted", "Download failed. Retry." |
| **Progress** | Linear (per media), circular (per action) | Always with a label when longer than 2 seconds: "1.3 GB of 4 GB · from Anna, Ben" |
| **Dialog** | Basic dialog (`ExtraLarge` radius) | Confirmations, consent (plugins, device pairing) |
| **Empty state** | Illustration-free: icon, one line, one action | For example "No posts yet. Invite a friend face to face." |
| **List item** | Material list item | Friends, devices, plugins, settings |
| **QR panel** | Card | Shows an invite or pairing QR code, the 6-digit confirmation code, the expiry countdown and "copy link" |

---

## 7. Media

### 7.1 States of every attachment

Every attachment, whether image, audio or video, moves through visible states. They map to the media policy (SPEC §14) and the sync protocol (SPEC §8.4).

| State | What the user sees | Action |
|---|---|---|
| **Not downloaded** (over the auto-download limit) | Thumbnail (or waveform placeholder for audio), size, duration | "Download (1.2 GB)" |
| **Downloading** | Thumbnail with a linear progress bar and label ("42% · from Anna") | Pause, cancel |
| **Verifying** | Progress bar in an indeterminate state, "Verifying…" | none |
| **Ready** | The playable media (§7.2–7.4) | Play; open a document in the system's program for it; **show in its folder** anything that could be a program (`OpenRules` lists what may be opened, everything else is only shown) |
| **Failed** | Thumbnail, `ErrorContainer` label, reason ("No friend with this file is online") | Retry |

A post's **text always appears first** (SPEC §8.4). Media never blocks reading.

### 7.2 Images

- Shown inline in the media block. Tapping one opens the **media viewer**: a full-window `Scrim`, swipe or arrow keys between items, pinch or scroll to zoom, and actions to download or save.
- EXIF orientation is honoured. The viewer never shows location metadata.

### 7.3 Video (in-app playback)

- **Inline player** in the card: the poster frame (thumbnail) with a centred play button. **There's no autoplay**, and nothing plays until the user taps.
- **Controls** are drawn by BitBook in Material style, **over** the video: play and pause, a seek bar with buffered and played ranges, elapsed and total time, volume and mute, and fullscreen. They auto-hide after 3 seconds of inactivity while playing.
- **Fullscreen** uses the media viewer. Keyboard: Space (play or pause), ← → (seek 5 s), ↑ ↓ (volume), M (mute), F (fullscreen), Esc (exit).
- **Playback starts only once the file is fully downloaded and verified** in v1.0. Playing while downloading is a post-1.0 idea (analysis §7.12).
- **One player at a time:** starting a video pauses any other media.

### 7.4 Audio (in-app playback)

- An inline **audio bar**: play and pause, a seek bar, and elapsed and total time. The title comes from the file name or tags.
- It keeps playing while the user scrolls. A slim **mini player** stays at the bottom (compact) or in the supporting pane (large) until playback stops.
- The same keyboard shortcuts as video.

### 7.5 Media engine: **libmpv** (V13, decided 2026-09-25, ADR-0012)

Avalonia has no built-in media playback. V13 ([docs/validation/V13.md](docs/validation/V13.md)) measured both candidates in Avalonia 12 (ADR-0012):

| | **libmpv** (render API) | **LibVLC** (LibVLCSharp) |
|---|---|---|
| Quality and formats | Excellent (FFmpeg + libplacebo) | Excellent |
| Drawing inside our UI | ✅ Renders on the GPU into **our** surface (verified), so the Material controls overlay the video cleanly | The Avalonia control uses a native window, so there are **no overlays**. Frame callbacks into an Avalonia bitmap work (verified), but **force software decoding and CPU copies** |
| Cost (V13, this machine) | 35% of a core at 1080p30, 102% at 4K60 (`profile=fast`) | 61% at 1080p30, 269% at 4K60 |
| Avalonia 12 | Our own thin P/Invoke wrapper (about 40 functions). The community package `HanumanInstitute.LibMpv.Avalonia` (MIT) supports Avalonia 12 and serves as a reference. | `LibVLCSharp.Avalonia` 3.10.1 targets Avalonia **11.3** |
| License | GPL-2.0-or-later (compatible with GPL-3.0-or-later) | LGPL-2.1+ (compatible) |
| Android later | ✅ (mpv-android builds) | ✅ (LibVLCSharp supports Android) |
| Packaging for Windows and macOS | Our own builds (`packaging/media/`, TODO 4.6b) | ✅ Official VideoLAN NuGet packages |
| On the dev machine | ✅ `libmpv.so.2` (mpv 0.41, conda env `bitbook-tools`) | ✅ system libVLC 3.0.23 (`libvlc.so.5`) |

**Architecture, whichever engine wins:**
- `BitBook.App` defines **`IMediaPlayer`** and **`IMediaEngine`**: load, play, pause, seek, volume, a state stream and a frame surface. It never references an engine.
- The engine lives in a separate project, `BitBook.Media.Mpv` or `BitBook.Media.Vlc`, and each platform head registers it.
- This keeps the shared UI platform-neutral (ADR-0007) and lets the engine be swapped later.

---

## 8. Sync, connection and privacy UX

- **Sync indicator** (top bar): quiet ✓ when synced. When syncing, ⟳ with an optional progress ring. It opens the **sync sheet**:
  - per-friend "last synced" times
  - active transfers, with sources and direct or relayed badges
  - queued downloads
- **Warnings are banners**, never modal:
  - "No relay set up: friends outside your network can't reach you" (action: set up a relay)
  - "Disk almost full: old media will be removed" (action: settings)
  - "This device's keys are in use on another machine" (SPEC §3.7, action: re-key or revoke). **This one is urgent: it stops publishing, and the banner uses `ErrorContainer`.**
- **Audience is always visible:** the badge on every post, and a required choice in the composer. Tapping the badge lists who can see the post.
- **Verification failures:** quarantined content never appears in the timeline. A "1 item failed verification" entry shows in the sync sheet, with details.

---

## 9. Screens

| Screen | Key content | Notes |
|---|---|---|
| **Onboarding** | Three paths: **Create identity** · **Add this device** (show pairing QR + 6-digit code) · **Restore** (24-word phrase) → passphrase (with one line under it: the passphrase protects the keys, not the files, so turn on the system's disk encryption, THREAT_MODEL A9) → **relay setup** (one line says most people can skip it, as a friend's relay is picked up when they become friends; "Continue" with an `https://` address, or "Not now": then the shell's "No relay" warning stays until one is added in Settings) → "**Are you at home?** Trust this network so your devices and visiting friends can find each other" (optional, SPEC §10.1) → first invite | Show the recovery phrase once, then confirm three random words |
| **Timeline** | Chronological post cards, "new posts" pill, pull or refresh | No algorithmic ordering, and no "suggested" content |
| **Post detail** | Post, all media, comments and reactions; 👍 and 😂 are switches like the heart, outlined when yours is there | Detail pane on expanded layouts |
| **Compose** | §6 Composer | Draft autosave (local) |
| **Chats** | Conversation list, then the conversation | List and detail on expanded layouts |
| **Friends** | Friends list, pending requests (approve or reject), **Add friend** (show my QR, or scan with the webcam / paste a link / open a QR image), audiences | Face to face first, and the copy says so |
| **Me** | Profile (edit; the photo, centred above the name, with **Add a photo** / **Change photo** and **Remove photo**: re-encoded small, without its location data), **Your BitBook ID** (selectable, with a line saying it isn't an invite) and **Invite a friend** beside it (opens the invite as the detail), **Devices** (list, roles, last seen, pair (as a normal device, an always-on node, or a storage device that keeps only encrypted copies it can't read), revoke, re-key, and **Primary** with "Make primary", SPEC §3.2.1; these ask for the passphrase, or, on a device that doesn't keep the identity key, for the recovery phrase in a masked field with one line saying it's used once and not kept; changes made on other devices show "waiting for your primary device" until it's online), **Settings** (**This computer**: start at sign-in, a switch that applies at once and shows only where the platform has it; then theme mode, retention, disk cap, media policy, network and relays, plugins, export). **Network → Local discovery:** "On trusted networks (recommended)" · "Always" · "Off", plus "This network: trusted / not trusted — [Trust this network]" and the list of trusted networks (remove). | |
| **Plugins** | Installed list, details, **consent dialog** (requested permissions, author and signature, hash, GPL license, **confinement level**), grant or revoke. On macOS, a prominent "not sandboxed" warning with an extra confirmation (docs/design/plugin-api.md §8). | Contributions appear where plugins declare them (§11) |

Each screen gets a short spec (states, empty state, errors, compact and expanded wireframes) as it's implemented (TODO 4.4–4.9, 4.17). Those specs are added here, as sub-sections of §9.

### 9.1 Plugins (TODO 4.16, 4.17)

- **Where:** Me → **Plugins** opens the plugins page as the detail (beside the list on expanded and large layouts, over it on compact and medium).
- **Plugins page:** how plugins are confined here (an info banner when sandboxed, an error-coloured banner when not), **Install a plugin…** (a file picker), the installed list (name, version · state, description; a row opens the plugin), the running plugins' **panels**, and their **commands** (the command palette: `[[commands]]` and `command-palette` contributions; a row runs it and its answer shows as a snackbar). Empty state: "No plugins yet. Plugins add to BitBook, with only the permissions you give them."
- **Consent dialog** (before anything is installed): name and version ("Updates version …" for an update), authors, description, the signature ("Signed by …", "Unsigned", or why it doesn't verify, which blocks the install), license, package hash, the confinement banner, and **"It asks to:"** with one check box per permission in plain words (ticked at a first install, each may be unticked; an update ticks only what's granted now, and "new" marks what it adds). Unsigned, not sandboxed, or an update whose author isn't the installed version's (then nothing is ticked): an error-coloured box with the warning and "I understand. Install it anyway.", which must be ticked before **Install** enables.
- **Plugin page:** back to the list, name, version, state (Running, Starting, Turned off, Stopped) and an on/off switch, description, signature, the last error (after a crash or when turned off), **"It may:"** with a switch per permission (a refused change flips back and shows why), its **settings page** if it has one, and **Remove plugin** with an inline confirmation ("Its data moves to the trash in your BitBook folder", emptied after `storage.trash_months`, 6 by default).
- **Panel page:** "From <plugin>", a progress line until the plugin shows something, then its tree. A refused action shows its reason as the page's error.
- **Post actions:** a "Plugins" row of outlined buttons under the reactions on the post page.
- **"via <plugin>"** after the time on a post card, and in a chat bubble's footer, when a plugin wrote it.
- **Plugin notifications** (with the `notifications` permission) show as system notifications and as a snackbar, with the plugin's name first ("Reminders (plugin): …"), so they can't pass for BitBook's own or a friend's.

---

## 10. Accessibility and localization

- **Contrast:** WCAG 2.2 AA at minimum (4.5:1 for text, 3:1 for large text and UI). The generated schemes are verified in V14.
- **Keyboard:** everything is reachable and operable by keyboard, with visible focus rings (`Primary` outline) and a logical tab order. Media shortcuts are in §7.3.
- **Screen readers:** every control has an automation name. Images have alt text: the author can add it in the composer, otherwise it falls back to the file name.
- **Text scaling** up to 200% without clipping. Layouts reflow and don't truncate.
- **Reduced motion** and **high contrast** follow the OS (§3.1, §3.3).
- **Localization-ready:** all strings are in resources, layouts tolerate longer text, and right-to-left languages are supported by the layout system. v1.0 ships English.

---

## 11. Plugin UI contributions

Plugins describe UI as data, and BitBook renders it with **§6 components only** (analysis §9.1). The full schema, placements and limits are in [docs/design/plugin-api.md](docs/design/plugin-api.md) §6. It's limited to:
- text and Markdown
- list items
- buttons (text or tonal)
- chips
- text fields, switches and dropdowns
- progress
- a card container
- a settings page

**Placements:** a plugin panel in the supporting pane or its own destination, an action on a post, a settings page, and a command-palette entry (§9.1 says where each appears). Plugins can't use custom colours, fonts or arbitrary layout, so the app stays consistent and works on every size class. Each node kind maps to one component: panel → title and content, card → `Border.Card`, text → body text (Markdown's emphasis and code marks dropped), list → item rows (tappable when they have an action), button → the button of its style, chip → tonal when selected and outlined otherwise, text field / switch / dropdown → the standard controls with their label, progress → a labelled linear progress bar, settings page → titled sections.

---

## 12. Open items and spikes

| ID | Question | Resolved by |
|---|---|---|
| ~~V13~~ | ✅ **libmpv** (owner confirmed, 2026-09-25): both engines overlay our controls, and libmpv renders on the GPU into our surface with about half the CPU. Windows and macOS runs are deferred to the end (docs/validation/V13.md). | done (ADR-0012 Accepted) |
| ~~V14~~ | ✅ Resolved: the colours pass AA/AAA, and Material.Avalonia is Material 2, so we build a custom Material 3 theme (docs/validation/V14.md, ADR-0013) | done |
| ~~D-UI-1~~ | ✅ The seed colour is the icon's blue, `#1F6FB2` (owner, 2026-12-31). | done |
