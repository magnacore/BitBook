// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BitBook.Plugins.Host;

/// <summary>How a plugin is confined here (docs/design/plugin-api.md §8, V12).</summary>
/// <param name="Sandboxed">Whether the OS keeps it from the user's files and the network.</param>
/// <param name="Description">What the consent dialog says.</param>
public sealed record ConfinementLevel(bool Sandboxed, string Description);

/// <summary>How a plugin process is started: what it runs, with what arguments, where it may write.</summary>
/// <param name="Dotnet">The .NET host.</param>
/// <param name="Code">The plugin's code directory (read-only to it).</param>
/// <param name="Entry">Its entry assembly, relative to <paramref name="Code"/>.</param>
/// <param name="Data">Its private data directory (the only place it may write).</param>
/// <param name="Socket">Its API socket.</param>
public sealed record PluginLaunch(string Dotnet, string Code, string Entry, string Data, string Socket);

/// <summary>Starts plugins as confined as the OS allows (V12).</summary>
public interface IConfinement
{
    /// <summary>What this machine's confinement is.</summary>
    public ConfinementLevel Level { get; }

    /// <summary>
    /// Who the plugin is to the OS, where that isn't the user: on Windows the identity (SID) of its AppContainer, which its
    /// API pipe must admit. <see langword="null"/> elsewhere.
    /// </summary>
    public string? Identity(PluginLaunch launch) => null;

    /// <summary>Starts the plugin, confined.</summary>
    /// <exception cref="InvalidOperationException">Its confinement can't be set up here: it isn't started.</exception>
    /// <exception cref="System.ComponentModel.Win32Exception">The OS refused to start it.</exception>
    public PluginProcess Start(PluginLaunch launch);
}

/// <summary>A started plugin: its process and the other ends of its three streams.</summary>
/// <param name="process">The process.</param>
/// <param name="input">Writes to its standard input.</param>
/// <param name="output">Reads its standard output.</param>
/// <param name="error">Reads its standard error.</param>
/// <param name="guard">Ends what it left running when disposed, where the OS has such a thing.</param>
public sealed class PluginProcess(Process process, TextWriter input, TextReader output, TextReader error, IDisposable? guard = null) : IDisposable
{
    /// <summary>The process.</summary>
    public Process Process { get; } = process;

    /// <summary>Writes to its standard input.</summary>
    public TextWriter Input { get; } = input;

    /// <summary>Reads its standard output.</summary>
    public TextReader Output { get; } = output;

    /// <summary>Reads its standard error.</summary>
    public TextReader Error { get; } = error;

    /// <summary>Starts an ordinary process whose streams are redirected.</summary>
    internal static PluginProcess Start(ProcessStartInfo start)
    {
        Process process = Process.Start(start) ?? throw new InvalidOperationException("The plugin didn't start.");
        return new PluginProcess(process, process.StandardInput, process.StandardOutput, process.StandardError);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        guard?.Dispose();
        Process.Dispose();
        Output.Dispose();
        Error.Dispose();
    }
}

/// <summary>Which confinement this machine has.</summary>
public static class Confinement
{
    /// <summary>The strongest there is here: AppContainer on Windows, bubblewrap on Linux where it's installed, or none.</summary>
    public static IConfinement ForThisMachine()
    {
        if (OperatingSystem.IsWindows())
        {
            return new AppContainerConfinement();
        }

        return BubblewrapConfinement.Find() is { } bwrap ? new BubblewrapConfinement(bwrap) : new NoConfinement();
    }
}

/// <summary>
/// Linux: bubblewrap (V12): new user, PID, IPC, UTS and network namespaces (no network at all), the system's libraries
/// and .NET read-only, the plugin's code read-only at <c>/plugin</c>, its data at <c>/data</c>, its API socket at
/// <c>/run/bitbook.sock</c>, and nothing else of the user's files.
/// </summary>
/// <param name="bwrap">The bubblewrap binary.</param>
public sealed class BubblewrapConfinement(string bwrap) : IConfinement
{
    /// <summary>The bubblewrap binary, when it's there and usable (not inside Flatpak, where nested bwrap isn't allowed).</summary>
    public static string? Find()
    {
        return OperatingSystem.IsLinux() && !File.Exists("/.flatpak-info") && File.Exists("/usr/bin/bwrap") ? "/usr/bin/bwrap" : null;
    }

    /// <inheritdoc />
    public ConfinementLevel Level { get; } = new(true, "Sandboxed: can't read your files or use the internet");

    /// <inheritdoc />
    public PluginProcess Start(PluginLaunch launch) => PluginProcess.Start(StartInfo(launch));

    private ProcessStartInfo StartInfo(PluginLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ProcessStartInfo start = new(bwrap) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        string dotnetRoot = Path.GetDirectoryName(launch.Dotnet)!;
        List<string> args =
        [
            "--unshare-all", "--die-with-parent", "--new-session", "--clearenv",
            "--setenv", "DOTNET_CLI_TELEMETRY_OPTOUT", "1", "--setenv", "DOTNET_NOLOGO", "1", "--setenv", "HOME", "/data", "--setenv", "DOTNET_ROOT", dotnetRoot,
            "--ro-bind", "/usr", "/usr",

            // Before everything bound over it: an AppImage's runtime is mounted under /tmp, and would be hidden by it.
            "--tmpfs", "/tmp",
        ];
        foreach (string system in new[] { "/lib", "/lib64", "/bin" })
        {
            args.AddRange(IsLink(system) ? ["--symlink", File.ResolveLinkTarget(system, returnFinalTarget: false)!.FullName.TrimStart('/'), system] : ["--ro-bind-try", system, system]);
        }

        if (!dotnetRoot.StartsWith("/usr/", StringComparison.Ordinal))
        {
            args.AddRange(["--ro-bind", dotnetRoot, dotnetRoot]);
        }

        args.AddRange([
            "--ro-bind-try", "/etc/localtime", "/etc/localtime",
            "--ro-bind", launch.Code, "/plugin",
            "--bind", launch.Data, "/data",
            "--bind", launch.Socket, "/run/bitbook.sock",
            "--proc", "/proc", "--dev", "/dev", "--chdir", "/data",
            "--", launch.Dotnet, "exec", "/plugin/" + launch.Entry, "--bitbook-socket", "/run/bitbook.sock", "--bitbook-data", "/data",
        ]);
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        return start;
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;
}

/// <summary>
/// No OS confinement: macOS (owner decision, ADR-0010) and Linux without bubblewrap. The API permissions still apply; the
/// consent dialog says plainly that the OS doesn't confine the plugin, and asks for an extra confirmation.
/// </summary>
public sealed class NoConfinement : IConfinement
{
    /// <inheritdoc />
    public ConfinementLevel Level { get; } = new(false, $"Not sandboxed on {(OperatingSystem.IsMacOS() ? "macOS" : RuntimeInformation.OSDescription)}: this plugin could read your BitBook folder and use the internet. Install it only if you trust the author.");

    /// <inheritdoc />
    public PluginProcess Start(PluginLaunch launch) => PluginProcess.Start(StartInfo(launch));

    private static ProcessStartInfo StartInfo(PluginLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ProcessStartInfo start = new(launch.Dotnet) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = launch.Data };
        foreach (string arg in new[] { "exec", Path.Combine(launch.Code, launch.Entry), "--bitbook-socket", launch.Socket, "--bitbook-data", launch.Data })
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_NOLOGO"] = "1";
        return start;
    }
}
