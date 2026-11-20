// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Cli;
using BitBook.Daemon.Tests;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>Plugins from the command line (TODO 4.14, 4.17), against real daemons running a real sample plugin.</summary>
public sealed partial class CliTests
{
    private const string Importer = "org.bitbook.samples.mastodon-import";
    private static readonly string[] PublicAudience = ["https://www.w3.org/ns/activitystreams#Public"];

    [Fact]
    public async Task APluginIsInstalledRunAndRemovedFromTheCommandLineAndItsPostsReachFriends()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status _, RunningDaemon bob, Status _) = await _world.BefriendAsync(ct);
        string a = Folder(alice);
        string b = Folder(bob);

        // Alice's Mastodon archive, where the importer can see it.
        string archive = Path.Combine(a, ".local", "plugins-data", Importer, "import");
        Directory.CreateDirectory(archive);
        await File.WriteAllTextAsync(Path.Combine(archive, "outbox.json"), JsonSerializer.Serialize(new
        {
            orderedItems = new[]
            {
                new { type = "Create", @object = new { id = "https://m.example/s/1", published = "2023-04-05T10:00:00Z", content = "<p>Hello from Mastodon</p>", to = PublicAudience } },
            },
        }), ct);

        // Without consent nothing is installed; with it, the plugin starts in its sandbox.
        Run declined = await RunAsync(a, ["plugin", "install", ImporterPackage()], ct, "n", "n", "n", "n", "n");
        Assert.Equal(ExitCodes.Refused, declined.Code);
        Assert.Contains("Mastodon archive importer 1.0.0", declined.Err, StringComparison.Ordinal);
        Assert.Contains("Post as you to Friends (posts.write:main)", declined.Err, StringComparison.Ordinal);
        Assert.Contains("unsigned", declined.Err, StringComparison.Ordinal);
        Assert.Contains("No plugins installed.", (await RunAsync(a, ["plugin", "list"], ct)).Out, StringComparison.Ordinal);

        Run installed = await RunAsync(a, ["plugin", "install", ImporterPackage(), "--grant", "posts.write:main", "--grant", "commands", "--grant", "ui.contribute", "--yes"], ct);
        Assert.Equal(ExitCodes.Ok, installed.Code);
        Assert.Contains("with posts.write:main, ui.contribute, commands", installed.Out, StringComparison.Ordinal);
        Run list = await RunAsync(a, ["plugin", "list"], ct);
        Assert.Contains("[x] Post as you to Friends (posts.write:main)", list.Out, StringComparison.Ordinal);
        Assert.Contains("[ ] Attach photos and videos (media.write)", list.Out, StringComparison.Ordinal);

        // It runs: its command is offered, and running it posts as Alice, signed by her device, marked as the plugin's.
        await World.EventuallyAsync(async () => (await RunAsync(a, ["plugin", "commands"], ct)).Out.Contains($"Import a Mastodon archive  (bitbook plugin run {Importer} import)", StringComparison.Ordinal), ct, TimeSpan.FromSeconds(60));
        Run imported = await RunAsync(a, ["plugin", "run", Importer, "import", "--field", "media=false"], ct);
        Assert.Equal((ExitCodes.Ok, "Imported 1 posts."), (imported.Code, imported.Out.Trim()));
        await World.EventuallyAsync(async () => (await RunAsync(a, ["timeline"], ct)).Out.Contains("Hello from Mastodon", StringComparison.Ordinal), ct);
        Run timeline = await RunAsync(a, ["timeline"], ct);
        Assert.True(timeline.Out.Contains($"via {Importer}", StringComparison.Ordinal), timeline.Out);
        await World.EventuallyAsync(async () => (await RunAsync(b, ["timeline"], ct)).Out is string theirs
            && theirs.Contains("Hello from Mastodon", StringComparison.Ordinal) && theirs.Contains($"via {Importer}", StringComparison.Ordinal), ct);

        // Taking the permission back stops it posting; locking stops it; removing it keeps its data in the trash.
        Assert.Equal(ExitCodes.Ok, (await RunAsync(a, ["plugin", "revoke", Importer, "posts.write:main"], ct)).Code);
        await File.WriteAllTextAsync(Path.Combine(archive, "outbox.json"), (await File.ReadAllTextAsync(Path.Combine(archive, "outbox.json"), ct)).Replace("s/1", "s/2", StringComparison.Ordinal), ct);
        await World.EventuallyAsync(async () => (await RunAsync(a, ["plugin", "run", Importer, "import"], ct)) is { Code: ExitCodes.Refused } refused && refused.Out.Contains("wasn't granted posts.write:main", StringComparison.Ordinal), ct);
        Assert.Equal(ExitCodes.Refused, (await RunAsync(a, ["plugin", "grant", Importer, "friends.read"], ct)).Code);
        Assert.Equal(ExitCodes.Ok, (await RunAsync(a, ["lock"], ct)).Code);
        Assert.Contains("  stopped", (await RunAsync(a, ["plugin", "list"], ct)).Out, StringComparison.Ordinal);
        Assert.Contains("Unlock first", (await RunAsync(a, ["plugin", "run", Importer, "import"], ct)).Err, StringComparison.Ordinal);
        Assert.Contains("State: running", (await RunAsync(a, ["unlock"], ct, Passphrase)).Out, StringComparison.Ordinal);
        Assert.Contains("Removed. 0 plugins left.", (await RunAsync(a, ["plugin", "remove", Importer], ct, "y")).Out, StringComparison.Ordinal);
        Assert.Single(Directory.GetDirectories(Path.Combine(a, ".local", "trash"), $"plugin-{Importer}-*"));
    }

    /// <summary>The importer's package, as its build packed it.</summary>
    private static string ImporterPackage()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
        return Path.Combine(TestHost.RepoRoot(), "plugins", "samples", "MastodonImporter", "bin", configuration, "net10.0", "MastodonImporter.bbplugin");
    }
}
