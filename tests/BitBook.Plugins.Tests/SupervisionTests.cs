// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using BitBook.Contracts.Plugin.V1;
using BitBook.Plugins.Host;
using BitBook.Plugins.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Plugins.Tests;

/// <summary>
/// The plugin host with real plugin processes (TODO 4.14, 4.19): the misbehaving test plugin installed from its
/// package and run as BitBook runs it, confined by bubblewrap where it's installed. A plugin that crashes, hangs or tries
/// to leave its sandbox never affects the host (this test process); after three crashes it's turned off.
/// </summary>
public sealed class SupervisionTests : IAsyncLifetime
{
    private const string Id = "org.bitbook.test.misbehaving";

    private static readonly PluginTimings Fast = new([TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(300)], TimeSpan.FromMinutes(10), 3, TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20));

    private readonly string _folder = PluginFixtures.NewScratch();
    private readonly FakeBitBook _bitbook = new();
    private readonly IConfinement _confinement = Confinement.ForThisMachine();
    private PluginManager _plugins = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync()
    {
        _plugins = new PluginManager(_folder, _folder, _bitbook, _confinement, TimeProvider.System, NullLogger<PluginManager>.Instance, Fast);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _plugins.DisposeAsync();
        Directory.Delete(_folder, recursive: true);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task InstallNeedsTheSameFileOnlyAskedPermissionsAndConfirmation()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string package = PluginFixtures.Package("test/Misbehaving");
        PluginPreview preview = _plugins.Preview(package);
        Assert.Equal(Id, preview.Manifest.Id);
        Assert.Equal(SignatureState.None, preview.Signature.State);

        InvalidOperationException changed = await Assert.ThrowsAsync<InvalidOperationException>(() => _plugins.InstallAsync(package, "blake3:" + new string('0', 64), [], confirmed: true, ct));
        Assert.Contains("changed since it was shown", changed.Message, StringComparison.Ordinal);
        InvalidOperationException unasked = await Assert.ThrowsAsync<InvalidOperationException>(() => _plugins.InstallAsync(package, preview.PackageHash, ["friends.read"], confirmed: true, ct));
        Assert.Contains("isn't a permission this plugin asks for", unasked.Message, StringComparison.Ordinal);

        // Unsigned: never without the extra confirmation.
        await Assert.ThrowsAsync<InvalidOperationException>(() => _plugins.InstallAsync(package, preview.PackageHash, [], confirmed: false, ct));
        Assert.Empty(_plugins.List());

        PluginStatus installed = await _plugins.InstallAsync(package, preview.PackageHash, ["commands"], confirmed: true, ct);
        Assert.Equal(["commands"], installed.Installed.Granted);
        Assert.True(File.Exists(Path.Combine(_folder, ".local", "plugins", Id, "1.0.0", "lib", "Misbehaving.dll")));
        Assert.Equal("stopped", installed.State);
    }

    /// <summary>An AppImage is mounted under <c>/tmp</c>, with the .NET its plugins run on (TODO 5.43).</summary>
    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task APluginStartsWhenItsRuntimeIsUnderTmp()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Assert.SkipUnless(_confinement is BubblewrapConfinement && Path.GetTempPath().StartsWith("/tmp/", StringComparison.Ordinal), "Needs bubblewrap, and temporary files under /tmp.");
        DirectoryInfo mount = Directory.CreateTempSubdirectory("bbt-");
        try
        {
            string data = Directory.CreateDirectory(Path.Combine(_folder, "data")).FullName;
            string code = Directory.CreateDirectory(Path.Combine(_folder, "code")).FullName;
            string socket = Path.Combine(_folder, "s");
            await File.WriteAllTextAsync(socket, string.Empty, ct);

            // Stands in for the .NET host.
            string dotnet = Path.Combine(mount.FullName, "dotnet");
            await File.WriteAllTextAsync(dotnet, "#!/bin/sh\necho started; ls /tmp\n", ct);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(dotnet, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            }

            using PluginProcess plugin = _confinement.Start(new PluginLaunch(dotnet, code, "lib/P.dll", data, socket));
            string[] said = (await plugin.Output.ReadToEndAsync(ct)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            string problems = await plugin.Error.ReadToEndAsync(ct);
            Assert.True(said is ["started", _], $"{string.Join(' ', said)} {problems}");
        }
        finally
        {
            mount.Delete(recursive: true);
        }
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task APluginRunsConfinedToItsCodeDataAndSocket()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Patient: Windows doesn't refuse a sandboxed plugin's connection, it lets it wait, and the plugin with it.
        await _plugins.DisposeAsync();
        _plugins = new PluginManager(_folder, _folder, _bitbook, _confinement, TimeProvider.System, NullLogger<PluginManager>.Instance, Fast with { HealthTimeout = TimeSpan.FromSeconds(20) });
        await InstallAndStartAsync(["timeline.read", "commands"]);
        string secret = Path.Combine(_folder, "outside.txt");
        await File.WriteAllTextAsync(secret, "the user's file", ct);
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();

        InvokeResult probe = await InvokeAsync("probe", new() { ["path"] = secret, ["port"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Dictionary<string, string> found = JsonSerializer.Deserialize<Dictionary<string, string>>(probe.Message)!;
        Assert.Equal("allowed", found["writeData"]);
        Assert.True(File.Exists(Path.Combine(_folder, ".local", "plugins-data", Id, "mine.txt")));
        if (_confinement.Level.Sandboxed)
        {
            Assert.Equal("denied", found["read"]);
            Assert.Equal("denied", found["connect"]);
            Assert.False(listener.Pending(), "the plugin's connection arrived");
            Assert.Equal("denied", found["writeCode"]);
            Assert.True(int.Parse(found["environment"], System.Globalization.CultureInfo.InvariantCulture) <= 8, $"environment: {found["environment"]} variables");
            Assert.False(File.Exists(Path.Combine(_folder, ".local", "plugins", Id, "1.0.0", "lib", "planted.txt")));
        }
        else
        {
            // Without bubblewrap the OS doesn't confine it, and the consent dialog says so.
            Assert.False(_confinement.Level.Sandboxed);
            Assert.Equal("allowed", found["read"]);
        }
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task APluginOnlyGetsWhatTheUserGranted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Not a test of hang detection: a patient health check, so a busy machine (stress runs) can't restart the plugin
        // while it floods.
        await _plugins.DisposeAsync();
        _plugins = new PluginManager(_folder, _folder, _bitbook, _confinement, TimeProvider.System, NullLogger<PluginManager>.Instance, Fast with { HealthTimeout = TimeSpan.FromSeconds(20) });
        Post users = _bitbook.AddPost(_bitbook.Identity, "the user's own post");
        await InstallAndStartAsync(["posts.write:main", "ui.contribute", "commands"]);

        Assert.Equal("PermissionDenied", (await InvokeAsync("try", new() { ["call"] = "chats" })).Message);
        Assert.Equal("PermissionDenied", (await InvokeAsync("try", new() { ["call"] = "friends" })).Message);
        Assert.Equal("PermissionDenied", (await InvokeAsync("try", new() { ["call"] = "post-elsewhere" })).Message);
        Assert.Equal("PermissionDenied", (await InvokeAsync("try", new() { ["call"] = "upload" })).Message);
        Assert.Equal("PermissionDenied", (await InvokeAsync("try", new() { ["call"] = "edit", ["id"] = users.Id })).Message);
        Assert.Equal("PermissionDenied", (await InvokeAsync("try", new() { ["call"] = "delete", ["id"] = users.Id })).Message);
        Assert.Equal("InvalidArgument", (await InvokeAsync("try", new() { ["call"] = "undeclared-ui" })).Message);
        Assert.Equal("InvalidArgument", (await InvokeAsync("try", new() { ["call"] = "bad-tree" })).Message);
        Assert.Equal($"posted {PluginLimits.PostsPerHour}, then ResourceExhausted", (await InvokeAsync("flood")).Message);

        // Ending and starting again doesn't give it another sixty.
        await _plugins.InvokeAsync(Id, new Invoke { Command = "crash" }, ct);
        await WaitAnswersAsync();
        Assert.Equal("posted 0, then ResourceExhausted", (await InvokeAsync("flood")).Message);

        Assert.Equal("the user's own post", Assert.Single(_bitbook.Posts, p => p.Id == users.Id).Body);
        Assert.All(_bitbook.Posts.Where(p => p.Id != users.Id), p => Assert.Equal(Id + "/1.0.0", p.Generator));
        string log = await File.ReadAllTextAsync(Path.Combine(_folder, ".local", "logs", "plugins.log"), ct);
        Assert.Contains($"{Id} installed 1.0.0", log, StringComparison.Ordinal);
        Assert.Contains($"{Id} posted ", log, StringComparison.Ordinal);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task WhatAPluginPrintsNeitherFillsTheMemoryNorTheLog()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;

        // Patient, as above: printing 13 MB can take a busy machine longer than the 2 seconds a silent plugin gets here.
        await _plugins.DisposeAsync();
        _plugins = new PluginManager(_folder, _folder, _bitbook, _confinement, TimeProvider.System, NullLogger<PluginManager>.Instance, Fast with { HealthTimeout = TimeSpan.FromSeconds(20) });
        await InstallAndStartAsync(["commands"]);
        Assert.Equal("shouted", (await InvokeAsync("shout")).Message);
        string log = Path.Combine(_folder, ".local", "logs", "plugins.log");
        await PluginFixtures.EventuallyAsync(() => Log().Contains("says more than is logged", StringComparison.Ordinal), what: "the host to stop logging it");
        string[] lines = await File.ReadAllLinesAsync(log, ct);
        Assert.InRange(lines.Length, PluginLimits.LinesPerMinute, PluginLimits.LinesPerMinute + 50);
        Assert.All(lines, l => Assert.InRange(l.Length, 1, 700));
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task ACrashedPluginRestartsAndIsTurnedOffAfterThreeCrashes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallAndStartAsync(["commands"]);
        for (int crash = 1; crash <= 2; crash++)
        {
            InvokeResult crashed = await _plugins.InvokeAsync(Id, new Invoke { Command = "crash" }, ct);
            Assert.False(crashed.Ok);
            await WaitAnswersAsync();
            Assert.Equal("running", _plugins.Status(Id)!.State);
        }

        await _plugins.InvokeAsync(Id, new Invoke { Command = "crash" }, ct);
        await PluginFixtures.EventuallyAsync(() => _plugins.Status(Id)!.State == "disabled", what: "the plugin turned off");
        PluginStatus off = _plugins.Status(Id)!;
        Assert.False(off.Installed.Enabled);
        Assert.StartsWith("It crashed 3 times in 10 minutes.", off.LastError, StringComparison.Ordinal);
        // The notification follows the saved state and a log line (TurnOff), so it may come a moment after "disabled".
        await PluginFixtures.EventuallyAsync(
            () => _bitbook.Notifications.Any(n => n.PluginId == Id && n.Title == "Misbehaving test plugin was turned off"), what: "the turned-off notification");
        Assert.Empty(_plugins.Contributions().Commands);

        // The user may turn it on again.
        await _plugins.SetEnabledAsync(Id, true, ct);
        await WaitAnswersAsync();
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task APluginThatStopsAnsweringIsRestarted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallAndStartAsync(["commands"]);
        Task<InvokeResult> hanging = _plugins.InvokeAsync(Id, new Invoke { Command = "hang" }, ct);
        InvokeResult answer = await hanging;
        Assert.False(answer.Ok);
        await WaitAnswersAsync();
        Assert.Equal("running", _plugins.Status(Id)!.State);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task APluginThatCrashesAtStartIsTurnedOff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string data = Path.Combine(_folder, ".local", "plugins-data", Id);
        Directory.CreateDirectory(data);
        await File.WriteAllTextAsync(Path.Combine(data, "crash-on-start"), string.Empty, ct);
        string package = PluginFixtures.Package("test/Misbehaving");
        await _plugins.InstallAsync(package, _plugins.Preview(package).PackageHash, ["commands"], confirmed: true, ct);
        await _plugins.StartAllAsync(ct);
        await PluginFixtures.EventuallyAsync(() => _plugins.Status(Id)!.State == "disabled", what: "the plugin turned off");
        await PluginFixtures.EventuallyAsync(() => _bitbook.Notifications.Count > 0, what: "the notification");
        Assert.Single(_bitbook.Notifications);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task RemovingAPluginStopsItDeletesItsCodeAndKeepsItsDataInTheTrash()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallAndStartAsync(["commands"]);
        await InvokeAsync("probe");
        await _plugins.RemoveAsync(Id, ct);
        Assert.Empty(_plugins.List());
        Assert.False(Directory.Exists(Path.Combine(_folder, ".local", "plugins", Id)));
        Assert.False(Directory.Exists(Path.Combine(_folder, ".local", "plugins-data", Id)));
        string kept = Assert.Single(Directory.GetDirectories(Path.Combine(_folder, ".local", "trash"), $"plugin-{Id}-*"));
        Assert.True(File.Exists(Path.Combine(kept, "mine.txt")));
        Assert.Empty(Directory.GetFiles(_folder, "p-*.sock"));
        Assert.False((await _plugins.InvokeAsync(Id, new Invoke { Command = "echo" }, ct)).Ok);
    }

    [Fact(Timeout = PluginFixtures.TestTimeout)]
    public async Task GrantsChangeWhileItRuns()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await InstallAndStartAsync(["commands"]);
        Assert.Equal("PermissionDenied", (await InvokeAsync("try", new() { ["call"] = "chats" })).Message);
        await _plugins.SetGrantAsync(Id, "chats.read", granted: true, ct);
        await WaitAnswersAsync();
        Assert.Equal("OK", (await InvokeAsync("try", new() { ["call"] = "chats" })).Message);
        await _plugins.SetGrantAsync(Id, "chats.read", granted: false, ct);
        await WaitAnswersAsync();
        Assert.Equal("PermissionDenied", (await InvokeAsync("try", new() { ["call"] = "chats" })).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _plugins.SetGrantAsync(Id, "friends.read", granted: true, ct));
    }

    private async Task InstallAndStartAsync(string[] grants)
    {
        string package = PluginFixtures.Package("test/Misbehaving");
        await _plugins.InstallAsync(package, _plugins.Preview(package).PackageHash, grants, confirmed: true, Ct);
        await _plugins.StartAllAsync(Ct);
        await WaitAnswersAsync();
    }

    /// <summary>Waits until the plugin (re)started and answers.</summary>
    private async Task WaitAnswersAsync()
    {
        DateTime end = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!(await _plugins.InvokeAsync(Id, new Invoke { Command = "echo" }, Ct)).Ok)
        {
            Assert.True(DateTime.UtcNow < end, $"The plugin didn't answer: {_plugins.Status(Id)?.State} {_plugins.Status(Id)?.LastError}\n{Log()}");
            await Task.Delay(50, Ct);
        }
    }

    /// <summary>What the host and the plugin itself said: the only clue where a sandbox refuses something.</summary>
    private string Log()
    {
        string log = Path.Combine(_folder, ".local", "logs", "plugins.log");
        return File.Exists(log) ? File.ReadAllText(log) : "(no log)";
    }

    private async Task<InvokeResult> InvokeAsync(string command, Dictionary<string, string>? args = null)
    {
        Invoke invoke = new() { Command = command };
        foreach (KeyValuePair<string, string> arg in args ?? [])
        {
            invoke.Args[arg.Key] = arg.Value;
        }

        InvokeResult result = await _plugins.InvokeAsync(Id, invoke, Ct);
        Assert.True(result.Ok, $"{result.Message} {_plugins.Status(Id)?.LastError}\n{Log()}");
        return result;
    }
}
