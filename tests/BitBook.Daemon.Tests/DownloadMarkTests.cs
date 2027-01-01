// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using BitBook.Daemon.Media;

namespace BitBook.Daemon.Tests;

/// <summary>What friends send carries the system's "from elsewhere" mark, where there is one (TODO 5.43).</summary>
public sealed class DownloadMarkTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "marks", Guid.NewGuid().ToString("N")[..8])).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task AMarkedFileKeepsItsBytesAndTheSystemKnowsItCameFromElsewhere()
    {
        string file = Path.Combine(_root, "setup é.exe");
        await File.WriteAllTextAsync(file, "MZ", TestContext.Current.CancellationToken);
        DownloadMark.Set(file);
        Assert.Equal("MZ", await File.ReadAllTextAsync(file, TestContext.Current.CancellationToken));
        Assert.Equal(!OperatingSystem.IsLinux(), IsMarked(file));
        DownloadMark.Set(Path.Combine(_root, "no such file"));
    }

    /// <summary>Whether the system sees the mark on <paramref name="file"/>.</summary>
    internal static bool IsMarked(string file)
    {
        if (OperatingSystem.IsWindows())
        {
            return File.Exists(file + DownloadMark.WindowsStream) && File.ReadAllText(file + DownloadMark.WindowsStream).Contains("ZoneId=3", StringComparison.Ordinal);
        }

        if (!OperatingSystem.IsMacOS())
        {
            return false;
        }

        using Process process = Process.Start(new ProcessStartInfo("/usr/bin/xattr", ["-p", DownloadMark.MacAttribute, file]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        string said = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return said.Contains("BitBook", StringComparison.Ordinal);
    }
}
