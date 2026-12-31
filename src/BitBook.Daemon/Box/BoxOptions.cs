// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;

namespace BitBook.Daemon.Box;

/// <summary>What <c>bitbookd --box</c> works with (TODO 5.10a).</summary>
/// <param name="Folder">The box folder: its settings, <c>places/</c> and <c>removed/</c>.</param>
/// <param name="RuntimeDirectory">The private directory for the API's socket, and for the places' sockets.</param>
/// <param name="SidecarBinary">The <c>bitbook-net</c> each place's daemon starts, or <see langword="null"/> for the one next to <c>bitbookd</c>.</param>
public sealed record BoxOptions(string Folder, string RuntimeDirectory, string? SidecarBinary = null)
{
    /// <summary>The API's socket.</summary>
    public string SocketPath => DaemonEndpoint.SocketPath(Folder, RuntimeDirectory);

    /// <summary>Whether a command line asks for a box.</summary>
    public static bool Asked(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Contains("--box");
    }

    /// <summary>Reads <c>--box &lt;path&gt;</c> and <c>--sidecar &lt;path&gt;</c>.</summary>
    /// <exception cref="ArgumentException">An unknown option, or an option without a value.</exception>
    public static BoxOptions FromArgs(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        string? folder = null;
        string? sidecar = null;
        for (int i = 0; i < args.Count; i += 2)
        {
            string value = i + 1 < args.Count ? args[i + 1] : throw new ArgumentException($"{args[i]} needs a value.");
            switch (args[i])
            {
                case "--box":
                    folder = value;
                    break;
                case "--sidecar":
                    sidecar = Path.GetFullPath(value);
                    break;
                default:
                    throw new ArgumentException($"{args[i]} doesn't go with --box.");
            }
        }

        return new BoxOptions(Path.GetFullPath(folder ?? throw new ArgumentException("--box needs a value.")), DaemonEndpoint.RuntimeDirectory(), sidecar);
    }
}
