// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;

namespace BitBook.Daemon.Box;

/// <summary>A place's running daemon.</summary>
internal interface IPlaceProcess : IDisposable
{
    /// <summary>Its process ID.</summary>
    public int Id { get; }

    /// <summary>Completes when the daemon has ended, however it ended.</summary>
    public Task Exited { get; }

    /// <summary>Asks it to stop, waits for it up to <paramref name="patience"/>, then ends it.</summary>
    public Task StopAsync(TimeSpan patience);
}

/// <summary>Starts places' daemons (tests start their own).</summary>
internal interface IPlaceLauncher
{
    /// <summary>Starts the daemon of the BitBook folder <paramref name="folder"/>; its output goes to <paramref name="log"/>, line by line.</summary>
    public IPlaceProcess Start(string folder, Action<string> log);
}

/// <summary>
/// Starts this same program as <c>bitbookd --folder … --headless --supervised</c>. The daemon stops when its standard input
/// ends, so it never outlives the box, even one that was killed (as the sidecar does with its daemon).
/// </summary>
/// <param name="options">Which sidecar the daemons use.</param>
internal sealed class PlaceLauncher(BoxOptions options) : IPlaceLauncher
{
    /// <inheritdoc />
    public IPlaceProcess Start(string folder, Action<string> log)
    {
        ArgumentNullException.ThrowIfNull(log);
        Process process = new() { StartInfo = Command(folder), EnableRaisingEvents = true };
        void Line(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is { Length: > 0 } line)
            {
                log(line);
            }
        }

        process.OutputDataReceived += Line;
        process.ErrorDataReceived += Line;
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return new Running(process);
    }

    private ProcessStartInfo Command(string folder)
    {
        // Installed, bitbookd is a program of its own; from a build it can also run as `dotnet bitbookd.dll`.
        string program = Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bitbookd.exe" : "bitbookd");
        ProcessStartInfo start = new(File.Exists(program) ? program : Environment.ProcessPath ?? "dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = AppContext.BaseDirectory,
        };
        if (!File.Exists(program))
        {
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "bitbookd.dll"));
        }

        foreach (string argument in new[] { "--folder", folder, "--runtime", options.RuntimeDirectory, "--headless", "--supervised" })
        {
            start.ArgumentList.Add(argument);
        }

        if (options.SidecarBinary is { } sidecar)
        {
            start.ArgumentList.Add("--sidecar");
            start.ArgumentList.Add(sidecar);
        }

        return start;
    }

    private sealed class Running(Process process) : IPlaceProcess
    {
        public int Id { get; } = process.Id;

        public Task Exited { get; } = process.WaitForExitAsync();

        public async Task StopAsync(TimeSpan patience)
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It's gone already.
            }

            try
            {
                await Exited.WaitAsync(patience).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                process.Kill(entireProcessTree: true);
                await Exited.ConfigureAwait(false);
            }
        }

        public void Dispose() => process.Dispose();
    }
}
