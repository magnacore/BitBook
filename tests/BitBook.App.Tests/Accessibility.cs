// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Headless;
using Avalonia.VisualTree;
using BitBook.App.ViewModels;

namespace BitBook.App.Tests;

/// <summary>
/// Accessibility (TODO 4.11, DESIGN.md §10): every control a screen reader stops at has a name, and the app works from
/// the keyboard.
/// </summary>
public static class Accessibility
{
    /// <summary>
    /// Fails if a visible button, toggle, text field, list item or image on the screen has no accessible name: its
    /// <c>AutomationProperties.Name</c>, its text, or (for a text field) its placeholder.
    /// </summary>
    public static void AssertNamed(Window window, string screen)
    {
        ArgumentNullException.ThrowIfNull(window);
        List<string> unnamed = [];
        foreach (Control control in window.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible))
        {
            // A template's own parts (a slider's track buttons) are reached through the control that owns them, which is checked.
            bool needsName = control.TemplatedParent is null && control is Button or ToggleButton or ToggleSwitch or TextBox or ComboBox or Image or ListBoxItem or Slider;
            if (needsName && !HasName(control))
            {
                unnamed.Add($"{control.GetType().Name} in {Ancestor(control)}");
            }
        }

        Assert.True(unnamed.Count == 0, $"{screen}: no accessible name for {string.Join(", ", unnamed.Distinct())}");
    }

    private static bool HasName(Control control)
    {
        if (!string.IsNullOrWhiteSpace(AutomationProperties.GetName(control)))
        {
            return true;
        }

        return control switch
        {
            TextBox box => !string.IsNullOrWhiteSpace(box.PlaceholderText),
            ContentControl { Content: string text } => !string.IsNullOrWhiteSpace(text),
            ContentControl content => content.GetVisualDescendants().OfType<TextBlock>().Any(t => !string.IsNullOrWhiteSpace(t.Text)),
            _ => false,
        };
    }

    private static string Ancestor(Control control)
    {
        return control.GetVisualAncestors().OfType<UserControl>().FirstOrDefault()?.GetType().Name ?? "the window";
    }
}

/// <summary>The keyboard shortcuts (TODO 4.11): Escape, Ctrl+N, Ctrl+1–4.</summary>
public sealed class KeyboardTests
{
    [Fact]
    public Task TheAppWorksFromTheKeyboard()
    {
        return HeadlessUi.RunAsync(() =>
        {
            (ShellViewModel shell, Window window) = LayoutTests.Open(1280, Contracts.Daemon.V1.DaemonState.Running);
            window.KeyPress(Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");
            HeadlessUi.Settle();
            Assert.IsType<ComposeViewModel>(shell.Detail);

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            HeadlessUi.Settle();
            Assert.Null(shell.Detail);

            window.KeyPress(Key.D3, RawInputModifiers.Control, PhysicalKey.Digit3, "3");
            HeadlessUi.Settle();
            Assert.Equal(Destination.Friends, shell.Destination);
            window.KeyPress(Key.D4, RawInputModifiers.Control, PhysicalKey.Digit4, "4");
            HeadlessUi.Settle();
            Assert.IsType<MeViewModel>(shell.Page);
            window.Close();
            return Task.CompletedTask;
        });
    }

    [Fact]
    public Task ShortcutsDoNothingBeforeTheAppShows()
    {
        return HeadlessUi.RunAsync(() =>
        {
            (ShellViewModel shell, Window window) = LayoutTests.Open(720, Contracts.Daemon.V1.DaemonState.Locked);
            window.KeyPress(Key.N, RawInputModifiers.Control, PhysicalKey.N, "n");
            window.KeyPress(Key.D2, RawInputModifiers.Control, PhysicalKey.Digit2, "2");
            HeadlessUi.Settle();
            Assert.Null(shell.Detail);
            Assert.Null(shell.Page);
            Assert.IsType<UnlockViewModel>(shell.Gate);
            window.Close();
            return Task.CompletedTask;
        });
    }
}
