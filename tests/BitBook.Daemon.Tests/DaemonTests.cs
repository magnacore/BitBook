// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net.Sockets;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Keys;
using BitBook.Net;
using BitBook.Net.InMemory;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Daemon.Tests;

/// <summary>The daemon host, state machine and API (TODO 2.4), over its real Unix socket (Windows: TODO 2.4b).</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class DaemonTests : IAsyncLifetime
{
    private const string Passphrase = "correct horse battery staple";
    private static readonly KdfSettings FastKdf = new(2, 65536);
    private readonly string _root;
    private readonly List<RunningDaemon> _daemons = [];

    public DaemonTests()
    {
        // Short paths: a Unix socket path has at most ~104 bytes (tests/.run/ is git-ignored).
        DirectoryInfo? repo = new(AppContext.BaseDirectory);
        while (repo is not null && !File.Exists(Path.Combine(repo.FullName, "BitBook.slnx")))
        {
            repo = repo.Parent;
        }

        _root = Path.Combine(repo!.FullName, "tests", ".run", Guid.NewGuid().ToString("N")[..6]);
    }

    private string Folder => Path.Combine(_root, "BitBook");

    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_root);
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
            // Even when a daemon fails to stop, its scratch never piles up.
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task ANewFolderGetsAnIdentityOnceAndItsKeysAreNeverOverwritten()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RunningDaemon daemon = await StartAsync();
        Assert.Equal(DaemonState.NoIdentity, (await daemon.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State);

        InitResponse created = await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase }, cancellationToken: ct);
        Assert.Equal(24, created.RecoveryPhrase.Split(' ').Length);
        Assert.True(RecoveryPhrase.TryParse(created.RecoveryPhrase, out byte[]? seed, out _));
        using (Ed25519KeyPair identity = Ed25519KeyPair.FromSeed(seed))
        {
            Assert.Equal(new IdentityKey(identity.PublicKey).ToString(), created.Identity);
        }

        Assert.Equal(created.Identity + "\n", await File.ReadAllTextAsync(Path.Combine(Folder, "identity", "identity.pub"), ct));
        Assert.True(File.Exists(Path.Combine(Folder, "identity", "identity.key.enc")));
        Assert.True(File.Exists(Path.Combine(Folder, "bitbook.toml")), "a new folder gets the default settings");
        Status status = await daemon.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
        Assert.Equal((DaemonState.Locked, created.Identity, 1u), (status.State, status.Identity, status.ApiVersion));

        byte[] deviceKey = await File.ReadAllBytesAsync(Path.Combine(Folder, "identity", "device-key.enc"), ct);
        RpcException again = await Assert.ThrowsAsync<RpcException>(async () => await daemon.Client.InitAsync(new InitRequest { Passphrase = "other" }, cancellationToken: ct));
        Assert.Equal(StatusCode.AlreadyExists, again.StatusCode);
        Assert.Equal(deviceKey, await File.ReadAllBytesAsync(Path.Combine(Folder, "identity", "device-key.enc"), ct));
    }

    [Fact]
    public async Task UnlockingStartsTheNetworkAsThisDeviceAndLockingStopsIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RunningDaemon daemon = await StartAsync();
        await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase }, cancellationToken: ct);
        using CancellationTokenSource watching = CancellationTokenSource.CreateLinkedTokenSource(ct);
        AsyncServerStreamingCall<DaemonEvent> events = daemon.Client.WatchEvents(new WatchEventsRequest(), cancellationToken: watching.Token);
        await Task.Delay(100, ct);

        RpcException wrong = await Assert.ThrowsAsync<RpcException>(async () => await daemon.Client.UnlockAsync(new UnlockRequest { Passphrase = "wrong" }, cancellationToken: ct));
        Assert.Equal(StatusCode.PermissionDenied, wrong.StatusCode);
        Assert.Null(daemon.Core.Network);

        Status running = await daemon.Client.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }, cancellationToken: ct);
        Assert.Equal(DaemonState.Running, running.State);
        INetworkTransport network = daemon.Core.Network!;
        Assert.Equal(network.LocalEndpoint.ToString(), running.Endpoint);
        Assert.StartsWith("bbe1", running.Endpoint, StringComparison.Ordinal);

        Assert.Equal(DaemonState.Locked, (await daemon.Client.LockAsync(new LockRequest(), cancellationToken: ct)).State);
        Assert.Null(daemon.Core.Network);
        await Assert.ThrowsAsync<NetworkException>(() => network.GetAddressesAsync(ct));

        // The event stream saw every transition.
        List<DaemonState> seen = [];
        while (seen.Count < 3 && await events.ResponseStream.MoveNext(ct))
        {
            if (events.ResponseStream.Current.StatusChanged is Status changed)
            {
                seen.Add(changed.State);
            }
        }

        Assert.Equal([DaemonState.Starting, DaemonState.Running, DaemonState.Locked], seen);
        await watching.CancelAsync();
        events.Dispose();
    }

    [Fact]
    public async Task InvitesCarryThisDeviceAndOutliveARestart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RunningDaemon daemon = await StartAsync();
        await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase }, cancellationToken: ct);
        RpcException locked = await Assert.ThrowsAsync<RpcException>(async () => await daemon.Client.CreateInviteAsync(new CreateInviteRequest { Name = "Alice" }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, locked.StatusCode);

        Status running = await daemon.Client.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }, cancellationToken: ct);
        InviteInfo info = await daemon.Client.CreateInviteAsync(new CreateInviteRequest { Name = "Alice", ValidSeconds = 3600 }, cancellationToken: ct);
        Assert.True(BitBook.Core.Invites.Invite.TryParseUri(info.Uri, out BitBook.Core.Invites.Invite? invite, out string? error), error);
        Assert.Equal((running.Identity, running.Endpoint, "Alice"), (invite.Identity.ToString(), invite.Endpoints.Single().ToString(), invite.Name));
        Assert.Equal(info.Token, invite.TokenText);
        Assert.NotEmpty(invite.Addresses);

        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await daemon.Client.CreateInviteAsync(new CreateInviteRequest { Name = "" }, cancellationToken: ct))).StatusCode);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await daemon.Client.CreateInviteAsync(new CreateInviteRequest { Name = "A", ValidSeconds = 10 }, cancellationToken: ct))).StatusCode);

        // Outstanding invites outlive a daemon restart; a revoked one is gone.
        InviteInfo second = await daemon.Client.CreateInviteAsync(new CreateInviteRequest { Name = "Alice" }, cancellationToken: ct);
        await daemon.DisposeAsync();
        _daemons.Remove(daemon);
        RunningDaemon restarted = await StartAsync();
        Assert.Equal(2, (await restarted.Client.ListInvitesAsync(new ListInvitesRequest(), cancellationToken: ct)).Invites.Count);
        Assert.True((await restarted.Client.RevokeInviteAsync(new RevokeInviteRequest { Token = second.Token }, cancellationToken: ct)).Revoked);
        Assert.Equal([info.Token], (await restarted.Client.ListInvitesAsync(new ListInvitesRequest(), cancellationToken: ct)).Invites.Select(i => i.Token));
    }

    [Fact]
    public async Task AnOfflineIdentityLeavesOnlyThePassphraseProtectedDeviceKey()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RunningDaemon daemon = await StartAsync();
        await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase, IdentityOffline = true }, cancellationToken: ct);
        Assert.False(File.Exists(Path.Combine(Folder, "identity", "identity.key.enc")), "the identity key isn't stored");
        Assert.True(KeyFiles.TryReadDeviceKeyHeader(await File.ReadAllBytesAsync(Path.Combine(Folder, "identity", "device-key.enc"), ct), out string? algorithm, out _, out _));
        Assert.Equal("argon2id", algorithm);
        Assert.Equal(DaemonState.Running, (await daemon.Client.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }, cancellationToken: ct)).State);
    }

    [Fact]
    public async Task AFolderFromAnotherComputerStaysLocked()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RunningDaemon daemon = await StartAsync();
        await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase }, cancellationToken: ct);
        await daemon.DisposeAsync();
        _daemons.Remove(daemon);

        // The same folder under another installation ID: as if copied to another computer or user account.
        RunningDaemon elsewhere = await StartAsync(installationId: "elsewhere");
        RpcException refused = await Assert.ThrowsAsync<RpcException>(async () => await elsewhere.Client.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }, cancellationToken: ct));
        Assert.Equal(StatusCode.FailedPrecondition, refused.StatusCode);
        Status status = await elsewhere.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
        Assert.Equal(DaemonState.MovedOrCopied, status.State);
        Assert.Contains("moved or copied", status.Problem, StringComparison.Ordinal);
        Assert.Null(elsewhere.Core.Network);
    }

    [Fact]
    public async Task OnlyOneDaemonRunsPerFolder()
    {
        RunningDaemon first = await StartAsync();
        InvalidOperationException second = Assert.Throws<InvalidOperationException>(() => Build());
        Assert.Contains("already running", second.Message, StringComparison.Ordinal);

        // Control: once the first stops, the folder is free.
        await first.DisposeAsync();
        _daemons.Remove(first);
        await StartAsync();
    }

    [Fact]
    public async Task TheSocketIsPrivateAndShutdownStopsTheDaemon()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RunningDaemon daemon = await StartAsync();
        string socket = daemon.Options.SocketPath;
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(socket));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(socket)!));

        await daemon.Client.ShutdownAsync(new ShutdownRequest(), cancellationToken: ct);
        Assert.True(daemon.App.Lifetime.ApplicationStopping.IsCancellationRequested);
        await daemon.App.WaitForShutdownAsync(ct);
        Assert.False(File.Exists(socket), "the socket is removed when the daemon stops");
    }

    [Fact]
    public async Task AnInvalidSettingsFileKeepsTheNetworkOff()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Directory.CreateDirectory(Folder);
        await File.WriteAllTextAsync(Path.Combine(Folder, "bitbook.toml"), "[retention]\nmonths = 0\n", ct);
        RunningDaemon daemon = await StartAsync();
        Status status = await daemon.Client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
        Assert.Equal(DaemonState.Failed, status.State);
        Assert.Contains("retention.months", status.Problem, StringComparison.Ordinal);
        await Assert.ThrowsAsync<RpcException>(async () => await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase }, cancellationToken: ct));
        Assert.Equal("[retention]\nmonths = 0\n", await File.ReadAllTextAsync(Path.Combine(Folder, "bitbook.toml"), ct));
    }

    [Fact]
    public async Task WithTheRealSidecarUnlockRunsItAndLockStopsIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        DirectoryInfo repo = new(_root);
        while (!File.Exists(Path.Combine(repo.FullName, "BitBook.slnx")))
        {
            repo = repo.Parent!;
        }

        string binary = Path.Combine(repo.FullName, "native", "bitbook-net", "target", "debug", "bitbook-net");
        DaemonOptions options = new(Folder, Path.Combine(_root, "r"), binary, Path.Combine(_root, "here.id"), FastKdf);
        WebApplication app = DaemonHost.Build(options, services => services.AddSingleton<INetworkFactory>(sp =>
            new SidecarNetworkFactory(options, sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>())));
        await app.StartAsync(ct);
        RunningDaemon daemon = new(app);
        _daemons.Add(daemon);

        // A new folder has no bitbook.toml: write one that keeps the test on loopback (no DHT, no mDNS).
        Directory.CreateDirectory(Folder);
        await daemon.Client.InitAsync(new InitRequest { Passphrase = Passphrase }, cancellationToken: ct);
        await File.WriteAllTextAsync(Path.Combine(Folder, "bitbook.toml"), "[network]\ndht = false\nmdns = \"off\"\n", ct);
        await daemon.DisposeAsync();
        _daemons.Remove(daemon);
        app = DaemonHost.Build(options, services => services.AddSingleton<INetworkFactory>(sp =>
            new SidecarNetworkFactory(options, sp.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>())));
        await app.StartAsync(ct);
        daemon = new RunningDaemon(app);
        _daemons.Add(daemon);

        Status running = await daemon.Client.UnlockAsync(new UnlockRequest { Passphrase = Passphrase }, cancellationToken: ct);
        Assert.Equal(DaemonState.Running, running.State);
        string own = Path.GetDirectoryName(options.SocketPath)!;
        Assert.Single(Directory.GetFiles(own, "net-*.sock"));

        await daemon.Client.LockAsync(new LockRequest(), cancellationToken: ct);
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (Directory.GetFiles(own, "net-*.sock").Length > 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50, ct);
        }

        Assert.Empty(Directory.GetFiles(own, "net-*.sock"));
    }

    private WebApplication Build(string installationId = "here", INetworkFactory? network = null)
    {
        DaemonOptions options = new(Folder, Path.Combine(_root, "r"), "bitbook-net", Path.Combine(_root, $"{installationId}.id"), FastKdf);
        InMemoryNetwork memory = new();
        return DaemonHost.Build(options, services => services.AddSingleton(network ?? new InMemoryNetworkFactory(memory, Folder)));
    }

    private async Task<RunningDaemon> StartAsync(string installationId = "here")
    {
        WebApplication app = Build(installationId);
        await app.StartAsync(TestContext.Current.CancellationToken);
        RunningDaemon daemon = new(app);
        _daemons.Add(daemon);
        return daemon;
    }

    /// <summary>The in-memory network, with the endpoint the device key derives (as the sidecar would).</summary>
    private sealed class InMemoryNetworkFactory(InMemoryNetwork network, string folder) : INetworkFactory
    {
        public INetworkTransport Create(ReadOnlySpan<byte> endpointSeed)
        {
            using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(endpointSeed);
            return network.CreateTransport(folder, Path.Combine(folder, ".local", "staging"), new EndpointKey(endpoint.PublicKey));
        }
    }

    /// <summary>A started daemon and a client on its socket.</summary>
    private sealed class RunningDaemon : IAsyncDisposable
    {
        private readonly GrpcChannel _channel;
        private bool _disposed;

        public RunningDaemon(WebApplication app)
        {
            App = app;
            Options = app.Services.GetRequiredService<DaemonOptions>();
            Core = app.Services.GetRequiredService<DaemonCore>();
            string socket = Options.SocketPath;
            SocketsHttpHandler handler = new()
            {
                ConnectCallback = async (_, token) =>
                {
                    Socket unix = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await unix.ConnectAsync(new UnixDomainSocketEndPoint(socket), token);
                    return new NetworkStream(unix, ownsSocket: true);
                },
            };
            _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });
            Client = new Contracts.Daemon.V1.Daemon.DaemonClient(_channel);
        }

        public WebApplication App { get; }

        public DaemonOptions Options { get; }

        public DaemonCore Core { get; }

        public Contracts.Daemon.V1.Daemon.DaemonClient Client { get; }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _channel.Dispose();
            await App.StopAsync();
            // The container disposes the core (stopping the network) and the folder lock.
            await App.DisposeAsync();
        }
    }
}

/// <summary>The daemon's command line.</summary>
public sealed class DaemonOptionsTests
{
    [Fact]
    public void FolderAndSidecarAreReadAndAnythingElseIsRefused()
    {
        DaemonOptions options = DaemonOptions.FromArgs(["--folder", "/x/Book", "--sidecar", "/opt/bn"]);
        Assert.Equal(("/x/Book", "/opt/bn"), (options.Folder, options.SidecarBinary));
        Assert.EndsWith("api.sock", options.SocketPath, StringComparison.Ordinal);
        Assert.Contains("Unknown option --bogus", Assert.Throws<ArgumentException>(() => DaemonOptions.FromArgs(["--bogus"])).Message, StringComparison.Ordinal);
        Assert.Contains("needs a value", Assert.Throws<ArgumentException>(() => DaemonOptions.FromArgs(["--folder"])).Message, StringComparison.Ordinal);
    }
}
