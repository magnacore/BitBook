// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using BitBook.App.Localization;

namespace BitBook.Desktop;

/// <summary>
/// The tray icon (TODO 4.3c): open the window again, or quit the app. Quitting closes only the window: the daemon keeps
/// syncing (stop it with <c>bitbook stop</c>).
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

        WindowIcon icon = new(Render(app));
        if (lifetime.MainWindow is { } window)
        {
            window.Icon = icon;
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
        TrayIcon tray = new() { Icon = icon, ToolTipText = Strings.AppName, Menu = [open, quit] };
        tray.Clicked += (_, _) => lifetime.MainWindow?.Activate();
        TrayIcon.SetIcons(app, [tray]);
    }

    /// <summary>The icon: the people glyph on a disc of the theme's primary colour (no image asset to ship).</summary>
    private static RenderTargetBitmap Render(Application app)
    {
        IBrush primary = Brush(app, "Primary");
        IBrush onPrimary = Brush(app, "OnPrimary");
        Geometry? glyph = app.TryGetResource("IconPeople", app.ActualThemeVariant, out object? g) ? g as Geometry : null;
        RenderTargetBitmap bitmap = new(new PixelSize(64, 64));
        using DrawingContext context = bitmap.CreateDrawingContext();
        context.DrawEllipse(primary, null, new Rect(0, 0, 64, 64));
        if (glyph is not null)
        {
            using (context.PushTransform(Matrix.CreateScale(1.75, 1.75) * Matrix.CreateTranslation(11, 11)))
            {
                context.DrawGeometry(onPrimary, null, glyph);
            }
        }

        return bitmap;
    }

    private static IBrush Brush(Application app, string key)
    {
        return app.TryGetResource(key, app.ActualThemeVariant, out object? value) && value is IBrush brush ? brush : Brushes.Gray;
    }
}
