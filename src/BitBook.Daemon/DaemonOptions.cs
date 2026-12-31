// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Keys;

namespace BitBook.Daemon;

/// <summary>Where the daemon works, from the command line (<c>--folder</c>, <c>--sidecar</c>) or the defaults.</summary>
/// <param name="Folder">The BitBook folder (default <c>~/BitBook</c>).</param>
/// <param name="RuntimeDirectory">The private directory for the API and sidecar sockets.</param>
/// <param name="SidecarBinary">The <c>bitbook-net</c> executable (default: next to <c>bitbookd</c>).</param>
/// <param name="InstallationIdPath">The installation-ID file for the machine binding (SPEC §3.4).</param>
/// <param name="Kdf">Argon2id parameters for new key files (tests lower them).</param>
public sealed record DaemonOptions(string Folder, string RuntimeDirectory, string SidecarBinary, string InstallationIdPath, KdfSettings Kdf)
{
    /// <summary>
    /// Bind the network only to these <c>ip:port</c> addresses (tests run real sidecars on loopback); empty for the
    /// defaults.
    /// </summary>
    public IReadOnlyList<string> BindAddresses { get; init; } = [];

    /// <summary>
    /// The FFmpeg that makes thumbnails and 1080p copies (TODO 3.1, 3.2), with <c>ffprobe</c> beside it: BitBook's own,
    /// where a package carries it (<see cref="BundledFfmpeg"/>), or <see langword="null"/> for <c>ffmpeg</c> on
    /// <c>PATH</c>.
    /// </summary>
    public string? Ffmpeg { get; init; }

    /// <summary>
    /// Runs as a headless node (<c>--headless</c>, TODO 4.10): unlocks at start when the device key opens unattended
    /// (<c>unlock.mode</c> keyring or plaintext, SPEC §3.4).
    /// </summary>
    public bool Headless { get; init; }

    /// <summary>The daemon's socket.</summary>
    public string SocketPath => DaemonEndpoint.SocketPath(Folder, RuntimeDirectory);

    /// <summary>Reads <c>--folder &lt;path&gt;</c> and <c>--sidecar &lt;path&gt;</c>; everything else takes its default.</summary>
    /// <exception cref="ArgumentException">An unknown option, or an option without a value.</exception>
    public static DaemonOptions FromArgs(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string folder = Environment.GetEnvironmentVariable("BITBOOK_FOLDER") is { Length: > 0 } fromEnv ? fromEnv : DaemonEndpoint.DefaultFolder();
        string sidecar = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bitbook-net.exe" : "bitbook-net");
        bool headless = false;
        for (int i = 0; i < args.Count; i++)
        {
            if (args[i] == "--headless")
            {
                headless = true;
                continue;
            }

            if (args[i] is not ("--folder" or "--sidecar"))
            {
                throw new ArgumentException($"Unknown option {args[i]}.");
            }

            string value = i + 1 < args.Count ? args[i + 1] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--folder":
                    folder = value;
                    break;
                default:
                    sidecar = value;
                    break;
            }

            i++;
        }

        return new DaemonOptions(Path.GetFullPath(folder), DaemonEndpoint.RuntimeDirectory(), sidecar, MachineBinding.DefaultInstallationIdPath(), KdfSettings.Default)
        {
            Headless = headless,
            Ffmpeg = BundledFfmpeg(AppContext.BaseDirectory),
        };
    }

    /// <summary>The FFmpeg in <paramref name="folder"/> (the daemon's own, where packages put it), or <see langword="null"/>.</summary>
    internal static string? BundledFfmpeg(string folder)
    {
        string file = Path.Combine(folder, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        return File.Exists(file) ? file : null;
    }
}
