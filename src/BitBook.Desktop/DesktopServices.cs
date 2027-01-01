// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using BitBook.App.Services;

namespace BitBook.Desktop;

/// <summary>The folder the desktop app shows: <c>--folder &lt;path&gt;</c>, or <c>~/BitBook</c>.</summary>
/// <param name="folder">The folder's full path.</param>
public sealed class DesktopFolder(string folder) : IFolderLocation
{
    /// <inheritdoc />
    public string Folder { get; } = Path.GetFullPath(folder);
}

/// <summary>Background sync on the desktop: nothing to ask for, the daemon is its own process and keeps running.</summary>
public sealed class DesktopBackgroundSync : IBackgroundSync
{
    /// <inheritdoc />
    public void Enable()
    {
    }
}

/// <summary>
/// OS notifications (TODO 4.3c): <c>notify-send</c> on Linux (freedesktop notifications), <c>osascript</c> on macOS.
/// Windows toasts need the WinRT APIs of a packaged app, so the Windows build shows the in-app snackbar only. Never throws:
/// a missing tool means no notification.
/// </summary>
public sealed class DesktopNotifications : INotifications
{
    private readonly string? _tool = OperatingSystem.IsLinux() ? Executables.Find("notify-send")
        : OperatingSystem.IsMacOS() ? Executables.Find("osascript")
        : null;

    /// <inheritdoc />
    public void Show(string title, string body)
    {
        if (_tool is null)
        {
            return;
        }

        ProcessStartInfo start = new(_tool) { UseShellExecute = false, CreateNoWindow = true };
        if (OperatingSystem.IsMacOS())
        {
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add($"display notification {AppleScriptString(body)} with title {AppleScriptString(title)}");
        }
        else
        {
            foreach (string argument in NotifySendArguments(title, body))
            {
                start.ArgumentList.Add(argument);
            }
        }

        try
        {
            using Process? process = Process.Start(start);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // No notification; the app shows the news anyway.
        }
    }

    /// <summary>
    /// The arguments for <c>notify-send</c>: a title or body that begins with <c>-</c> isn't an option, and the body is text,
    /// not the markup (links, pictures) notification servers understand.
    /// </summary>
    public static IReadOnlyList<string> NotifySendArguments(string title, string body)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(body);
        string text = body.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
        return ["--app-name=BitBook", "--", title, text];
    }

    /// <summary>A text as an AppleScript string literal (quotes and backslashes escaped).</summary>
    public static string AppleScriptString(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return $"\"{text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)}\"";
    }
}

/// <summary>Finds programs: next to the app first, then on <c>PATH</c>.</summary>
public static class Executables
{
    /// <summary>The full path of <paramref name="name"/> (with <c>.exe</c> on Windows), or <see langword="null"/>.</summary>
    public static string? Find(string name, string? besideApp = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        string file = OperatingSystem.IsWindows() ? name + ".exe" : name;
        IEnumerable<string> folders = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(Path.IsPathFullyQualified);
        if (besideApp is not null)
        {
            folders = folders.Prepend(besideApp);
        }

        return folders.Select(f => Path.Combine(f, file)).FirstOrDefault(File.Exists);
    }
}

/// <summary>
/// Starts the folder's daemon when none answers (TODO 4.3c): <c>bitbookd --folder &lt;folder&gt;</c>, found next to the app
/// or on <c>PATH</c>. It runs on its own, so it keeps syncing after the window closes; one daemon per folder, which the
/// daemon itself enforces (its lock), so starting it twice is harmless.
/// </summary>
/// <param name="folder">The folder.</param>
public sealed class DaemonLauncher(string folder)
{
    /// <summary>Starts it; whether a daemon program was found and started.</summary>
    public Task<bool> StartAsync(CancellationToken cancellationToken) => Task.FromResult(Start());

    /// <summary>Starts it; whether a daemon program was found and started.</summary>
    public bool Start()
    {
        string? daemon = Executables.Find("bitbookd", AppContext.BaseDirectory);
        if (daemon is null)
        {
            return false;
        }

        ProcessStartInfo start = new(daemon) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory };
        start.ArgumentList.Add("--folder");
        start.ArgumentList.Add(folder);
        try
        {
            using Process? process = Process.Start(start);
            return process is not null;
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
