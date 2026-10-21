// SPDX-License-Identifier: GPL-3.0-or-later
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Invites;
using BitBook.Daemon.Invites;
using BitBook.Core.Keys;
using BitBook.Core.Settings;
using BitBook.Net;

namespace BitBook.Daemon;

/// <summary>A daemon call that doesn't fit the current state, or failed for a reason the user can act on.</summary>
/// <param name="kind">What kind of refusal.</param>
/// <param name="message">Why, in plain words.</param>
public sealed class DaemonRefusedException(DaemonRefusal kind, string message) : Exception(message)
{
    /// <summary>What kind of refusal.</summary>
    public DaemonRefusal Kind { get; } = kind;
}

/// <summary>Kinds of refusal (mapped to gRPC status codes by the API).</summary>
public enum DaemonRefusal
{
    /// <summary>The call doesn't fit the current state.</summary>
    WrongState,

    /// <summary>The passphrase is wrong.</summary>
    WrongPassphrase,

    /// <summary>The folder already has keys.</summary>
    AlreadyExists,

    /// <summary>A request field is missing or malformed.</summary>
    InvalidArgument,
}

/// <summary>
/// The daemon's state machine (TODO 2.4): no identity, locked, starting, running, moved or copied, failed. Every
/// transition is serialized, published as an event, and keeps keys in memory only while running (zeroed on
/// lock). It's the one place that owns the device secrets and the network.
/// </summary>
public sealed partial class DaemonCore : IAsyncDisposable
{
    /// <summary>The API revision the daemon speaks (<c>daemon.proto</c>).</summary>
    public const uint ApiVersion = 1;

    private static readonly TimeSpan FailedUnlockDelay = TimeSpan.FromSeconds(1);

    private readonly DaemonOptions _options;
    private readonly FolderLock _folderLock;
    private readonly InviteStore _invites;
    private readonly TimeProvider _clock;
    private readonly KeyStore _keys;
    private readonly INetworkFactory _networks;
    private readonly ILogger<DaemonCore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _subscribersLock = new();
    private readonly List<Channel<DaemonEvent>> _subscribers = [];
    private readonly BitBookSettings? _settings;
    private readonly string? _settingsProblem;
    private DaemonState _state;
    private string _problem = string.Empty;
    private DeviceSecrets? _secrets;
    private INetworkTransport? _network;
    private CancellationTokenSource? _networkEvents;
    private int _restarts;
    private int _disposed;

    /// <summary>Creates the core and reads the folder's state and settings.</summary>
    /// <param name="options">Where the daemon works.</param>
    /// <param name="folderLock">The folder lock; the core releases it last, after the network has stopped.</param>
    /// <param name="keys">The key store.</param>
    /// <param name="networks">Creates the network on unlock.</param>
    /// <param name="invites">The outstanding invites.</param>
    /// <param name="clock">The clock (tests set it).</param>
    /// <param name="logger">Logging.</param>
    public DaemonCore(DaemonOptions options, FolderLock folderLock, KeyStore keys, INetworkFactory networks, InviteStore invites, TimeProvider clock, ILogger<DaemonCore> logger)
    {
        _invites = invites ?? throw new ArgumentNullException(nameof(invites));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _folderLock = folderLock ?? throw new ArgumentNullException(nameof(folderLock));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _networks = networks ?? throw new ArgumentNullException(nameof(networks));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        (_settings, _settingsProblem) = LoadSettings(options.Folder);
        if (_settingsProblem is not null)
        {
            // An invalid bitbook.toml is never guessed at (SPEC §15, E6): the network won't start until it's fixed.
            _state = DaemonState.Failed;
            _problem = _settingsProblem;
        }
        else
        {
            _state = keys.HasIdentity ? DaemonState.Locked : DaemonState.NoIdentity;
        }
    }

    /// <summary>The network while running (tests).</summary>
    internal INetworkTransport? Network => _network;

