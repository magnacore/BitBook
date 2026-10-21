// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.Records;
using BitBook.Core.State;
using BitBook.Daemon;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Invites;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Tests;
using BitBook.Daemon.Watching;
using BitBook.Net.InMemory;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using CoreRecord = BitBook.Core.Records.Record;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// People on one in-memory network: real daemons (host, socket, API), each in its own folder under one scratch
/// directory that's deleted afterwards.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
internal sealed class World : IAsyncDisposable
{
    public const string Passphrase = "correct horse battery staple";
    private static readonly KdfSettings FastKdf = new(2, 65536);
    private readonly List<RunningDaemon> _daemons = [];

    public string Root { get; } = TestHost.NewScratch();

    public InMemoryNetwork Network { get; } = new();

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Root);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (RunningDaemon daemon in _daemons)
            {
                await daemon.DisposeAsync();
            }
        }
        finally
        {
            Directory.Delete(Root, recursive: true);
        }
    }

    public async Task<(RunningDaemon Alice, Status AliceStatus, RunningDaemon Bob, Status BobStatus)> BefriendAsync(CancellationToken ct)
    {
        (RunningDaemon alice, Status aliceStatus) = await PersonAsync("alice", "Alice");
        (RunningDaemon bob, Status bobStatus) = await PersonAsync("bob", "Bob");
        InviteInfo invite = await alice.Client.CreateInviteAsync(new CreateInviteRequest(), cancellationToken: ct);
        await bob.Client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = invite.Uri }, cancellationToken: ct);
        Assert.True((await alice.Client.AcceptFriendAsync(new AcceptFriendRequest { Identity = bobStatus.Identity }, cancellationToken: ct)).Delivered);
        return (alice, aliceStatus, bob, bobStatus);
    }

    public async Task<(RunningDaemon Daemon, Status Status)> PersonAsync(string who, string? name, string? deviceName = null, TimeSpan? retry = null)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RunningDaemon daemon = await StartAsync(who, retry);
        await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase, Name = name ?? string.Empty, DeviceName = deviceName ?? string.Empty }, cancellationToken: ct);
        Status status = await daemon.Client.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }, cancellationToken: ct);
        Assert.Equal(DaemonState.Running, status.State);
        return (daemon, status);
    }

    public async Task<RunningDaemon> RestartAsync(RunningDaemon daemon, string who)
    {
        await daemon.DisposeAsync();
        _daemons.Remove(daemon);
        RunningDaemon restarted = await StartAsync(who, null);
        await restarted.Client.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }, cancellationToken: TestContext.Current.CancellationToken);
        return restarted;
    }

    public async Task<RunningDaemon> StartAsync(string who, TimeSpan? retry)
    {
        string folder = Path.Combine(Root, who);
        DaemonOptions options = new(folder, Path.Combine(Root, "r"), "bitbook-net", Path.Combine(Root, $"{who}.id"), FastKdf);
        WebApplication app = DaemonHost.Build(options, services =>
        {
            services.AddSingleton<INetworkFactory>(new InMemoryNetworkFactory(Network, folder));
            services.AddSingleton(sp => new FriendService(
                sp.GetRequiredService<DaemonOptions>(), sp.GetRequiredService<KeyStore>(), sp.GetRequiredService<FeedWriter>(), sp.GetRequiredService<InviteStore>(), sp.GetRequiredService<ContactStore>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<FriendService>>())
            {
                RetryInterval = retry ?? TimeSpan.FromMinutes(1),
            });
            services.AddSingleton(sp => new FolderWatcher(
                sp.GetRequiredService<DaemonOptions>(), sp.GetRequiredService<FeedWriter>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<FolderWatcher>>())
            {
                Quiet = TimeSpan.FromMilliseconds(200),
            });
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        RunningDaemon daemon = new(app);
        _daemons.Add(daemon);
        return daemon;
    }

    public static async Task<AudienceDocument> MainAudienceAsync(RunningDaemon daemon, Status status, CancellationToken ct)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(daemon.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out string? error), error);
        LoadedFeed main = await FeedLoader.LoadAsync(layout, identity, FeedName.Main, devices, null, ct);
        Assert.Empty(main.Problems);
        Assert.True(AudienceDocument.TryParse(await File.ReadAllBytesAsync(layout.FileInFeed(identity, FeedName.Main, "audience.json"), ct), out AudienceDocument? audience, out error), error);
        return audience;
    }

    public static Introduction Introduce(RunningDaemon daemon, Status status)
    {
        IdentityKey identity = IdentityKey.Parse(status.Identity);
        FolderLayout layout = new(daemon.Options.Folder, identity);
        Assert.True(FeedLoader.TryLoadDevices(layout, identity, out DeviceList? devices, out _));
        Assert.True(RecordReader.TryRead(File.ReadAllBytes(layout.FileInFeed(identity, FeedName.Main, "profile.md")), out CoreRecord? profile, out _));
        return new Introduction(devices, (ProfileRecord)profile);
    }

    public static async Task EventuallyAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "the condition never became true");
            await Task.Delay(50, ct);
        }
    }
}
