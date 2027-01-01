---
name: bitbook-gui
description: How BitBook's Avalonia 12 GUI is built and tested (BitBook.App, BitBook.Desktop, tests/BitBook.App.Tests) and the Avalonia 12 traps already hit (bitmap APIs, the image decoder, headless sessions, styles that break text colour). Use before adding or changing a view, view model, theme resource or GUI test.
---

# BitBook GUI (Avalonia 12)

Contract: [src/BitBook.App/AGENTS.md](../../../src/BitBook.App/AGENTS.md). Design: [DESIGN.md](../../../DESIGN.md).

## Adding a screen

Texts: add each to `Localization/Strings.resx` **and** a property line to `Localization/Strings.cs` (`StringsTests` fails on a mismatch); views use `{x:Static l:Strings.Key}`, code `Strings.Key` or `Loc.Format(...)`. Don't use the SDK's typed-resource generation: `dotnet format` (in `build.sh`) doesn't see build-generated classes and reports their `using`s as unnecessary.

1. A view model deriving from `PageViewModel` (takes `PlatformServices`, `IUiThread`; `RunAsync` turns an `RpcException` into `Error`; `LoadAsync` uses `RunLoadAsync`, which also drops an answer older than the one shown, because reloads overlap). Implement `IFollowsEvents` if it reacts to daemon events.
2. A view `Views/<Name>View.axaml` with `x:DataType="vm:<Name>ViewModel"` (compiled bindings are on), and a code-behind that only calls `InitializeComponent()`.
3. Register the pair in `Views/ViewLocator.cs` (a table, no reflection).
4. Only token resources and classes: `{StaticResource PadPage}`, `Classes="TitleMedium"`, `{DynamicResource OnSurfaceVariant}`. `UiRulesTests` fails on `#hex`, literal `FontSize`, or literal brushes outside `Theme/`.
5. Add it to `LayoutTests` (renders at 400/720/1280 px into `layouts/` under the test output), then **look at the PNGs** with the Read tool. That found real defects: raw timestamps, a FAB over the composer, dark text in filled buttons.

## Layout rhythm (DESIGN.md §5.1)

- Page content goes in `Classes="Column"`, never a hand-set `MaxWidth`/`Margin`: the shell's title bar (`ColumnBar`) uses the same column, which is what keeps titles and content on one left edge. Compact insets come from the shell's `Compact` class (`UserControl.Compact :is(Control).Column`), so pages don't need to know the width.
- Optical alignment: an icon button at a column's edge gets a −12 margin on that side (its 48 px target is wider than the 24 px glyph), as the shell's back and close buttons do.
- Look at the dark pictures too (`Dark-*`): `window.RequestedThemeVariant = ThemeVariant.Dark` renders one window dark without touching the app.

## Avalonia 12 traps

- **`UserControl.X` selectors don't match a view** (`ShellView` is its own type): write `:is(UserControl).X`. The phone layout's insets were silently off for two weeks because of it; a style that doesn't match gives no error, so check the picture.
- **Templated controls clip to their bounds** (`Button`, `UserControl`, `ItemsControl`, `ContentControl`), which cuts a `BoxShadow` off square: `Styles.axaml` turns `ClipToBounds` off for them.
- **`PathIcon` stretches a small glyph** to its full size: give every geometry the 24×24 invisible frame (`Theme/Icons.axaml`).
- Fluent's own values (a field's hint colour and opacity) are resources: override them in `Style.Resources`, as setters on the template part lose. `<StaticResource x:Key>` aliases there fail at load; use a brush with a `DynamicResource` colour.
- Attached `RenderOptions` can't be set in a style, only on the element. `x:Int32` can't be a `ConverterParameter`: use an enum and `x:Static`.
- A `Setter` in a comma selector needs a property every matched type shares: split the style.

