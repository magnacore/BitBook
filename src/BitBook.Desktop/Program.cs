// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia;
using BitBook.App;
using BitBook.App.Services;
using BitBook.Contracts;

namespace BitBook.Desktop;

/// <summary>
/// Entry point of the BitBook desktop app: <c>BitBook [--folder &lt;path&gt;]</c>. With <c>--background</c> it only starts the
/// folder's daemon and ends: what Windows runs at sign-in (<see cref="StartAtSignIn"/>).
/// </summary>
internal static class Program
{
    /// <summary>Starts the desktop app. Nothing may touch Avalonia before this runs.</summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>The process exit code.</returns>
    [STAThread]
    public static int Main(string[] args)
    {
        string folder = FolderFrom(args) ?? DaemonEndpoint.DefaultFolder();
        if (args.Contains(StartAtSignIn.BackgroundArgument))
        {
            return new DaemonLauncher(folder).Start() ? 0 : 1;
        }

        BitBookApplication.CreateServices = () => Services(folder);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, lifetime => lifetime.Startup += (_, _) => Tray.Show(lifetime));
    }

    /// <summary>Configures the Avalonia application. It's also used by the XAML previewer.</summary>
    /// <returns>The configured application builder.</returns>
    public static AppBuilder BuildAvaloniaApp()
    {
        return AppBuilder.Configure<BitBookApplication>()
            .UsePlatformDetect()
            // The window class the .desktop file names (StartupWMClass): the taskbar shows the app's icon by it, and
            // Avalonia's default is the program's name, BitBook.Desktop.
            .With(new X11PlatformOptions { WmClass = "BitBook" })
            .WithInterFont()
            .LogToTrace();
    }

    /// <summary>The value of <c>--folder</c>, if given.</summary>
    public static string? FolderFrom(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        int i = args.ToList().IndexOf("--folder");
        return i >= 0 && i + 1 < args.Count ? args[i + 1] : null;
    }

    private static PlatformServices Services(string folder)
    {
        DaemonLauncher launcher = new(folder);
        StartAtSignIn? atSignIn = StartAtSignIn.ForThisComputer(folder);
        atSignIn?.Refresh();
        Func<Avalonia.Controls.TopLevel?> top = AppTopLevel.Current;
        return new PlatformServices(
            new DaemonConnection(DaemonChannel.ForFolder(folder), launcher.StartAsync),
            new WebcamQrScanner(),
            new AvaloniaFilePicker(top),
            new DesktopNotifications(),
            new DesktopBackgroundSync(),
            new DesktopFolder(folder),
            new AvaloniaLauncher(top),
            new AvaloniaClipboard(top))
        {
            // In-app audio and video when libmpv is there (next to the app, or BITBOOK_LIBMPV); otherwise the system's player.
            Media = new Media.Mpv.MpvEngine(),
            SignIn = atSignIn,
        };
    }
}
