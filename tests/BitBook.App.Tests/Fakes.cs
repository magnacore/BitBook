// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.App.Services;
using BitBook.App.ViewModels;
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;
using DaemonApi = BitBook.Contracts.Daemon.V1.Daemon;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.App.Tests;

/// <summary>
/// A daemon in memory, behind the real generated client: every call is recorded, and answered by a handler set for its
/// method name, or with an empty response. A handler may throw an <see cref="RpcException"/> to play a refusal.
/// </summary>
public sealed class FakeDaemon : CallInvoker
{
    private readonly ConcurrentDictionary<string, Func<object, object>> _handlers = new(StringComparer.Ordinal);

    /// <summary>The calls made: method name and request, in order.</summary>
    public ConcurrentQueue<(string Method, object Request)> Calls { get; } = new();

    /// <summary>Answers <paramref name="method"/> (the RPC's name, <c>Timeline</c>) with <paramref name="handler"/>.</summary>
    public FakeDaemon On<TRequest>(string method, Func<TRequest, object> handler)
    {
        _handlers[method] = request => handler((TRequest)request);
        return this;
    }

    /// <summary>The requests made to <paramref name="method"/>.</summary>
    public IReadOnlyList<TRequest> RequestsTo<TRequest>(string method)
    {
        return [.. Calls.Where(c => c.Method == method).Select(c => (TRequest)c.Request)];
    }

    /// <inheritdoc />
    public override TResponse BlockingUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
        return Answer(method, request);
    }

    /// <inheritdoc />
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
        Task<TResponse> response;
        try
        {
            response = Task.FromResult(Answer(method, request));
        }
        catch (RpcException e)
        {
            response = Task.FromException<TResponse>(e);
        }

        return new AsyncUnaryCall<TResponse>(response, Task.FromResult(new Metadata()), () => Grpc.Core.Status.DefaultSuccess, () => [], () => { });
    }

    /// <inheritdoc />
    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options, TRequest request)
    {
        throw new RpcException(new Grpc.Core.Status(StatusCode.Unimplemented, "no streams in the fake daemon"));
    }

    /// <inheritdoc />
    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
    {
        throw new RpcException(new Grpc.Core.Status(StatusCode.Unimplemented, "no streams in the fake daemon"));
    }

    /// <inheritdoc />
    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(Method<TRequest, TResponse> method, string? host, CallOptions options)
    {
        throw new RpcException(new Grpc.Core.Status(StatusCode.Unimplemented, "no streams in the fake daemon"));
    }

    private TResponse Answer<TRequest, TResponse>(Method<TRequest, TResponse> method, TRequest request)
        where TRequest : class
        where TResponse : class
    {
        Calls.Enqueue((method.Name, request));
        return _handlers.TryGetValue(method.Name, out Func<object, object>? handler)
            ? (TResponse)handler(request)
            : Activator.CreateInstance<TResponse>();
    }
}

/// <summary>A connection to the <see cref="FakeDaemon"/> whose state the test sets.</summary>
public sealed class FakeConnection(FakeDaemon daemon) : IDaemonConnection
{
    /// <inheritdoc />
    public DaemonApi.DaemonClient Client { get; } = new(daemon);

    /// <inheritdoc />
    public ConnectionState State { get; private set; } = ConnectionState.Connecting;

    /// <inheritdoc />
    public Status? Status { get; private set; }

    /// <inheritdoc />
    public event EventHandler<DaemonEvent>? EventReceived;

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>Connected, with the daemon in <paramref name="state"/>.</summary>
    public void Set(DaemonState state, string identity = "bb1me")
    {
        State = ConnectionState.Connected;
        Status = new Status { State = state, Identity = identity, Folder = "/folder" };
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>No daemon answers.</summary>
    public void Lose()
    {
        State = ConnectionState.NoDaemon;
        Status = null;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The daemon sends an event.</summary>
    public void Raise(DaemonEvent item)
    {
        EventReceived?.Invoke(this, item);
    }

    /// <inheritdoc />
    public void Start()
    {
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }
}

/// <summary>Runs posted work at once, on the caller's thread (view-model tests run on one thread).</summary>
public sealed class InlineUiThread : IUiThread
{
    /// <inheritdoc />
    public void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        action();
    }
}

/// <summary>Platform services that do nothing unless the test says so.</summary>
public sealed class FakePlatform : IQrScanner, IFilePicker, INotifications, IBackgroundSync, IFolderLocation, ILauncher, IClipboard
{
    /// <summary>What the camera "sees".</summary>
    public string? Camera { get; set; }

    /// <summary>Files the picker "picks".</summary>
    public List<string> Picked { get; } = [];

    /// <summary>The clipboard.</summary>
    public string? Clip { get; set; }

    /// <summary>Notifications shown.</summary>
    public List<(string Title, string Body)> Shown { get; } = [];

    /// <inheritdoc />
    public bool CanScanCamera => Camera is not null;

    /// <inheritdoc />
    public string Folder { get; set; } = Path.Combine(AppContext.BaseDirectory, "folder");

    /// <inheritdoc />
    public Task<string?> ScanCameraAsync(CancellationToken cancellationToken) => Task.FromResult(Camera);

    /// <inheritdoc />
    public string? Decode(ReadOnlyMemory<byte> image) => QrDecoder.FromImage(image);

    /// <inheritdoc />
    public Task<IReadOnlyList<string>> PickFilesAsync(string title, bool multiple, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<string>>([.. Picked]);

    /// <inheritdoc />
    public Task<string?> PickFolderAsync(string title, CancellationToken cancellationToken) => Task.FromResult(Picked.FirstOrDefault());

    /// <inheritdoc />
    public void Show(string title, string body) => Shown.Add((title, body));

    /// <inheritdoc />
    public void Enable()
    {
    }

    /// <inheritdoc />
    public Task<bool> OpenFileAsync(string path, CancellationToken cancellationToken) => Task.FromResult(true);

    /// <inheritdoc />
    public Task SetTextAsync(string text, CancellationToken cancellationToken)
    {
        Clip = text;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<string?> GetTextAsync(CancellationToken cancellationToken) => Task.FromResult(Clip);
}

/// <summary>A fake daemon, its connection, the platform, and the services the app gets.</summary>
public sealed class TestRig
{
    /// <summary>Creates a rig whose daemon is still connecting.</summary>
    public TestRig()
    {
        Connection = new FakeConnection(Daemon);
        Services = new PlatformServices(Connection, Platform, Platform, Platform, Platform, Platform, Platform, Platform);
    }

    /// <summary>The daemon.</summary>
    public FakeDaemon Daemon { get; } = new();

    /// <summary>The connection.</summary>
    public FakeConnection Connection { get; }

    /// <summary>The platform.</summary>
    public FakePlatform Platform { get; } = new();

    /// <summary>What the app gets.</summary>
    public PlatformServices Services { get; }
}
