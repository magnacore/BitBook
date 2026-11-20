// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Plugins.Abstractions;

namespace BitBook.Plugins.Tests;

/// <summary>Where the tests find the sample plugins and keep their sockets.</summary>
internal static class PluginFixtures
{
    /// <summary>
    /// The most a plugin test may take (ms): a test that waits for a plugin, an event or a stream fails with its name
    /// instead of hanging the run. xUnit cancels the test's token at the limit too.
    /// </summary>
    public const int TestTimeout = 180_000;

    /// <summary>The repository root (where <c>BitBook.slnx</c> is).</summary>
    public static string RepoRoot()
    {
        DirectoryInfo? repo = new(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "BitBook.slnx")))
        {
            repo = repo.Parent;
        }

        return repo!.FullName;
    }

    /// <summary>A new scratch directory under the git-ignored <c>tests/.run/</c>: socket paths are limited to ~104 bytes.</summary>
    public static string NewScratch()
    {
        string path = Path.Combine(RepoRoot(), "tests", ".run", "p" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>The configuration these tests were built in (Debug or Release).</summary>
    public static string Configuration => new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;

    /// <summary>A plugin project's package, as its build packed it (<c>plugins/…/bin/&lt;config&gt;/net10.0/&lt;name&gt;.bbplugin</c>).</summary>
    public static string Package(string project)
    {
        string folder = Path.Combine(RepoRoot(), "plugins", project);
        string path = Path.Combine(folder, "bin", Configuration, "net10.0", Path.GetFileName(project) + ".bbplugin");
        return File.Exists(path) ? path : throw new FileNotFoundException($"Build {project} first.", path);
    }

    /// <summary>A plugin project's manifest.</summary>
    public static PluginManifest Manifest(string project)
    {
        string text = File.ReadAllText(Path.Combine(RepoRoot(), "plugins", project, "plugin.toml"));
        return PluginManifest.TryParse(text, out PluginManifest? manifest, out IReadOnlyList<string> errors)
            ? manifest
            : throw new InvalidOperationException(string.Join("; ", errors));
    }

    /// <summary>Waits until <paramref name="condition"/> holds, or fails after <paramref name="within"/>.</summary>
    public static async Task EventuallyAsync(Func<bool> condition, TimeSpan? within = null, string? what = null)
    {
        DateTime end = DateTime.UtcNow + (within ?? TimeSpan.FromSeconds(30));
        while (!condition())
        {
            if (DateTime.UtcNow > end)
            {
                Assert.Fail($"Timed out waiting for {what ?? "the condition"}.");
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }
}

/// <summary>A clock tests move by hand (timers still run in real time).</summary>
/// <param name="now">Where it starts.</param>
internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
{
    private readonly Lock _gate = new();
    private DateTimeOffset _now = now;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public void Advance(TimeSpan by)
    {
        lock (_gate)
        {
            _now += by;
        }
    }
}
