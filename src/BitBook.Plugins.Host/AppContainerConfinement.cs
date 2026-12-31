// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace BitBook.Plugins.Host;

/// <summary>
/// Windows: an AppContainer for each plugin (V12, TODO 5.3), the sandbox Windows gives store apps and browsers use. The
/// process runs as the user but under an identity of its own, derived from its data folder, and with no capabilities:
/// Windows refuses it the network, and every file and pipe that doesn't name that identity. It's named on the plugin's
/// code (read), its data (change), its API pipe (use), and BitBook's .NET runtime (read), nothing else of the user's.
/// Windows starts nothing in a container it doesn't know, so the identity is registered for the user while the plugin runs
/// (<see cref="WindowsProcess.Registration"/>). A job object ends the plugin, and whatever it started, with the daemon.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class AppContainerConfinement : IConfinement
{
    /// <summary>What every store app and AppContainer is: programs in <c>Program Files</c> are readable to it already.</summary>
    private static readonly SecurityIdentifier AllPackages = new("S-1-15-2-1");

    /// <inheritdoc />
    public ConfinementLevel Level { get; } = new(true, "Sandboxed: can't read your files or use the internet");

    /// <inheritdoc />
    public string? Identity(PluginLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        return Sid(launch).Value;
    }

    /// <inheritdoc />
    public PluginProcess Start(PluginLaunch launch)
    {
        ArgumentNullException.ThrowIfNull(launch);
        if (!Path.IsPathFullyQualified(launch.Dotnet))
        {
            throw new InvalidOperationException("The .NET host to run the plugin with wasn't found.");
        }

        string name = Name(launch);
        SecurityIdentifier sid = WindowsProcess.AppContainerSid(name);
        try
        {
            Grant(Path.GetDirectoryName(launch.Dotnet)!, sid, FileSystemRights.ReadAndExecute, orAllPackages: true);
            Grant(launch.Code, sid, FileSystemRights.ReadAndExecute);
            Grant(launch.Data, sid, FileSystemRights.Modify);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or NotSupportedException or IdentityNotMappedException)
        {
            // For example a BitBook folder on a stick without access rights (FAT): never run it unconfined instead.
            throw new InvalidOperationException($"The plugin's sandbox can't be set up here: {e.Message}", e);
        }

        AnonymousPipeServerStream input = new(PipeDirection.Out, HandleInheritability.Inheritable);
        AnonymousPipeServerStream output = new(PipeDirection.In, HandleInheritability.Inheritable);
        AnonymousPipeServerStream error = new(PipeDirection.In, HandleInheritability.Inheritable);
        WindowsProcess.Registration? registration = null;
        WindowsProcess.Job? job = null;
        try
        {
            registration = new WindowsProcess.Registration(name);
            job = new WindowsProcess.Job();
            Process process = WindowsProcess.Start(new WindowsProcess.Launch(
                launch.Dotnet,
                ["exec", Path.Combine(launch.Code, launch.Entry), "--bitbook-socket", launch.Socket, "--bitbook-data", launch.Data],
                Environment(launch.Data),
                launch.Data,
                sid,
                job,
                input.ClientSafePipeHandle,
                output.ClientSafePipeHandle,
                error.ClientSafePipeHandle));
            input.DisposeLocalCopyOfClientHandle();
            output.DisposeLocalCopyOfClientHandle();
            error.DisposeLocalCopyOfClientHandle();
            UTF8Encoding utf8 = new(encoderShouldEmitUTF8Identifier: false);
            return new PluginProcess(process, new StreamWriter(input, utf8) { AutoFlush = true }, new StreamReader(output, utf8), new StreamReader(error, utf8), new Guard(job, registration));
        }
        catch
        {
            job?.Dispose();
            registration?.Dispose();
            input.Dispose();
            output.Dispose();
            error.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The plugin's own identity: an AppContainer SID from its data folder's path, so two BitBook folders with the same
    /// plugin give it two, and the same plugin keeps its own.
    /// </summary>
    private static SecurityIdentifier Sid(PluginLaunch launch) => WindowsProcess.AppContainerSid(Name(launch));

    private static string Name(PluginLaunch launch)
    {
        string data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(launch.Data)).ToUpperInvariant();
        return "BitBook.Plugin." + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(data)))[..32];
    }

    /// <summary>What .NET needs and nothing of the user's: no paths, names or secrets from the daemon's environment.</summary>
    private static SortedDictionary<string, string> Environment(string data)
    {
        return new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows),
            ["LOCALAPPDATA"] = data, // Windows starts nothing in a container without one
            ["TEMP"] = data,
            ["TMP"] = data,
            ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1",
            ["DOTNET_NOLOGO"] = "1",
            ["DOTNET_EnableDiagnostics"] = "0", // its pipe for debuggers can't be made in an AppContainer
        };
    }

    /// <summary>Lets <paramref name="sid"/> use a folder and what's in it, unless it may already.</summary>
    private static void Grant(string directory, SecurityIdentifier sid, FileSystemRights rights, bool orAllPackages = false)
    {
        const InheritanceFlags Everything = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        DirectoryInfo folder = new(directory);
        DirectorySecurity security = folder.GetAccessControl(AccessControlSections.Access);
        bool granted = security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier)).OfType<FileSystemAccessRule>().Any(r =>
            r.AccessControlType == AccessControlType.Allow && (r.IdentityReference.Equals(sid) || (orAllPackages && r.IdentityReference.Equals(AllPackages)))
            && (r.FileSystemRights & rights) == rights && (r.InheritanceFlags & Everything) == Everything && r.PropagationFlags == PropagationFlags.None);
        if (!granted)
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, rights, Everything, PropagationFlags.None, AccessControlType.Allow));
            folder.SetAccessControl(security);
        }
    }

    /// <summary>Ends what still runs, then forgets the container.</summary>
    private sealed class Guard(WindowsProcess.Job job, WindowsProcess.Registration registration) : IDisposable
    {
        public void Dispose()
        {
            job.Dispose();
            registration.Dispose();
        }
    }
}