    /// <summary>The current status.</summary>
    public Status GetStatus()
    {
        return new Status
        {
            State = _state,
            Folder = _options.Folder,
            Identity = _keys.ReadIdentity()?.ToString() ?? string.Empty,
            Endpoint = _state == DaemonState.Running && _network is not null ? _network.LocalEndpoint.ToString() : string.Empty,
            DaemonVersion = typeof(DaemonCore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0",
            ApiVersion = ApiVersion,
            NetworkRestarts = (uint)Volatile.Read(ref _restarts),
            Problem = _problem,
        };
    }

    /// <summary>Creates a new identity (<c>daemon.proto</c> Init).</summary>
    public async Task<InitResponse> InitAsync(string passphrase, bool identityOffline, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A passphrase is needed to protect the keys.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != DaemonState.NoIdentity)
            {
                throw new DaemonRefusedException(
                    _keys.HasIdentity ? DaemonRefusal.AlreadyExists : DaemonRefusal.WrongState,
                    _keys.HasIdentity ? "This folder already has an identity." : $"The daemon is {_state}.");
            }

            // Argon2id is CPU-heavy: keep it off the request thread.
            (IdentityKey identity, string phrase) = await Task.Run(() => _keys.Create(passphrase, identityOffline), cancellationToken).ConfigureAwait(false);
            LogCreated(_logger, identity);
            string settings = Path.Combine(_options.Folder, "bitbook.toml");
            if (!File.Exists(settings))
            {
                // A new folder gets the commented defaults (SPEC §15); an existing file is never replaced.
                await using FileStream file = new(settings, FileMode.CreateNew, FileAccess.Write);
                await file.WriteAsync(System.Text.Encoding.UTF8.GetBytes(SettingsFile.DefaultText), cancellationToken).ConfigureAwait(false);
            }

            SetState(DaemonState.Locked);
            return new InitResponse { Identity = identity.ToString(), RecoveryPhrase = phrase };
        }
        catch (InvalidOperationException e)
        {
            throw new DaemonRefusedException(DaemonRefusal.AlreadyExists, e.Message);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Unlocks the device key and starts the network (<c>daemon.proto</c> Unlock).</summary>
    public async Task<Status> UnlockAsync(string passphrase, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state is not (DaemonState.Locked or DaemonState.MovedOrCopied))
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, _state switch
                {
                    DaemonState.NoIdentity => "This folder has no identity yet.",
                    DaemonState.Running => "Already unlocked.",
                    _ => $"Can't unlock now: {(_problem.Length > 0 ? _problem : _state.ToString())}",
                });
            }

            (bool opened, DeviceSecrets? secrets, UnlockFailure failure) = await Task.Run(
                () => (_keys.TryUnlock(passphrase ?? string.Empty, out DeviceSecrets? s, out UnlockFailure f), s, f), cancellationToken).ConfigureAwait(false);
            if (!opened)
            {
                await RefuseUnlockAsync(failure, cancellationToken).ConfigureAwait(false);
            }

            SetState(DaemonState.Starting);
            try
            {
                await StartNetworkAsync(secrets!, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NetworkException or IOException or InvalidOperationException)
            {
                await StopNetworkAsync().ConfigureAwait(false);
                LogNetworkFailed(_logger, e);
                SetState(DaemonState.Failed, $"The network couldn't start: {e.Message}");
                return GetStatus();
            }

            SetState(DaemonState.Running);
            return GetStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops the network and forgets the keys (<c>daemon.proto</c> Lock).</summary>
    public async Task<Status> LockAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state is DaemonState.Running or DaemonState.Starting || _secrets is not null)
            {
                await StopNetworkAsync().ConfigureAwait(false);
                SetState(_keys.HasIdentity ? DaemonState.Locked : DaemonState.NoIdentity);
            }

            return GetStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Makes a face-to-face invite (SPEC §9.2): this identity, this device's endpoint and direct addresses, its relay,
    /// and a new single-use token, kept in <c>.local/invites.json</c>.
    /// </summary>
    public async Task<OutstandingInvite> CreateInviteAsync(string name, TimeSpan? lifetime, CancellationToken cancellationToken)
    {
        if (lifetime is TimeSpan l && (l < TimeSpan.FromMinutes(1) || l > TimeSpan.FromDays(30)))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "An invite is valid for 1 minute to 30 days.");
        }

        INetworkTransport network = _network is not null && _state == DaemonState.Running
            ? _network
            : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first: an invite carries this device's addresses.");
        IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
        NetworkAddresses addresses = await network.GetAddressesAsync(cancellationToken).ConfigureAwait(false);
        Uri? relay = addresses.Relay ?? _settings!.Network.Relays.Select(r => new Uri(r)).FirstOrDefault();
        try
        {
            Invite invite = Invite.Create(identity, name ?? string.Empty, [network.LocalEndpoint], [.. addresses.Direct.Take(16)], relay, _clock.GetUtcNow(), lifetime);
            return _invites.Add(invite);
        }
        catch (ArgumentException e)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, e.Message);
        }
    }

    /// <summary>The outstanding invites.</summary>
    public IReadOnlyList<OutstandingInvite> ListInvites()
    {
        return _invites.List();
    }

    /// <summary>Withdraws an invite.</summary>
    public bool RevokeInvite(string token)
    {
        return _invites.Revoke(token ?? string.Empty);
    }

    /// <summary>Events from the moment of this call.</summary>
    public IAsyncEnumerable<DaemonEvent> WatchAsync(CancellationToken cancellationToken)
    {
        Channel<DaemonEvent> channel = Channel.CreateBounded<DaemonEvent>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        lock (_subscribersLock)
        {
            _subscribers.Add(channel);
        }

        return ReadAsync(channel, cancellationToken);
    }

    /// <summary>Locks and releases everything. Safe to call more than once.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopNetworkAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();

        // Last: only now may another daemon take this folder (no overlap with this one's network).
        _folderLock.Dispose();
    }

    private async Task RefuseUnlockAsync(UnlockFailure failure, CancellationToken cancellationToken)
    {
        switch (failure)
        {
            case UnlockFailure.WrongPassphrase:
                // Slow down guessing a little more than Argon2id already does.
                await Task.Delay(FailedUnlockDelay, cancellationToken).ConfigureAwait(false);
                throw new DaemonRefusedException(DaemonRefusal.WrongPassphrase, "The passphrase is wrong.");
            case UnlockFailure.MovedOrCopied:
                SetState(DaemonState.MovedOrCopied, "This folder was moved or copied from another computer or user account. Decide whether it was moved or copied before unlocking (SPEC §3.7).");
                throw new DaemonRefusedException(DaemonRefusal.WrongState, _problem);
            case UnlockFailure.UnsupportedProtection:
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "This device key is protected for unattended use (keyring or plaintext), which comes with headless mode.");
            case UnlockFailure.NoIdentity:
                SetState(DaemonState.NoIdentity);
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity yet.");
            default:
                SetState(DaemonState.Failed, "A key file is damaged. Restore it from a backup, or use the recovery phrase.");
                throw new DaemonRefusedException(DaemonRefusal.WrongState, _problem);
        }
    }

    private async Task StartNetworkAsync(DeviceSecrets secrets, CancellationToken cancellationToken)
    {
        _secrets = secrets;
        _network = _networks.Create(secrets.EndpointSeed);
        _networkEvents = new CancellationTokenSource();
        IAsyncEnumerable<NetworkEvent> events = _network.SubscribeAsync(_networkEvents.Token);
        _ = Task.Run(() => ForwardNetworkEventsAsync(events), CancellationToken.None);
        await _network.StartAsync(NetworkOptions.From(_settings!.Network), cancellationToken).ConfigureAwait(false);
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(secrets.EndpointSeed);
        if (_network.LocalEndpoint != new EndpointKey(endpoint.PublicKey))
        {
            throw new InvalidOperationException("The network runs with another endpoint key than this device's.");
        }

        LogUnlocked(_logger, _network.LocalEndpoint);
    }

    private async Task StopNetworkAsync()
    {
        if (_networkEvents is not null)
        {
            await _networkEvents.CancelAsync().ConfigureAwait(false);
            _networkEvents.Dispose();
            _networkEvents = null;
        }

        if (_network is not null)
        {
            await _network.DisposeAsync().ConfigureAwait(false);
            _network = null;
        }

        _secrets?.Dispose();
        _secrets = null;
        Volatile.Write(ref _restarts, 0);
    }

    private async Task ForwardNetworkEventsAsync(IAsyncEnumerable<NetworkEvent> events)
    {
        try
        {
            await foreach (NetworkEvent item in events.ConfigureAwait(false))
            {
                DaemonEvent? forwarded = item switch
                {
                    PeerConnected p => new DaemonEvent { Peer = new PeerChange { Endpoint = p.Endpoint.ToString(), Connected = true } },
                    PeerDisconnected p => new DaemonEvent { Peer = new PeerChange { Endpoint = p.Endpoint.ToString(), Connected = false } },
                    NetworkRestarted r => Restarted(r),
                    NetworkFailed f => Failed(f),
                    _ => null,
                };
                if (forwarded is not null)
                {
                    Publish(forwarded);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Locked or stopping.
        }
    }

    private DaemonEvent Restarted(NetworkRestarted restarted)
    {
        Volatile.Write(ref _restarts, restarted.Restarts);
        return new DaemonEvent { Network = new NetworkChange { Restarts = (uint)restarted.Restarts } };
    }

    private DaemonEvent Failed(NetworkFailed failed)
    {
        SetState(DaemonState.Failed, $"The network stopped: {failed.Reason}");
        return new DaemonEvent { Network = new NetworkChange { Restarts = (uint)Volatile.Read(ref _restarts), Failure = failed.Reason } };
    }

    private void SetState(DaemonState state, string problem = "")
    {
        _state = state;
        _problem = problem;
        Publish(new DaemonEvent { StatusChanged = GetStatus() });
    }

    private void Publish(DaemonEvent item)
    {
        lock (_subscribersLock)
        {
            foreach (Channel<DaemonEvent> subscriber in _subscribers)
            {
                subscriber.Writer.TryWrite(item);
            }
        }
    }

    private async IAsyncEnumerable<DaemonEvent> ReadAsync(Channel<DaemonEvent> channel, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            while (await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (channel.Reader.TryRead(out DaemonEvent? item))
                {
                    yield return item;
                }
            }
        }
        finally
        {
            lock (_subscribersLock)
            {
                _subscribers.Remove(channel);
            }
        }
    }

    private static (BitBookSettings? Settings, string? Problem) LoadSettings(string folder)
    {
        string path = Path.Combine(folder, "bitbook.toml");
        if (!File.Exists(path))
        {
            return (BitBookSettings.Default, null);
        }

        return SettingsFile.TryParse(File.ReadAllText(path), out BitBookSettings? settings, out IReadOnlyList<SettingsProblem> errors, out _)
            ? (settings, null)
            : (null, $"bitbook.toml can't be used: {string.Join("; ", errors)}");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the identity {Identity}.")]
    private static partial void LogCreated(ILogger logger, IdentityKey identity);

    [LoggerMessage(Level = LogLevel.Information, Message = "Unlocked; the network runs as {Endpoint}.")]
    private static partial void LogUnlocked(ILogger logger, EndpointKey endpoint);

    [LoggerMessage(Level = LogLevel.Error, Message = "The network couldn't start.")]
    private static partial void LogNetworkFailed(ILogger logger, Exception exception);
}
