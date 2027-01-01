// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;

namespace BitBook.App.Services;

/// <summary>
/// The app's top-level window or view, where Avalonia's cross-platform services live (storage, launcher, clipboard).
/// Every head has one, so the services below work on the desktop and on mobile alike.
/// </summary>
public static class AppTopLevel
{
    /// <summary>The main window (desktop) or main view's top level (mobile), once the app shows one.</summary>
    public static TopLevel? Current()
    {
        return Application.Current?.ApplicationLifetime switch
        {
            IClassicDesktopStyleApplicationLifetime desktop => desktop.MainWindow,
            ISingleViewApplicationLifetime single => TopLevel.GetTopLevel(single.MainView),
            _ => null,
        };
    }
}

/// <summary>File and folder pickers through the platform's own dialogs (Avalonia's storage provider).</summary>
/// <param name="topLevel">Finds the top level to open the dialog over.</param>
public sealed class AvaloniaFilePicker(Func<TopLevel?> topLevel) : IFilePicker
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> PickFilesAsync(string title, bool multiple, CancellationToken cancellationToken)
    {
        if (topLevel()?.StorageProvider is not { CanOpen: true } storage)
        {
            return [];
        }

        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = multiple });
        return [.. files.Select(f => f.TryGetLocalPath()).OfType<string>()];
    }

    /// <inheritdoc />
    public async Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken)
    {
        if (topLevel()?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return null;
        }

        IReadOnlyList<IStorageFolder> folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return folders.Count > 0 ? folders[0].TryGetLocalPath() : null;
    }
}

/// <summary>Opens files with the system's default app, and folders (Avalonia's launcher).</summary>
/// <param name="topLevel">Finds the top level.</param>
public sealed class AvaloniaLauncher(Func<TopLevel?> topLevel) : ILauncher
{
    /// <inheritdoc />
    public async Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return OpenRules.MayOpen(path)
            ? topLevel()?.Launcher is { } launcher && File.Exists(path) && await launcher.LaunchFileInfoAsync(new FileInfo(path))
            : await ShowInFolderAsync(path, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> ShowInFolderAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        return topLevel()?.Launcher is { } launcher && new FileInfo(path).Directory is { Exists: true } folder && await launcher.LaunchDirectoryInfoAsync(folder);
    }
}

/// <summary>The system clipboard (Avalonia's).</summary>
/// <param name="topLevel">Finds the top level.</param>
public sealed class AvaloniaClipboard(Func<TopLevel?> topLevel) : IClipboard
{
    /// <inheritdoc />
    public async Task SetTextAsync(string text, CancellationToken cancellationToken)
    {
        if (topLevel()?.Clipboard is { } clipboard)
        {
            await clipboard.SetTextAsync(text);
        }
    }

    /// <inheritdoc />
    public async Task<string?> GetTextAsync(CancellationToken cancellationToken)
    {
        return topLevel()?.Clipboard is { } clipboard ? await clipboard.TryGetTextAsync() : null;
    }
}