- **Styles beat the Fluent `ControlTheme`'s state selectors**, whatever their specificity: one `ListBox.Navigation ListBoxItem /template/ ContentPresenter#PART_ContentPresenter` setter clears every selected/pointer-over background Fluent draws.
- **A `MenuFlyout`'s items can bind `$parent[UserControl]`** from a row's `DataTemplate` (checked by opening the menu headless and running the item's command, `LayoutTests.ARowsSecondaryActionsWaitInItsMoreMenuAndWork`): open it with `flyout.ShowAt(button)` and `HeadlessUi.Settle()`.

- **The image decoder throws `NullReferenceException`** (in `Avalonia.Skia.ImmutableBitmap`) on bytes that aren't a picture. Check the signature first: `PictureFormat.IsPicture` / `IsPictureFile`. And the size before decoding: `PictureFormat.CanDecode` (a 41 KB PNG of 12,000×12,000 took 775 MB).
- `Bitmap.CopyPixels` has only the buffer overload `(PixelRect, nint, int bufferSize, int stride)`, in the bitmap's own `Format` (`Rgba8888` or `Bgra8888`): use `Marshal.AllocHGlobal` + `Marshal.Copy` (no `unsafe`).
- `Bitmap.Save(path)` with a quality int is obsolete (warnings are errors): `Save(path, PngBitmapEncoderOptions.Default)`.
- **Don't set `Foreground` in the base `TextBlock` style**: it overrides inheritance, so text inside `Button.Filled` or a banner turns `OnSurface`. Colour comes from the window, and components set their on-colour.
- Clipboard: `clipboard.SetTextAsync(text)` / `TryGetTextAsync()`. Storage: `TopLevel.StorageProvider`, then `TryGetLocalPath()`.
- Commands with a `bool` parameter: `CommandParameter="{x:True}"`. Enum parameters: `{x:Static vm:OnboardingStep.Create}`. Visibility by enum value: `ObjectConverters.Equal` with that `x:Static` as `ConverterParameter`.
- `{Binding !Items.Count}` works as "is empty".
- **`TextBlock.X` selectors don't match `SelectableTextBlock`** (selectors match the exact type): the type scale uses `:is(TextBlock).X`.
- A `Button` wrapping a card or row takes the content's colours only with `Classes="Item"`; `Button.Text` would turn all its text Primary (text inherits).
- **The daemon indexes after it answers**: a comment, edit, profile change or read marker appears a moment later. Pages show it by following `FeedUpdated` (own feeds included, `self` for read markers), not by reloading once after the call.

## Headless tests

- Avalonia.Headless.XUnit 12.1.3 needs xunit.v3 3.x; the repo runs 4.0, so `HeadlessUi` starts one `HeadlessUnitTestSession` (entry type with a static `BuildAvaloniaApp()` using `UseSkia()` and `UseHeadless(new() { UseHeadlessDrawing = false })` so frames can be captured).
- An answer that takes its time: a `FakeDaemon.On` handler may return a `Task<TResponse>`, so a test decides which of two calls is answered last (`LoadOrderTests`).
- Control tests: `HeadlessUi.RunAsync(() => …)`; call `HeadlessUi.Settle()` after changes (runs jobs and render ticks); `window.CaptureRenderedFrame()`.
- **Any test that creates an Avalonia object (a `Control`, even a `Border` from a fake) must run inside `HeadlessUi.RunAsync`**: the first thread to touch Avalonia claims its dispatcher, and other tests then fail at random with "a different thread owns it" (seen under stress with the fake video surface).
- View-model tests need no Avalonia: `TestRig` (a `FakeDaemon` `CallInvoker` answering RPCs by name, `FakeConnection.Set(state)` / `Raise(event)`, `FakePlatform`) and `InlineUiThread`.

## End-to-end GUI tests

`GuiFlowTests` (Integration.Tests) drive the real view models on real daemons. Write the body as `private async Task XAsync(UiLoop ui)` and the fact as `public Task X() => UiLoop.RunAsync(XAsync);` so everything runs on one UI thread, like the app.

## C# gotcha met here

- `"\x89PNG"u8` is **not** byte 0x89: `\x` in a string is a UTF-16 escape of 1–4 hex digits (`\x18f` eats the `f`), then UTF-8 encoded. Use byte collection expressions: `[0x89, 0x50, …]`.
