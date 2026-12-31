// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform;
using BitBook.App.Localization;

namespace BitBook.Desktop;

/// <summary>
/// The tray icon (TODO 4.3c): open the window again, or quit the app. Quitting closes only the window: the daemon keeps
/// syncing (stop it with <c>bitbook shutdown</c>).
/// </summary>
internal static class Tray
{
    /// <summary>Adds the tray icon, and gives the window the same icon.</summary>
    public static void Show(IClassicDesktopStyleApplicationLifetime lifetime)
    {
        if (Application.Current is not { } app)
        {
            return;
        }

        if (lifetime.MainWindow is { } window)
        {
            window.Icon = Icon("bitbook.png");
        }

        NativeMenuItem open = new(Strings.OpenBitBook);
        open.Click += (_, _) =>
        {
            if (lifetime.MainWindow is { } w)
            {
                w.Show();
                w.WindowState = WindowState.Normal;
                w.Activate();
            }
        };
        NativeMenuItem quit = new(Strings.Quit);
        quit.Click += (_, _) => lifetime.Shutdown();
        TrayIcon tray = new() { Icon = Icon("bitbook-small.png"), ToolTipText = Strings.AppName, Menu = [open, quit] };
        tray.Clicked += (_, _) => lifetime.MainWindow?.Activate();
        TrayIcon.SetIcons(app, [tray]);
    }

    /// <summary>The app's icon (<c>BitBook.App/Assets</c>): the whole picture for the window, a closer one for the tray.</summary>
    private static WindowIcon Icon(string file)
    {
        using Stream picture = AssetLoader.Open(new Uri($"avares://BitBook.App/Assets/{file}"));
        return new WindowIcon(picture);
    }
}
