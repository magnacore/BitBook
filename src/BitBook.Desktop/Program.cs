// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia;
using BitBook.App;

namespace BitBook.Desktop;

/// <summary>Entry point of the BitBook desktop app.</summary>
internal static class Program
{
    /// <summary>Starts the desktop app. Nothing may touch Avalonia before this runs.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>The process exit code.</returns>
    [STAThread]
    public static int Main(string[] args)
    {
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    /// <summary>Configures the Avalonia application. It's also used by the XAML previewer.</summary>
    /// <returns>The configured application builder.</returns>
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<BitBookApplication>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
    }
}
