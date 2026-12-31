// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.Contracts.Sidecar.V1;
using BitBook.Core.Encodings;
using BitBook.Net.Sidecar;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using SidecarApi = BitBook.Contracts.Sidecar.V1.Sidecar;

namespace BitBook.Net.Tests;

/// <summary>The supervisor (TODO 2.3, ADR-0014): handshake, restarts with backoff, and replay into fresh sidecars.</summary>
public sealed class SupervisorTests
{
    private static readonly SupervisorOptions Fast = new(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100), 2, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(40), TimeSpan.FromMinutes(5));
    private static readonly EndpointKey Friend = new(new Key32(Enumerable.Repeat((byte)7, 32).ToArray()));
    private static readonly Key32 Feed = new(Enumerable.Repeat((byte)3, 32).ToArray());
    private static readonly Key32 Topic = new(Enumerable.Repeat((byte)5, 32).ToArray());

    [Fact]
    public void TheHandshakeAcceptsOnlyThisApiAndProtocol()
    {
        Assert.Null(Supervision.CheckVersion(Version()));
        Assert.Contains($"API v{Supervision.ApiVersion + 1}", Supervision.CheckVersion(Version(api: Supervision.ApiVersion + 1)), StringComparison.Ordinal);
        Assert.Contains($"API v{Supervision.ApiVersion - 1}", Supervision.CheckVersion(Version(api: Supervision.ApiVersion - 1)), StringComparison.Ordinal);
        Assert.NotNull(Supervision.CheckVersion(Version(alpn: "bitbook/2")));
        Assert.NotNull(Supervision.CheckVersion(Version(format: 2)));
    }

    [Fact]
    public void BackoffDoublesUpToTheMaximumWithJitter()
    {
        SupervisorOptions options = SupervisorOptions.Default;
        Random random = new(1);
        for (int failures = 0; failures < 12; failures++)
        {
            double expected = Math.Min(Math.Pow(2, failures), 60);
            double seconds = Supervision.Backoff(failures, options, random).TotalSeconds;
            Assert.InRange(seconds, expected * 0.8, expected * 1.2);
        }
    }

    [Fact]
    public async Task AnIncompatibleSidecarIsRefusedAtStart()
    {
        FakeLauncher launcher = new() { Version = Version(api: Supervision.ApiVersion + 1) };
        await using SidecarTransport transport = new(launcher, NullLogger<SidecarTransport>.Instance, Fast);
        await Assert.ThrowsAsync<IncompatibleSidecarException>(() => transport.StartAsync(NetworkOptions.LoopbackOnly, TestContext.Current.CancellationToken));
        Assert.True(launcher.Instances.Single().Disposed, "the refused sidecar is stopped");
    }

    [Fact]
    public async Task ACrashedSidecarIsRestartedAndGetsTheWholeConfigurationAgain()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeLauncher launcher = new();
        await using SidecarTransport transport = new(launcher, NullLogger<SidecarTransport>.Instance, Fast);
        using EventLog events = new(transport);

        // Configuration before the start is kept and applied at start.
        await transport.SetPeersAsync([new Peer(Friend, PeerKind.Peer)], ct);
        await transport.StartAsync(NetworkOptions.LoopbackOnly, ct);
        await transport.SetFeedAccessAsync(Feed, [Friend], ct);
        await transport.JoinTopicAsync(Topic, [Friend], ct);
        await transport.AddAddressHintsAsync(Friend, new AddressHints(["192.0.2.1:1"], null), ct);
        AddedBlob added = await transport.AddFileAsync(Path.Combine(AppContext.BaseDirectory, "x.jpg"), Feed, ct);
        FakeInstance first = launcher.Instances[0];
        Assert.Contains("SetPeers", first.Calls.Keys);

        // The next two launches fail, then one works: the change made while it was down arrives too.
        launcher.FailNext = 2;
        first.Crash();
        await transport.SetRelaysAsync([new Uri("https://relay.example.org")], ct);
        Assert.True(
            await WaitAsync(() => events.Any<NetworkRestarted>(r => r.Restarts == 1), ct),
            $"restarted {transport.Restarts} times, {launcher.FailNext} failures left, {launcher.Instances.Count} started");
        Assert.Equal(1, transport.Restarts);

        FakeInstance second = launcher.Instances[^1];
        Assert.Equal(Friend.Key.Span.ToArray(), Single<SetPeersRequest>(second, "SetPeers").Peers.Single().EndpointId.ToByteArray());
        Assert.Equal(Friend.Key.Span.ToArray(), Single<SetFeedAccessRequest>(second, "SetFeedAccess").EndpointIds.Single().ToByteArray());
        Assert.Contains(added.Hash.Bytes.Span.ToArray(), Single<UpdateFeedBlobsRequest>(second, "UpdateFeedBlobs").Add.Select(h => h.ToByteArray()), new BytesComparer());
        Assert.Equal("https://relay.example.org", Single<SetRelaysRequest>(second, "SetRelays").Relays.Single());
        Assert.Single(second.Calls["JoinTopic"]);
        Assert.Single(second.Calls["AddAddressHints"]);
        Assert.Contains("Events", second.Calls.Keys);
        Assert.Contains("Serve", second.Calls.Keys);

        // The network works again.
        Assert.Equal(added.Hash, (await transport.AddFileAsync(Path.Combine(AppContext.BaseDirectory, "y.jpg"), null, ct)).Hash);
    }

    /// <summary>What a start can throw isn't a closed list (TODO 5.27): an unexpected error is tried again like any other.</summary>
    [Fact]
    public async Task AnUnexpectedErrorWhileRestartingIsTriedAgainToo()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeLauncher launcher = new();
        await using SidecarTransport transport = new(launcher, NullLogger<SidecarTransport>.Instance, Fast);
        await transport.StartAsync(NetworkOptions.LoopbackOnly, ct);

        launcher.Failure = new UnauthorizedAccessException("the runtime folder can't be written");
        launcher.FailNext = 2;
        launcher.Instances[0].Crash();
        Assert.True(await WaitAsync(() => transport.Restarts == 1, ct), $"restarted {transport.Restarts} times, {launcher.FailNext} failures left");
        await transport.GetAddressesAsync(ct);
    }

    [Fact]
    public async Task AHungSidecarIsKilledAndRestarted()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeLauncher launcher = new();
        await using SidecarTransport transport = new(launcher, NullLogger<SidecarTransport>.Instance, Fast);
        await transport.StartAsync(NetworkOptions.LoopbackOnly, ct);
        launcher.Instances[0].Hung = true;
        Assert.True(await WaitAsync(() => transport.Restarts == 1, ct));
        Assert.True(launcher.Instances[0].Killed, "a sidecar that stops answering health checks is killed");
    }

    [Fact]
    public async Task AnIncompatibleRestartStopsTheNetworkForGood()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        FakeLauncher launcher = new();
        await using SidecarTransport transport = new(launcher, NullLogger<SidecarTransport>.Instance, Fast);
        using EventLog events = new(transport);
        await transport.StartAsync(NetworkOptions.LoopbackOnly, ct);

        launcher.Version = Version(api: 9);
        launcher.Instances[0].Crash();
        Assert.True(await WaitAsync(() => events.Any<NetworkFailed>(_ => true), ct));
        NetworkException error = await Assert.ThrowsAsync<NetworkException>(() => transport.GetAddressesAsync(ct));
        Assert.Equal(NetworkErrorKind.NotRunning, error.Kind);
        int launches = launcher.Instances.Count;
        await Task.Delay(300, ct);
        Assert.Equal(launches, launcher.Instances.Count);
    }

    [Fact]
    public async Task DisposingAsksTheSidecarToShutDown()
    {
        FakeLauncher launcher = new();
        SidecarTransport transport = new(launcher, NullLogger<SidecarTransport>.Instance, Fast);
        await transport.StartAsync(NetworkOptions.LoopbackOnly, TestContext.Current.CancellationToken);
        await transport.DisposeAsync();
        Assert.Contains("Shutdown", launcher.Instances[0].Calls.Keys);
        Assert.True(launcher.Instances[0].Disposed);
    }

    private static T Single<T>(FakeInstance instance, string method)
    {
        return Assert.IsType<T>(Assert.Single(instance.Calls[method]));
    }

    private static GetVersionResponse Version(uint api = Supervision.ApiVersion, string alpn = "bitbook/1", uint format = 1)
    {
        return new GetVersionResponse { ApiVersion = api, Alpn = alpn, FormatVersion = format, SidecarVersion = "test", IrohVersion = "1.2.0" };
    }

    private static async Task<bool> WaitAsync(Func<bool> done, CancellationToken ct)
    {
        // Long, because a busy CI machine is slow and a wait that succeeds costs nothing; what never happens still fails.
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (!done())
        {
            if (DateTime.UtcNow > deadline)
            {
                return false;
            }

            await Task.Delay(10, ct);
        }

        return true;
    }

    private sealed class BytesComparer : IEqualityComparer<byte[]>
    {
        public bool Equals(byte[]? x, byte[]? y) => x.AsSpan().SequenceEqual(y);

        public int GetHashCode(byte[] obj) => obj.Length;
    }

    /// <summary>Launches scripted fake sidecars.</summary>
    private sealed class FakeLauncher : ISidecarLauncher
    {
        public GetVersionResponse Version { get; set; } = SupervisorTests.Version();

        public int FailNext { get; set; }

        public Exception Failure { get; set; } = new NetworkException(NetworkErrorKind.NotRunning, "the binary failed to start");

        public List<FakeInstance> Instances { get; } = [];

        public Task<ISidecarInstance> LaunchAsync(CancellationToken cancellationToken)
        {
            if (FailNext > 0)
            {
                FailNext--;
                throw Failure;
            }

            FakeInstance instance = new(Version);
            Instances.Add(instance);
            return Task.FromResult<ISidecarInstance>(instance);
        }
    }

    /// <summary>A fake sidecar: records every call and answers like the real one.</summary>
    private sealed class FakeInstance : CallInvoker, ISidecarInstance
    {
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly GetVersionResponse _version;

        public FakeInstance(GetVersionResponse version)
        {
            _version = version;
            Client = new SidecarApi.SidecarClient(this);
        }

        public SidecarApi.SidecarClient Client { get; }

        public Task Exited => _exited.Task;

        public ConcurrentDictionary<string, ConcurrentQueue<object>> Calls { get; } = new();

        public bool Hung { get; set; }

        public bool Killed { get; private set; }

        public bool Disposed { get; private set; }

        public void Crash()
        {
            _exited.TrySetResult();
        }

        public void Kill()
        {
            Killed = true;
            Crash();
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            Crash();
            return ValueTask.CompletedTask;
        }

        public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            throw new NotSupportedException();
        }

        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            Record(method.Name, request);
            return new AsyncUnaryCall<TResponse>(RespondAsync<TResponse>(method.Name, options), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
        }

        public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
        {
            Record(method.Name, request);
            return new AsyncServerStreamingCall<TResponse>(new Silent<TResponse>(Exited), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
        }

        public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
        {
            throw new NotSupportedException();
        }

        public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
        {
            Record(method.Name, new object());
            return new AsyncDuplexStreamingCall<TRequest, TResponse>(new Sink<TRequest>(), new Silent<TResponse>(Exited), Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => [], () => { });
        }

        private void Record(string method, object request)
        {
            Calls.GetOrAdd(method, _ => new ConcurrentQueue<object>()).Enqueue(request);
        }

        private async Task<TResponse> RespondAsync<TResponse>(string method, CallOptions options)
        {
            if (Exited.IsCompleted)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, "the sidecar is gone"));
            }

            if (Hung && method == "GetVersion")
            {
                TimeSpan wait = (options.Deadline ?? DateTime.UtcNow.AddSeconds(1)) - DateTime.UtcNow;
                await Task.Delay(wait > TimeSpan.Zero ? wait : TimeSpan.Zero).ConfigureAwait(false);
                throw new RpcException(new Status(StatusCode.DeadlineExceeded, "hung"));
            }

            object response = method switch
            {
                "GetVersion" => _version,
                "Start" => new StartResponse { EndpointId = ByteString.CopyFrom(Enumerable.Repeat((byte)1, 32).ToArray()), Addresses = new Addresses() },
                "GetAddresses" => new Addresses(),
                "AddFile" => new BitBook.Contracts.Sidecar.V1.AddedBlob
                {
                    Hash = ByteString.CopyFrom(Enumerable.Repeat((byte)8, 32).ToArray()),
                    FileHash = ByteString.CopyFrom(Enumerable.Repeat((byte)8, 32).ToArray()),
                    Format = BlobFormat.Raw,
                    Size = 1,
                },
                _ => Activator.CreateInstance<TResponse>()!,
            };
            return (TResponse)response;
        }
    }

    /// <summary>A response stream that never yields and ends when the sidecar exits.</summary>
    private sealed class Silent<T>(Task exited) : IAsyncStreamReader<T>
    {
        public T Current => throw new InvalidOperationException();

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            await exited.WaitAsync(cancellationToken).ConfigureAwait(false);
            throw new RpcException(new Status(StatusCode.Unavailable, "the sidecar is gone"));
        }
    }

    /// <summary>A request stream that accepts everything.</summary>
    private sealed class Sink<T> : IClientStreamWriter<T>
    {
        public WriteOptions? WriteOptions { get; set; }

        public Task CompleteAsync() => Task.CompletedTask;

        public Task WriteAsync(T message) => Task.CompletedTask;
    }
}
