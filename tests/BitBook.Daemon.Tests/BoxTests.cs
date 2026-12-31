// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.Core.Formats;
using BitBook.Core.Settings;
using BitBook.Daemon.Box;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Daemon.Tests;

/// <summary>A box's folder and how it keeps its places running (TODO 5.10a), with daemons that only pretend.</summary>
public sealed class BoxTests : IDisposable
{
    private static readonly BoxTimings Quick = new(TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5));
    private readonly string _root = TestHost.NewScratch();
    private readonly FakeLauncher _launcher = new();

    private BoxFolder Folder => new(_root, TimeProvider.System);

    public BoxTests()
    {
        Directory.CreateDirectory(_root);
        Folder.Prepare();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("Asha", true)]
    [InlineData("Asha's box", false)]
    [InlineData("Émile 2", true)]
    [InlineData("a_b-c", true)]
    [InlineData("", false)]
    [InlineData(" Asha", false)]
    [InlineData("Asha ", false)]
    [InlineData("..", false)]
    [InlineData("a/b", false)]
    [InlineData("a\\b", false)]
    [InlineData("a\nb", false)]
    [InlineData("12345678901234567890123456789012345678901", false)]
    public void APlacesNameIsAPlainFolderName(string name, bool allowed)
    {
        Assert.Equal(allowed, BoxFolder.NameProblem(name) is null);
    }

    [Fact]
    public async Task ANewPlaceStartsWithTheBoxsSettingsAndUnlocksByItself()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string settings = Path.Combine(_root, "bitbook.toml");
        await File.WriteAllTextAsync(settings, (await File.ReadAllTextAsync(settings, ct)).Replace("disk_cap_gb = 50", "disk_cap_gb = 7", StringComparison.Ordinal), ct);
        await using Supervised box = await StartAsync(ct);

        PlaceInfo asha = await box.Supervisor.AddAsync("Asha", ct);

        Assert.Equal(Path.Combine(_root, "places", "Asha"), asha.Folder);
        Assert.True(SettingsFile.TryParse(await File.ReadAllTextAsync(Path.Combine(asha.Folder, "bitbook.toml"), ct), out BitBookSettings? read, out _, out _));
        Assert.Equal((UnlockMode.Plaintext, 7), (read.Unlock.Mode, read.Storage.DiskCapGb));
        await EventuallyAsync(() => _launcher.Starts("Asha") == 1, ct);

        // Asked again, by any spelling of the name, it's the same place, and nothing is started twice.
        Assert.Equal(asha.Folder, (await box.Supervisor.AddAsync("asha", ct)).Folder);
        Assert.Equal("Asha", Assert.Single(await box.Supervisor.ListAsync(ct)).Name);
        Assert.Equal(1, _launcher.Starts("Asha"));
    }

    [Fact]
    public async Task SettingsThatCantBeUsedAreRefusedAndLeaveNothingBehind()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using Supervised box = await StartAsync(ct);
        await File.WriteAllTextAsync(Path.Combine(_root, "bitbook.toml"), "[storage]\ndisk_cap_gb = -1\n", ct);

        DaemonRefusedException refused = await Assert.ThrowsAsync<DaemonRefusedException>(() => box.Supervisor.AddAsync("Asha", ct));

        Assert.Contains("disk_cap_gb", refused.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateDirectories(Path.Combine(_root, "places")));
        Assert.Empty(await box.Supervisor.ListAsync(ct));
    }

    [Fact]
    public async Task ASettingChangesForEveryPlaceAndForThoseToCome()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using Supervised box = await StartAsync(ct);
        PlaceInfo asha = await box.Supervisor.AddAsync("Asha", ct);
        await box.Supervisor.AddAsync("Ravi", ct);
        await EventuallyAsync(() => _launcher.Starts("Asha") == 1 && _launcher.Starts("Ravi") == 1, ct);
        string own = Path.Combine(asha.Folder, "bitbook.toml");
        await File.WriteAllTextAsync(own, (await File.ReadAllTextAsync(own, ct)).Replace("trash_months = 6", "trash_months = 2", StringComparison.Ordinal), ct);

        SettingValue now = await box.Supervisor.SetSettingAsync("network.relays", new JsonArray([new JsonString("https://relay.example.org")]), ct);

        Assert.Equal("network.relays", now.Key);
        await EventuallyAsync(() => _launcher.Starts("Asha") == 2 && _launcher.Starts("Ravi") == 2, ct);
        Assert.True(_launcher.Oldest("Asha").WasStoppedWith(folderThere: true));
        await box.Supervisor.AddAsync("Mira", ct);
        foreach (string name in (string[])["Asha", "Ravi", "Mira"])
        {
            Assert.Equal(["https://relay.example.org"], (await ReadAsync(name, ct)).Network.Relays);
        }

        // Only that one changed.
        Assert.Equal((2, UnlockMode.Plaintext), ((await ReadAsync("Asha", ct)).Storage.TrashMonths, (await ReadAsync("Asha", ct)).Unlock.Mode));
        Assert.Contains((await box.Supervisor.SettingsAsync(ct)), s => s.Key == "storage.disk_cap_gb");
    }

    [Theory]
    [InlineData("unlock.mode", "passphrase", "isn't a setting of a box")]
    [InlineData("media.max_attachment_mb", "1", "isn't a setting of a box")]
    [InlineData("network.nonsense", "1", "unknown setting")]
    [InlineData("network.mdns", "sometimes", "network.mdns")]
    public async Task ASettingThatIsntTheBoxsOrIsntValidChangesNothing(string key, string value, string why)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using Supervised box = await StartAsync(ct);
        await box.Supervisor.AddAsync("Asha", ct);
        await EventuallyAsync(() => _launcher.Starts("Asha") == 1, ct);
        string before = await File.ReadAllTextAsync(Path.Combine(_root, "bitbook.toml"), ct);

        DaemonRefusedException refused = await Assert.ThrowsAsync<DaemonRefusedException>(() => box.Supervisor.SetSettingAsync(key, new JsonString(value), ct));

        Assert.Equal((DaemonRefusal.InvalidArgument, true), (refused.Kind, refused.Message.Contains(why, StringComparison.Ordinal)));
        Assert.Equal(before, await File.ReadAllTextAsync(Path.Combine(_root, "bitbook.toml"), ct));
        Assert.Equal(1, _launcher.Starts("Asha"));
        Assert.All(await box.Supervisor.SettingsAsync(ct), s => Assert.True(BoxFolder.HasSetting(s.Key), s.Key));
    }

    [Fact]
    public async Task APlaceWithBrokenSettingsOfItsOwnIsNamedAndTheOthersStillChange()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using Supervised box = await StartAsync(ct);
        PlaceInfo asha = await box.Supervisor.AddAsync("Asha", ct);
        await box.Supervisor.AddAsync("Ravi", ct);
        await EventuallyAsync(() => _launcher.Starts("Asha") == 1 && _launcher.Starts("Ravi") == 1, ct);
        await File.WriteAllTextAsync(Path.Combine(asha.Folder, "bitbook.toml"), "[storage\n", ct);

        DaemonRefusedException refused = await Assert.ThrowsAsync<DaemonRefusedException>(() => box.Supervisor.SetSettingAsync("storage.disk_cap_gb", new JsonInt(9), ct));

        Assert.Equal((DaemonRefusal.WrongState, true, false), (refused.Kind, refused.Message.Contains("Asha", StringComparison.Ordinal), refused.Message.Contains("Ravi", StringComparison.Ordinal)));
        Assert.Equal(9, (await ReadAsync("Ravi", ct)).Storage.DiskCapGb);
        await EventuallyAsync(() => _launcher.Starts("Asha") == 2 && _launcher.Starts("Ravi") == 2, ct);
    }

    [Fact]
    public async Task ADaemonThatEndsIsStartedAgainWithoutDisturbingTheOthers()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using Supervised box = await StartAsync(ct);
        await box.Supervisor.AddAsync("Asha", ct);
        await box.Supervisor.AddAsync("Ravi", ct);
        await EventuallyAsync(() => _launcher.Starts("Asha") == 1 && _launcher.Starts("Ravi") == 1, ct);

        _launcher.Newest("Asha").End();
        await EventuallyAsync(() => _launcher.Starts("Asha") == 2, ct);

        // One that can't even be started is tried again too.
        _launcher.Refuses = true;
        _launcher.Newest("Asha").End();
        await EventuallyAsync(() => _launcher.Refusals > 1, ct);
        Assert.False((await box.Supervisor.ListAsync(ct)).Single(p => p.Name == "Asha").Running);
        _launcher.Refuses = false;
        await EventuallyAsync(() => _launcher.Starts("Asha") == 3, ct);

        PlaceInfo ravi = (await box.Supervisor.ListAsync(ct)).Single(p => p.Name == "Ravi");
        Assert.Equal((true, 0, 1), (ravi.Running, ravi.Restarts, _launcher.Starts("Ravi")));
    }

    [Fact]
    public async Task ARemovedPlaceIsStoppedFirstAndItsFolderIsKept()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using Supervised box = await StartAsync(ct);
        PlaceInfo asha = await box.Supervisor.AddAsync("Asha", ct);
        await File.WriteAllTextAsync(Path.Combine(asha.Folder, "kept.txt"), "kept", ct);
        await EventuallyAsync(() => _launcher.Starts("Asha") == 1, ct);

        string movedTo = await box.Supervisor.RemoveAsync("asha", ct);

        Assert.True(_launcher.Newest("Asha").WasStoppedWith(folderThere: true));
        Assert.False(Directory.Exists(asha.Folder));
        Assert.StartsWith(Path.Combine(_root, "removed", "Asha-"), movedTo, StringComparison.Ordinal);
        Assert.Equal("kept", await File.ReadAllTextAsync(Path.Combine(movedTo, "kept.txt"), ct));
        Assert.Empty(await box.Supervisor.ListAsync(ct));
        Assert.Equal(DaemonRefusal.NotFound, (await Assert.ThrowsAsync<DaemonRefusedException>(() => box.Supervisor.RemoveAsync("Asha", ct))).Kind);

        // The name is free again, with a new folder.
        await box.Supervisor.AddAsync("Asha", ct);
        Assert.False(File.Exists(Path.Combine(asha.Folder, "kept.txt")));
    }

    [Fact]
    public async Task TheBoxStartsWithThePlacesItHasAndStopsThemWithItself()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        await using (Supervised first = await StartAsync(ct))
        {
            await first.Supervisor.AddAsync("Asha", ct);
            await first.Supervisor.AddAsync("Ravi", ct);
            await EventuallyAsync(() => _launcher.Starts("Asha") == 1 && _launcher.Starts("Ravi") == 1, ct);
        }

        Assert.True(_launcher.Newest("Asha").WasStoppedWith(folderThere: true));
        Assert.True(_launcher.Newest("Ravi").WasStoppedWith(folderThere: true));

        await using Supervised second = await StartAsync(ct);
        await EventuallyAsync(() => _launcher.Starts("Asha") == 2 && _launcher.Starts("Ravi") == 2, ct);
        Assert.Equal(["Asha", "Ravi"], (await second.Supervisor.ListAsync(ct)).Select(p => p.Name));
    }

    [Fact]
    public void ABitBookFolderIsNeverUsedAsABox()
    {
        string folder = Path.Combine(_root, "mine");
        Directory.CreateDirectory(Path.Combine(folder, "feeds"));

        Assert.Contains("a folder of its own", Assert.Throws<InvalidOperationException>(() => BoxHost.Build(new BoxOptions(folder, Path.Combine(_root, "r")))).Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(folder, "places")));
    }

    private async Task<BitBookSettings> ReadAsync(string place, CancellationToken ct)
    {
        Assert.True(SettingsFile.TryParse(await File.ReadAllTextAsync(Path.Combine(_root, "places", place, "bitbook.toml"), ct), out BitBookSettings? settings, out _, out _));
        return settings;
    }

    private async Task<Supervised> StartAsync(CancellationToken ct)
    {
        BoxSupervisor supervisor = new(Folder, _launcher, Quick, TimeProvider.System, NullLogger<BoxSupervisor>.Instance);
        await supervisor.StartAsync(ct);
        return new Supervised(supervisor);
    }

    private static async Task EventuallyAsync(Func<bool> condition, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the condition never became true");
            await Task.Delay(10, ct);
        }
    }

    private sealed class Supervised(BoxSupervisor supervisor) : IAsyncDisposable
    {
        public BoxSupervisor Supervisor { get; } = supervisor;

        public async ValueTask DisposeAsync()
        {
            await Supervisor.StopAsync(CancellationToken.None);
            Supervisor.Dispose();
        }
    }

    private sealed class FakeLauncher : IPlaceLauncher
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<FakeProcess>> _started = new(StringComparer.Ordinal);
        private int _refusals;

        public volatile bool Refuses;

        public int Refusals => Volatile.Read(ref _refusals);

        public int Starts(string name) => _started.TryGetValue(name, out ConcurrentQueue<FakeProcess>? all) ? all.Count : 0;

        public FakeProcess Newest(string name) => _started[name].Last();

        public FakeProcess Oldest(string name) => _started[name].First();

        public IPlaceProcess Start(string folder, Action<string> log)
        {
            if (Refuses)
            {
                Interlocked.Increment(ref _refusals);
                throw new System.ComponentModel.Win32Exception("no such program");
            }

            FakeProcess process = new(folder);
            _started.GetOrAdd(Path.GetFileName(folder), _ => []).Enqueue(process);
            return process;
        }
    }

    private sealed class FakeProcess(string folder) : IPlaceProcess
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool? _folderThere;

        public int Id => 0;

        public Task Exited => _ended.Task;

        public void End() => _ended.TrySetResult();

        public bool WasStoppedWith(bool folderThere) => _folderThere == folderThere;

        public Task StopAsync(TimeSpan patience)
        {
            _folderThere = Directory.Exists(folder);
            End();
            return Task.CompletedTask;
        }

        public void Dispose()
        {
        }
    }
}
