// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.App.Services;

/// <summary>Scans an invite or pairing QR code (TODO 4.3b): with a camera where there is one, or from a picture.</summary>
public interface IQrScanner
{
    /// <summary>Whether a camera can be used here (the desktop needs FFmpeg and a webcam).</summary>
    public bool CanScanCamera { get; }

    /// <summary>Looks through the camera until a QR code is found; <see langword="null"/> if cancelled or none is found.</summary>
    public Task<string?> ScanCameraAsync(CancellationToken cancellationToken);

    /// <summary>The QR code in a picture (PNG, JPEG…), or <see langword="null"/> if there's none.</summary>
    public string? Decode(ReadOnlyMemory<byte> image);
}

/// <summary>Picks files to attach, a folder to export to, a picture to read a QR code from.</summary>
public interface IFilePicker
{
    /// <summary>Lets the user pick files; their local paths, or empty if cancelled.</summary>
    public Task<IReadOnlyList<string>> PickFilesAsync(string title, bool multiple, CancellationToken cancellationToken);

    /// <summary>Lets the user pick a folder; its local path, or <see langword="null"/>.</summary>
    public Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken);
}

/// <summary>System notifications ("3 new posts from Anna"), where the platform has them.</summary>
public interface INotifications
{
    /// <summary>Shows a notification. Never throws: a platform without notifications ignores it.</summary>
    public void Show(string title, string body);
}

/// <summary>Keeps syncing while the app isn't in front (a mobile platform's concern; the desktop daemon always runs).</summary>
public interface IBackgroundSync
{
    /// <summary>Asks the platform to keep syncing in the background.</summary>
    public void Enable();
}

/// <summary>
/// Starts BitBook's background service when the user signs in to this computer (TODO 5.7e): off until they turn it on, and
/// this computer's own, not one of the account's shared settings.
/// </summary>
public interface IStartAtSignIn
{
    /// <summary>Whether it's on.</summary>
    public bool IsOn { get; }

    /// <summary>Turns it on or off.</summary>
    /// <exception cref="IOException">It can't be changed here; the message says why.</exception>
    /// <exception cref="UnauthorizedAccessException">The user may not change it.</exception>
    public void Change(bool wanted);
}

/// <summary>Where the BitBook folder is.</summary>
public interface IFolderLocation
{
    /// <summary>The folder this app shows.</summary>
    public string Folder { get; }
}

/// <summary>Opens files and links with the system.</summary>
public interface ILauncher
{
    /// <summary>
    /// Opens a local file (a downloaded attachment) with its default app; one that could be a program is shown in its folder
    /// instead (<see cref="OpenRules"/>).
    /// </summary>
    public Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken);

    /// <summary>Opens the folder a local file is in.</summary>
    public Task<bool> ShowInFolderAsync(string path, CancellationToken cancellationToken);
}

/// <summary>The clipboard.</summary>
public interface IClipboard
{
    /// <summary>Copies text (an invite link).</summary>
    public Task SetTextAsync(string text, CancellationToken cancellationToken);

    /// <summary>The clipboard's text, if any (a pasted invite link).</summary>
    public Task<string?> GetTextAsync(CancellationToken cancellationToken);
}

/// <summary>Every platform service, as a head provides them (one object to pass around).</summary>
/// <param name="Daemon">The daemon connection.</param>
/// <param name="Qr">QR scanning.</param>
/// <param name="Files">File picking.</param>
/// <param name="Notifications">Notifications.</param>
/// <param name="BackgroundSync">Background sync.</param>
/// <param name="Folder">The folder's location.</param>
/// <param name="Launcher">Opening files.</param>
/// <param name="Clipboard">The clipboard.</param>
public sealed record PlatformServices(
    IDaemonConnection Daemon, IQrScanner Qr, IFilePicker Files, INotifications Notifications, IBackgroundSync BackgroundSync, IFolderLocation Folder, ILauncher Launcher, IClipboard Clipboard)
{
    /// <summary>The in-app media engine (TODO 4.6b), if the head has one; without it, media opens in the system's player.</summary>
    public IMediaEngine? Media { get; init; }

    /// <summary>Starting at sign-in, where the platform has it (a desktop).</summary>
    public IStartAtSignIn? SignIn { get; init; }

    /// <summary>What plays now, and requests to show a picture or go fullscreen (one per app, DESIGN.md §7).</summary>
    public ViewModels.MediaHub MediaHub { get; } = new();

    /// <summary>People's avatars, photo or initials, shared by every screen (one per app, TODO 5.18).</summary>
    public ViewModels.Avatars Avatars => _avatars ??= new ViewModels.Avatars(this);

    private ViewModels.Avatars? _avatars;
}
