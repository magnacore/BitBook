// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Invites;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.Records;
using BitBook.Core.Settings;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Invites;
using BitBook.Daemon.Publishing;
using BitBook.Net;
using CoreRecord = BitBook.Core.Records.Record;
using CoreRole = BitBook.Core.Devices.DeviceRole;
using DeviceRole = BitBook.Contracts.Daemon.V1.DeviceRole;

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

    /// <summary>The other side couldn't be reached.</summary>
    Unavailable,

    /// <summary>What was asked for isn't held here.</summary>
    NotFound,
}

/// <summary>
/// The daemon's state machine (TODO 2.4): no identity, locked, starting, running, moved or copied, failed. Every
/// transition is serialized, published as an event, and keeps keys in memory only while running (zeroed on
/// lock). It's the one place that owns the device secrets and the network.
/// </summary>
public sealed partial class DaemonCore : IAsyncDisposable
{
    /// <summary>The API revision the daemon speaks (<c>daemon.proto</c>).</summary>
    public const uint ApiVersion = 9;

    private static readonly TimeSpan FailedUnlockDelay = TimeSpan.FromSeconds(1);

    private readonly Encryption.StorageNode? _storage;
    private readonly Sync.OwnSightings? _sightings;
    private Encryption.StorageNode? _storageMode;
    private readonly Encryption.Mirrors? _mirrors;
    private readonly DaemonOptions _options;
    private readonly FolderLock _folderLock;
    private readonly InviteStore _invites;
    private readonly FeedWriter _writer;
    private readonly FriendService _friends;
    private readonly Publisher _publisher;
    private readonly Watching.FolderWatcher _watcher;
    private readonly Messaging.RequestRouter _router;
    private readonly Sync.AccessControl _access;
    private readonly Sync.FeedIndexer _indexer;
    private readonly Sync.SyncQuarantine? _quarantine;
    private readonly Sync.SyncService _sync;
    private readonly Networking.RelayRegistry _relays;
    private readonly Presence.PresenceService _presence;
    private readonly CommentCopier _copier;
    private readonly OwnDevices _own;
    private readonly DeviceAdder _adder;
    private readonly DeviceRevoker _revoker;
    private readonly DeviceRequests _deviceRequests;
    private readonly ContactStore _contacts;
    private readonly RecoverySources _recoverySources;
    private readonly TimeProvider _clock;
    private readonly KeyStore _keys;
    private readonly INetworkFactory _networks;
    private readonly ILogger<DaemonCore> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _subscribersLock = new();
    private readonly List<Channel<DaemonEvent>> _subscribers = [];
    private readonly Sync.Retention? _retention;
    private readonly Sync.BlobSweep? _sweep;
    private readonly AuthorSnapshots? _snapshots;
    private readonly Sync.Transfers? _transfers;
    private readonly Media.IDiskSpace? _disk;
    private readonly DaemonTimings _timings;
    private readonly SettingsStore _settingsStore;
    private volatile BitBookSettings? _settings;
    private readonly string? _settingsProblem;
    private DaemonState _state;
    private string _problem = string.Empty;
    private DeviceSecrets? _secrets;
    private INetworkTransport? _network;
    private CancellationTokenSource? _networkEvents;
    private int _restarts;
    private JoinSession? _join;
    private RestoreSession? _restore;
    private string? _joinPassphrase;
    private CoreRole? _joinOnly;
    private int _disposed;

    /// <summary>Creates the core and reads the folder's state and settings.</summary>
    /// <param name="options">Where the daemon works.</param>
    /// <param name="folderLock">The folder lock; the core releases it last, after the network has stopped.</param>
    /// <param name="keys">The key store.</param>
    /// <param name="networks">Creates the network on unlock.</param>
    /// <param name="invites">The outstanding invites.</param>
    /// <param name="writer">The folder's single writer.</param>
    /// <param name="friends">The friend flow, started and stopped with the network.</param>
    /// <param name="publisher">The publishing pipeline, started and stopped with the network.</param>
    /// <param name="watcher">The file watcher.</param>
    /// <param name="router">Routes incoming <c>bitbook/1</c> messages to the services.</param>
    /// <param name="access">Who may download own feeds' blobs.</param>
    /// <param name="indexer">The index.</param>
    /// <param name="sync">Friends' feeds, started last and stopped first.</param>
    /// <param name="relays">The network's relays, merged from every source.</param>
    /// <param name="presence">This device's presence, and friends'.</param>
    /// <param name="copier">Copies friends' comments and reactions into own feeds.</param>
    /// <param name="own">The own device list while running.</param>
    /// <param name="adder">Adds devices to this account (pairing, existing device's side).</param>
    /// <param name="revoker">Revokes lost devices.</param>
    /// <param name="deviceRequests">Friends' new devices waiting for approval (recovery, friend's side).</param>
    /// <param name="recoverySources">Friends a recovered device restores from.</param>
    /// <param name="contacts">Friends' device lists and addresses.</param>
    /// <param name="clock">The clock (tests set it).</param>
    /// <param name="logger">Logging.</param>
    /// <param name="quarantine">Where syncs set forks and conflicts aside; each new one becomes a <c>sync_warning</c> event.</param>
    /// <param name="retention">Receiver retention and the disk cap (SPEC §13), run while unlocked.</param>
    /// <param name="timings">The background timings (retention's and snapshots' intervals).</param>
    /// <param name="snapshots">Author snapshots and pruning of this device's chains (SPEC §8.1, §13), run while unlocked.</param>
    /// <param name="transfers">Downloads in progress; each change becomes a <c>transfer</c> event (TODO 3.7).</param>
    /// <param name="disk">Measures the folder's free space, for <c>Status.disk_low</c> (TODO 4.8).</param>
    /// <param name="mirrors">Keeps the mirror feeds for storage devices (SPEC §12.4, TODO 5.1c).</param>
    /// <param name="storage">What this device runs when it's a <c>storage</c> device (TODO 5.1d).</param>
    /// <param name="sightings">Where own devices were seen (TODO 5.10a).</param>
    /// <param name="sweep">Lets the blob store forget what the folder no longer holds.</param>
    public DaemonCore(
        DaemonOptions options, FolderLock folderLock, KeyStore keys, INetworkFactory networks, InviteStore invites, FeedWriter writer, FriendService friends, Publisher publisher,
        Watching.FolderWatcher watcher, Messaging.RequestRouter router, Sync.AccessControl access, Sync.FeedIndexer indexer, Sync.SyncService sync,
        Networking.RelayRegistry relays, Presence.PresenceService presence, CommentCopier copier, OwnDevices own, DeviceAdder adder, DeviceRevoker revoker, DeviceRequests deviceRequests,
        RecoverySources recoverySources, ContactStore contacts, TimeProvider clock, ILogger<DaemonCore> logger, Sync.SyncQuarantine? quarantine = null,
        Sync.Retention? retention = null, DaemonTimings? timings = null, AuthorSnapshots? snapshots = null, Sync.Transfers? transfers = null,
        Media.IDiskSpace? disk = null, Encryption.Mirrors? mirrors = null, Encryption.StorageNode? storage = null, Sync.OwnSightings? sightings = null,
        Sync.BlobSweep? sweep = null)
    {
        _storage = storage;
        _sightings = sightings;
        _mirrors = mirrors;
        _disk = disk;
        _retention = retention;
        _sweep = sweep;
        _snapshots = snapshots;
        _transfers = transfers;
        if (transfers is not null)
        {
            transfers.Changed += (_, progress) => Publish(new DaemonEvent { Transfer = progress });
        }

        _timings = timings ?? DaemonTimings.Default;
        _quarantine = quarantine;
        if (quarantine is not null)
        {
            quarantine.Raised += (_, alarm) => Publish(new DaemonEvent { SyncWarning = ToWarning(alarm) });
        }

        _contacts = contacts ?? throw new ArgumentNullException(nameof(contacts));
        _deviceRequests = deviceRequests ?? throw new ArgumentNullException(nameof(deviceRequests));
        _deviceRequests.Changed += (_, identity) => Publish(new DaemonEvent { DeviceRequest = new DeviceRequestChange { Identity = identity.ToString() } });
        _recoverySources = recoverySources ?? throw new ArgumentNullException(nameof(recoverySources));
        _own = own ?? throw new ArgumentNullException(nameof(own));
        _adder = adder ?? throw new ArgumentNullException(nameof(adder));
        _revoker = revoker ?? throw new ArgumentNullException(nameof(revoker));
        _invites = invites ?? throw new ArgumentNullException(nameof(invites));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _friends = friends ?? throw new ArgumentNullException(nameof(friends));
        _friends.Changed += (_, change) => Publish(new DaemonEvent { Friend = change });
        _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
        _publisher.Published += (_, published) => Publish(new DaemonEvent { Published = published });
        _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
        _watcher.Changed += (_, change) => Publish(new DaemonEvent { HandChange = change });
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _indexer = indexer ?? throw new ArgumentNullException(nameof(indexer));
        _own.Changed += (_, devices) => _indexer.QueueOwner(devices.Identity);
        _indexer.Updated += (_, updated) => Publish(new DaemonEvent { FeedUpdated = updated });
        _friends.SelfStateChanged += (_, state) =>
        {
            _indexer.ReplaceSelfState(state);
            FollowSharedSettings(state.Settings);
        };
        _sync = sync ?? throw new ArgumentNullException(nameof(sync));
        if (_mirrors is not null)
        {
            // Encrypted copies are ready: the storage devices fetch them now, while this device is still on.
            _mirrors.Mirrored += (_, written) => _ = written.Count > 0 ? Task.Run(() => _sync.CallStorageAsync(), CancellationToken.None) : Task.CompletedTask;
        }

        _writer.Settled += (_, published) => _sync.OnSettled(published);
        _sync.DuplicateDetected += (_, detail) => _ = Task.Run(() => StopAsDuplicateAsync(detail), CancellationToken.None);
        _sync.QuotaReached += (_, paused) => Publish(new DaemonEvent
        {
            SyncWarning = new SyncWarning { Kind = SyncWarningKind.Quota, Owner = paused.Owner.ToString(), Feed = paused.Feed.Name, Detail = paused.Reason },
        });
        _relays = relays ?? throw new ArgumentNullException(nameof(relays));
        _presence = presence ?? throw new ArgumentNullException(nameof(presence));
        _copier = copier ?? throw new ArgumentNullException(nameof(copier));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _folderLock = folderLock ?? throw new ArgumentNullException(nameof(folderLock));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _networks = networks ?? throw new ArgumentNullException(nameof(networks));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _settingsStore = new SettingsStore(options.Folder);
        (_settings, _settingsProblem) = LoadSettings(_settingsStore, _logger);
        if (_settingsProblem is not null)
        {
            // An invalid bitbook.toml is never guessed at (SPEC §15, E6): the network won't start until it's fixed.
            _state = DaemonState.Failed;
            _problem = _settingsProblem;
        }
        else if (keys.HasIdentity && File.Exists(DuplicateMarker))
        {
            // Detected before a restart: still never publish with these keys (SPEC §3.7).
            _state = DaemonState.DuplicateDevice;
            _problem = DuplicateProblem;
        }
        else
        {
            _state = keys.HasIdentity ? DaemonState.Locked : DaemonState.NoIdentity;
        }
    }

    private const string DuplicateProblem =
        "This device's keys are in use on another machine. Re-key this device (ResolveDuplicate: new keys, pair it again with another device), then revoke the old keys' entry (RevokeDevice) to cut off the other copy.";

    /// <summary><c>.local/duplicate.json</c>: present while this device's keys were seen running elsewhere.</summary>
    private string DuplicateMarker => Path.Combine(_options.Folder, ".local", "duplicate.json");

    /// <summary>The indexer (tests).</summary>
    internal Sync.FeedIndexer Indexer => _indexer;

    /// <summary>The file watcher (tests).</summary>
    internal Watching.FolderWatcher Watcher => _watcher;

    /// <summary>The network while running (tests).</summary>
    internal INetworkTransport? Network => _network;

    /// <summary>The current status.</summary>
    public Status GetStatus()
    {
        JoinSession? join = _join;
        long free = FreeBytes();
        return new Status
        {
            State = _state,
            Folder = _options.Folder,
            Identity = _keys.ReadIdentity()?.ToString() ?? _restore?.Identity.ToString() ?? string.Empty,
            Endpoint = _state is DaemonState.Running or DaemonState.Pairing && _network is not null ? _network.LocalEndpoint.ToString() : string.Empty,
            Pairing = _state == DaemonState.Pairing && join is not null
                ? new Pairing { Uri = join.Offer.ToUri(), Expires = Rfc3339.Format(join.Offer.Expires), Identity = join.ClaimedBy?.ToString() ?? string.Empty, Code = join.Code ?? string.Empty }
                : null,
            DaemonVersion = typeof(DaemonCore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0",
            ApiVersion = ApiVersion,
            NetworkRestarts = (uint)Volatile.Read(ref _restarts),
            Problem = _problem,
            DiskFreeBytes = (ulong)Math.Max(0, free),
            DiskLow = free is > 0 and < 2 * Sync.MediaPolicy.ReserveBytes,
            HoldsIdentityKey = _keys.HoldsIdentityKey,
            CopiesWaiting = (uint)(_storageMode?.Waiting ?? 0),
        };
    }

    /// <summary>The free bytes on the folder's disk, or 0 if they can't be measured.</summary>
    private long FreeBytes()
    {
        try
        {
            return _disk?.FreeBytes(_options.Folder) ?? 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Creates a new identity (<c>daemon.proto</c> Init): its keys, and its first batches (<c>devices.json</c>, the
    /// audiences, and the profile if <paramref name="name"/> is given), published before the keys are written, so a
    /// folder with keys always has its feeds.
    /// </summary>
    public async Task<InitResponse> InitAsync(string passphrase, bool identityOffline, string? name, string? deviceName, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A passphrase is needed to protect the keys.");
        }

        CheckProfile(name, string.Empty, optional: true);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != DaemonState.NoIdentity)
            {
                throw new DaemonRefusedException(
                    _keys.HasIdentity ? DaemonRefusal.AlreadyExists : DaemonRefusal.WrongState,
                    _keys.HasIdentity ? "This folder already has an identity." : $"The daemon is {_state}.");
            }

            // Prepare refuses a folder with keys before anything is touched.
            using PendingIdentity pending = _keys.Prepare(passphrase, identityOffline);
            SetAsideInterruptedInit();
            await Genesis.PublishAsync(_writer, pending, deviceName ?? Environment.MachineName, name, _clock.GetUtcNow(), cancellationToken).ConfigureAwait(false);

            // Argon2id is CPU-heavy: keep it off the request thread.
            await Task.Run(() => _keys.Commit(pending), cancellationToken).ConfigureAwait(false);
            IdentityKey identity = pending.Identity;
            string phrase = pending.RecoveryPhrase;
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

            ProtectAsSettingsSay(secrets!, passphrase ?? string.Empty);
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

    /// <summary>
    /// The user's answer for a folder whose keys are bound to another machine (SPEC §3.7, <c>daemon.proto</c>
    /// ResolveMoveOrCopy); the passphrase must open the keys either way. "Moved": the keys are bound to this machine and
    /// unlocked (the old copy must never run again). "Copied": the copied keys are the original device's, so they're set
    /// aside with the copied invites, and this folder pairs as a new device (<c>PAIRING</c>), keeping its history.
    /// </summary>
    public async Task<Status> ResolveMoveOrCopyAsync(bool moved, string passphrase, string? deviceName, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != DaemonState.MovedOrCopied)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "Only a folder moved or copied from another computer needs this.");
            }

            (bool opened, UnlockFailure failure) = await Task.Run(
                () => moved
                    ? (_keys.TryRebind(passphrase ?? string.Empty, out UnlockFailure f), f)
                    : (_keys.CanOpen(passphrase ?? string.Empty, out UnlockFailure g), g),
                cancellationToken).ConfigureAwait(false);
            if (!opened)
            {
                await RefuseUnlockAsync(failure, cancellationToken).ConfigureAwait(false);
            }

            if (moved)
            {
                LogMoved(_logger);
                SetState(DaemonState.Locked);
            }
            else
            {
                string keys = SetAsideKeys();
                LogCopied(_logger, keys);
                SetState(DaemonState.NoIdentity);
            }
        }
        finally
        {
            _gate.Release();
        }

        return moved
            ? await UnlockAsync(passphrase!, cancellationToken).ConfigureAwait(false)
            : await StartJoinAsync(passphrase!, deviceName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Keys that another machine uses too (a copied folder, or a duplicate found at runtime) are never used again here:
    /// <c>identity/</c> and the invite tokens are set aside, and the device pairs with new keys. Returns where the keys went.
    /// </summary>
    private string SetAsideKeys()
    {
        string keys = _keys.SetAsideCopiedKeys(_clock.GetUtcNow());
        SetAsideCopiedInvites();
        return keys;
    }

    /// <summary>Copied invite tokens would be accepted on both machines: they're set aside, never used here.</summary>
    private void SetAsideCopiedInvites()
    {
        _invites.SetAside(Path.Combine(_options.Folder, ".local", "quarantine", $"copied-invites-{_clock.GetUtcNow():yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N")[..8]}.json"));
    }

    /// <summary>
    /// Re-keys a device whose keys were found running elsewhere (SPEC §3.7, <c>daemon.proto</c> ResolveDuplicate): with the
    /// passphrase, the keys are set aside and the device pairs again (<c>PAIRING</c>), keeping its folder.
    /// </summary>
    public async Task<Status> ResolveDuplicateAsync(string passphrase, string? deviceName, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != DaemonState.DuplicateDevice)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "No other copy of this device was found.");
            }

            (bool opened, UnlockFailure failure) = await Task.Run(() => (_keys.CanOpen(passphrase ?? string.Empty, out UnlockFailure f), f), cancellationToken).ConfigureAwait(false);
            if (!opened)
            {
                await RefuseUnlockAsync(failure, cancellationToken).ConfigureAwait(false);
            }

            string keys = SetAsideKeys();
            LogCopied(_logger, keys);
            PatientFile.Delete(DuplicateMarker);
            SetState(DaemonState.NoIdentity);
        }
        finally
        {
            _gate.Release();
        }

        return await StartJoinAsync(passphrase!, deviceName, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Another machine runs this device's keys (SPEC §3.7): publishing stops at once (the network and every service with
    /// it, the keys forgotten), and a marker keeps it stopped across restarts until the user re-keys.
    /// </summary>
    private async Task StopAsDuplicateAsync(string detail)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DuplicateMarker)!);
            await File.WriteAllTextAsync(DuplicateMarker, Jcs.Serialize(new JsonObject([
                new("format", new JsonInt(1)),
                new("type", new JsonString("duplicate-device")),
                new("detected", new JsonString(Rfc3339.Format(_clock.GetUtcNow()))),
                new("detail", new JsonString(detail)),
            ]))).ConfigureAwait(false);
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_state is DaemonState.Running or DaemonState.Starting)
            {
                await StopNetworkAsync().ConfigureAwait(false);
            }

            if (_keys.HasIdentity)
            {
                SetState(DaemonState.DuplicateDevice, DuplicateProblem);
            }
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
            string shown = string.IsNullOrWhiteSpace(name) ? ReadProfile(identity)?.Name ?? string.Empty : name;
            Invite invite = Invite.Create(identity, shown, [network.LocalEndpoint], [.. addresses.Direct.Take(16)], relay, _clock.GetUtcNow(), lifetime);
            return _invites.Add(invite);
        }
        catch (ArgumentException e)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, e.Message);
        }
    }

    /// <summary>
    /// Publishes a new <c>profile.md</c> (SPEC §6.5): the next <c>seq</c>, signed by this device. The photo stays as it
    /// is unless <paramref name="avatarFile"/> names a new one (re-encoded, <see cref="Publisher.StageAvatarAsync"/>, and
    /// carried in the same batch) or <paramref name="removeAvatar"/> removes it; a replaced or removed photo's file is
    /// removed from the feed in that batch (TODO 5.18).
    /// </summary>
    public async Task SetProfileAsync(string name, string bio, CancellationToken cancellationToken, string? avatarFile = null, bool removeAvatar = false)
    {
        CheckProfile(name, bio, optional: false);
        if (!string.IsNullOrEmpty(avatarFile) && removeAvatar)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Either a new photo or no photo, not both.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        string? temporary = null;
        try
        {
            DeviceSecrets secrets = _state == DaemonState.Running && _secrets is not null ? _secrets : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
            IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
            DateTimeOffset now = _clock.GetUtcNow();
            Ulid id = Ulid.New(now);
            ProfileRecord? current = ReadProfile(identity);
            long seq = (current?.Seq ?? 0) + 1;
            string? avatar = removeAvatar ? null : current?.Avatar;
            List<StagedFile> staged = [];
            if (!string.IsNullOrEmpty(avatarFile))
            {
                temporary = _writer.NewTemporaryPath();
                StagedFile photo = await _publisher.StageAvatarAsync(id, avatarFile, temporary, cancellationToken).ConfigureAwait(false);
                staged.Add(photo);
                avatar = photo.Path;
            }

            // The photo it replaces leaves the feed with it (readers remove it too, SPEC §6.6).
            List<string> removals = [];
            if (current?.Avatar is { } old && old != avatar && File.Exists(new FolderLayout(_options.Folder, identity).FileInFeed(identity, FeedName.Main, old)))
            {
                removals.Add(old);
            }

            using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
            byte[] profile = RecordWriter.Profile(new RecordHeader(id, identity, now), seq, name.Trim(), avatar, bio ?? string.Empty, signer);
            await _writer.PublishAsync(
                identity, FeedName.Main, signer, [new FileWrite("profile.md", "profile", profile)], cancellationToken, staged.Count > 0 ? staged : null, removals.Count > 0 ? removals : null)
                .ConfigureAwait(false);
            temporary = null;
        }
        finally
        {
            if (temporary is not null)
            {
                PatientFile.Delete(temporary);
            }

            _gate.Release();
        }
    }

    /// <summary>Publishes a post (<c>daemon.proto</c> CreatePost).</summary>
    public Task<PublishedPost> CreatePostAsync(string audience, string body, IReadOnlyList<string> attachmentFiles, CancellationToken cancellationToken, string? generator = null)
    {
        if (_state != DaemonState.Running)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        }

        // Only a live audience: a deleted one's feed is closed (E11).
        string feed = string.IsNullOrEmpty(audience) ? FeedName.Main.Name : audience.StartsWith("aud-", StringComparison.Ordinal) || audience == FeedName.Main.Name ? audience : $"aud-{audience}";
        IReadOnlyList<(string Name, IReadOnlyList<IdentityKey> Members, bool Mesh)> audiences = _friends.ListAudiences();
        if (audiences.Count == 0)
        {
            // The services stopped meanwhile (locked, or a duplicate was found).
            throw new DaemonRefusedException(DaemonRefusal.WrongState, _problem.Length > 0 ? _problem : "Unlock first.");
        }

        return audiences.Any(a => a.Name == feed)
            ? _publisher.CreatePostAsync(feed, body, attachmentFiles, cancellationToken, generator)
            : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"'{audience}' isn't one of your audiences.");
    }

    /// <summary>The audiences (<c>daemon.proto</c> ListAudiences).</summary>
    public AudienceList ListAudiences()
    {
        if (_state != DaemonState.Running)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        }

        AudienceList response = new();
        foreach ((string name, IReadOnlyList<IdentityKey> members, bool mesh) in _friends.ListAudiences())
        {
            AudienceInfo info = new() { Name = name, Mesh = mesh };
            info.Members.AddRange(members.Select(m => m.ToString()));
            response.Audiences.Add(info);
        }

        return response;
    }

    /// <summary>Posts of every feed, newest first, from the index (<c>daemon.proto</c> Timeline).</summary>
    public async Task<TimelineResponse> TimelineAsync(int limit, string before, CancellationToken cancellationToken)
    {
        Index.IIndexReader reader = _state == DaemonState.Running && _indexer.Reader is { } r ? r : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        Ulid? cursor = null;
        if (!string.IsNullOrEmpty(before))
        {
            cursor = Ulid.TryParse(before, out Ulid parsed) ? parsed : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "before must be a ULID.");
        }

        TimelineResponse response = new();
        response.Posts.AddRange(await ToPostsAsync(reader, await reader.TimelineAsync(limit is < 1 or > 500 ? 50 : limit, cursor, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false));
        return response;
    }

    /// <summary>One post, chat message or comment by its key (<c>daemon.proto</c> GetRecord).</summary>
    public async Task<TimelinePost> GetRecordAsync(RecordTarget key, CancellationToken cancellationToken)
    {
        Index.IIndexReader reader = RunningReader();
        return await reader.RecordAsync(key, cancellationToken).ConfigureAwait(false) is { } record
            ? (await ToPostsAsync(reader, [record], cancellationToken).ConfigureAwait(false))[0]
            : throw new DaemonRefusedException(DaemonRefusal.NotFound, "That record isn't held here.");
    }

    /// <summary>Full-text search over held posts, chat messages and comments (<c>daemon.proto</c> Search).</summary>
    public async Task<SearchResponse> SearchAsync(string words, int limit, CancellationToken cancellationToken)
    {
        Index.IIndexReader reader = RunningReader();
        SearchResponse response = new();
        response.Results.AddRange(await ToPostsAsync(reader, await reader.SearchAsync(words ?? string.Empty, limit is < 1 or > 500 ? 50 : limit, cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false));
        return response;
    }

    /// <summary>Moves a feed's read marker (<c>daemon.proto</c> MarkRead): a self event every own device follows.</summary>
    public async Task<MarkReadResponse> MarkReadAsync(IdentityKey owner, FeedName feed, Ulid upto, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(feed);
        RunningReader();
        return new MarkReadResponse { Moved = await _friends.MarkReadAsync(feed.FeedId(owner), upto, cancellationToken).ConfigureAwait(false) };
    }

    /// <summary>Unread posts and chat messages per friend's feed (<c>daemon.proto</c> Unread).</summary>
    public async Task<UnreadResponse> UnreadAsync(CancellationToken cancellationToken)
    {
        Index.IIndexReader reader = RunningReader();
        IdentityKey self = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
        IReadOnlyDictionary<string, int> unread = await reader.UnreadAsync(cancellationToken).ConfigureAwait(false);
        UnreadResponse response = new();
        foreach ((IdentityKey owner, FeedName feed) in await reader.FeedsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (owner != self && unread.TryGetValue(feed.FeedId(owner).ToHex(), out int count) && count > 0)
            {
                response.Feeds.Add(new UnreadFeed { FeedOwner = owner.ToString(), Feed = feed.Name, Unread = (uint)count });
            }
        }

        return response;
    }

    /// <summary>Someone's profile, as their <c>main</c> feed held here has it (<c>daemon.proto</c> GetProfile).</summary>
    public async Task<Profile> GetProfileAsync(IdentityKey identity, CancellationToken cancellationToken)
    {
        return await RunningReader().ProfileAsync(identity, cancellationToken).ConfigureAwait(false) is { } profile
            ? new Profile { Identity = identity.ToString(), Name = profile.Name, Bio = profile.Bio, Avatar = profile.Avatar ?? string.Empty }
            : throw new DaemonRefusedException(DaemonRefusal.NotFound, "No profile of theirs is held here.");
    }

    /// <summary>The friend list, with when each was last synced (<c>daemon.proto</c> ListFriends).</summary>
    public async Task<FriendList> ListFriendsAsync(CancellationToken cancellationToken)
    {
        FriendList list = await _friends.ListAsync(cancellationToken).ConfigureAwait(false);
        if (_indexer.Reader is { } reader)
        {
            IReadOnlyDictionary<IdentityKey, DateTimeOffset> synced = await reader.LastSyncedAsync(cancellationToken).ConfigureAwait(false);
            foreach (Friend friend in list.Friends)
            {
                if (IdentityKey.TryParse(friend.Identity, out IdentityKey identity) && synced.TryGetValue(identity, out DateTimeOffset at))
                {
                    friend.LastSynced = Rfc3339.Format(at);
                }
            }
        }

        return list;
    }

    /// <summary>The kept sync warnings and the quota pauses in effect, newest first (<c>daemon.proto</c> ListSyncWarnings).</summary>
    public SyncWarningList ListSyncWarnings()
    {
        SyncWarningList list = new();
        list.Warnings.AddRange(_quarantine?.List().Select(ToWarning) ?? []);
        list.Warnings.AddRange(_sync.QuotaPauses.Select(p => new SyncWarning
        {
            Kind = SyncWarningKind.Quota,
            Owner = p.Owner.ToString(),
            Feed = p.Feed.Name,
            Detail = p.Reason,
            Time = Rfc3339.Format(p.Since),
        }));
        SyncWarningList sorted = new();
        sorted.Warnings.AddRange(list.Warnings.OrderByDescending(w => w.Time, StringComparer.Ordinal));
        return sorted;
    }

    private Index.IIndexReader RunningReader()
    {
        return _state == DaemonState.Running && _indexer.Reader is { } reader ? reader : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
    }

    /// <summary>Records as clients see them, each with the user's own reactions to it (TODO 5.24).</summary>
    private async Task<IReadOnlyList<TimelinePost>> ToPostsAsync(Index.IIndexReader reader, IReadOnlyList<Index.IndexedRecord> records, CancellationToken cancellationToken)
    {
        IReadOnlyList<Index.PersonReaction> own = _keys.ReadIdentity() is { } self
            ? await reader.ReactionsByAsync(self, [.. records.Select(r => r.Key)], cancellationToken).ConfigureAwait(false)
            : [];
        ILookup<RecordTarget, string> byPost = own.ToLookup(r => r.Target, r => r.Reaction);
        List<TimelinePost> posts = [];
        foreach (Index.IndexedRecord record in records)
        {
            TimelinePost post = ToPost(record);
            post.OwnReactions.AddRange(byPost[record.Key].Distinct(StringComparer.Ordinal));
            posts.Add(post);
        }

        return posts;
    }

    private static TimelinePost ToPost(Index.IndexedRecord record)
    {
        return new TimelinePost
        {
            FeedOwner = record.FeedOwner.ToString(),
            Feed = record.Feed.Name,
            Author = record.Key.Author.ToString(),
            Id = record.Key.Id.ToString(),
            AuthorName = record.AuthorName ?? string.Empty,
            Body = record.Body,
            Edited = record.Edited,
            Attachments = (uint)record.Attachments.Count,
            AttachmentsHere = (uint)record.Attachments.Count(a => a.State == Index.MediaState.Present),
            Comments = (uint)record.CommentCount,
            Reactions = (uint)record.ReactionCount,
            AttachmentList = { record.Attachments.Select(ToInfo) },
            Kind = record.Kind switch { RecordKind.Chat => "chat", RecordKind.Comment => "comment", _ => "post" },
            Generator = ShownGenerator(record.Generator),
        };
    }

    /// <summary>
    /// The <c>generator</c> clients show as "via &lt;plugin&gt;": only a well-formed <c>&lt;plugin id&gt;/&lt;version&gt;</c>
    /// (SPEC §6.1). The field is free text in a friend's signed record, so anything else (control characters, terminal
    /// escapes, a long made-up label) is shown as nothing; the record itself keeps it.
    /// </summary>
    internal static string ShownGenerator(string? generator) =>
        generator is not null && GeneratorPattern().IsMatch(generator) ? generator : string.Empty;

    [System.Text.RegularExpressions.GeneratedRegex("^[a-z0-9][a-z0-9.-]{0,127}/[0-9][0-9A-Za-z.+-]{0,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex GeneratorPattern();

    /// <summary>Sends a chat message to an accepted friend (<c>daemon.proto</c> SendChat).</summary>
    public Task<PublishedPost> SendChatAsync(IdentityKey friend, string body, IReadOnlyList<string> attachmentFiles, CancellationToken cancellationToken, string? generator = null)
    {
        if (_state != DaemonState.Running)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        }

        return _friends.AcceptedFriends().Contains(friend)
            ? _publisher.SendChatAsync(friend, body, attachmentFiles, cancellationToken, generator)
            : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Messages go to friends only.");
    }

    /// <summary>One conversation, both directions, newest first (<c>daemon.proto</c> Chat).</summary>
    public async Task<ChatResponse> ChatAsync(IdentityKey friend, int limit, string before, CancellationToken cancellationToken)
    {
        Index.IIndexReader reader = _state == DaemonState.Running && _indexer.Reader is { } r ? r : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        IdentityKey self = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
        Ulid? cursor = null;
        if (!string.IsNullOrEmpty(before))
        {
            cursor = Ulid.TryParse(before, out Ulid parsed) ? parsed : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "before must be a ULID.");
        }

        ChatResponse response = new();
        foreach (Index.IndexedRecord message in await reader.ChatAsync(self, friend, limit is < 1 or > 500 ? 50 : limit, cursor, cancellationToken).ConfigureAwait(false))
        {
            response.Messages.Add(new ChatMessage
            {
                Author = message.Key.Author.ToString(),
                Id = message.Key.Id.ToString(),
                Body = message.Body,
                Edited = message.Edited,
                Attachments = (uint)message.Attachments.Count,
                AttachmentsHere = (uint)message.Attachments.Count(a => a.State == Index.MediaState.Present),
                AttachmentList = { message.Attachments.Select(ToInfo) },
                Generator = ShownGenerator(message.Generator),
            });
        }

        return response;
    }

    /// <summary>Comments on an own or a friend's post (<c>daemon.proto</c> Comment).</summary>
    public Task<PublishedPost> CommentAsync(RecordTarget post, string body, CancellationToken cancellationToken)
    {
        RequireOwnOrFriend(post);
        return _publisher.CommentAsync(post, body, cancellationToken);
    }

    /// <summary>
    /// Reacts to an own or a friend's post (<c>daemon.proto</c> React). Returns the reaction's ULID: the one there is, if
    /// the user reacted like that already.
    /// </summary>
    public async Task<Ulid> ReactAsync(RecordTarget post, string reaction, CancellationToken cancellationToken)
    {
        RequireOwnOrFriend(post);
        if (_indexer.Reader is { } reader && _keys.ReadIdentity() is { } self
            && (await reader.ReactionsByAsync(self, [post], cancellationToken).ConfigureAwait(false)).FirstOrDefault(r => r.Reaction == reaction) is { } same)
        {
            return same.Id;
        }

        return (await _publisher.ReactAsync(post, reaction, cancellationToken).ConfigureAwait(false)).Id;
    }

    /// <summary>Takes back the user's own reaction (<c>daemon.proto</c> Unreact): how many records of it there were.</summary>
    public Task<int> UnreactAsync(RecordTarget post, string reaction, CancellationToken cancellationToken)
    {
        RequireOwnOrFriend(post);
        return _publisher.UnreactAsync(post, reaction, cancellationToken);
    }

    /// <summary>The live comments on a post, oldest first, from the index (<c>daemon.proto</c> Comments).</summary>
    public async Task<CommentsResponse> CommentsAsync(RecordTarget post, CancellationToken cancellationToken)
    {
        Index.IIndexReader reader = _state == DaemonState.Running && _indexer.Reader is { } r ? r : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        CommentsResponse response = new();
        foreach (Index.IndexedRecord comment in await reader.CommentsAsync(post, cancellationToken).ConfigureAwait(false))
        {
            response.Comments.Add(new PostComment
            {
                Author = comment.Key.Author.ToString(),
                AuthorName = comment.AuthorName ?? string.Empty,
                Id = comment.Key.Id.ToString(),
                Body = comment.Body,
                Edited = comment.Edited,
            });
        }

        IdentityKey? self = _keys.ReadIdentity();
        foreach (Index.ReactionCount reaction in await reader.ReactionsAsync(post, cancellationToken).ConfigureAwait(false))
        {
            response.Reactions.Add(new PostReaction { Reaction = reaction.Reaction, Count = (uint)reaction.Count, Own = self is { } me && reaction.Authors.Contains(me) });
        }

        return response;
    }

    /// <summary>Edits an own record (<c>daemon.proto</c> EditRecord).</summary>
    public Task<PublishedPost> EditAsync(Ulid id, string body, IReadOnlyList<string> keep, IReadOnlyList<string> add, CancellationToken cancellationToken, string? generator = null)
    {
        return _state == DaemonState.Running ? _publisher.EditAsync(id, body, keep, add, cancellationToken, generator) : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
    }

    /// <summary>Deletes an own record (<c>daemon.proto</c> DeleteRecord).</summary>
    public Task<PublishedPost> DeleteAsync(Ulid id, CancellationToken cancellationToken, string? generator = null)
    {
        return _state == DaemonState.Running ? _publisher.DeleteAsync(id, cancellationToken, generator) : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
    }

    private void RequireOwnOrFriend(RecordTarget post)
    {
        ArgumentNullException.ThrowIfNull(post);
        if (_state != DaemonState.Running)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        }

        if (post.Author != _keys.ReadIdentity() && !_friends.AcceptedFriends().Contains(post.Author))
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Only your own and your friends' posts can be answered.");
        }
    }

    /// <summary>Asks every friend for heads now (<c>daemon.proto</c> SyncNow).</summary>
    public Task<int> SyncNowAsync(CancellationToken cancellationToken)
    {
        return _state == DaemonState.Running ? _sync.SyncNowAsync(cancellationToken) : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
    }

    /// <summary>The friend flow (SPEC §9.3); it works while running.</summary>
    public FriendService Friends => _friends;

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

    /// <summary>
    /// Starts joining an existing account (SPEC §3.5, <c>daemon.proto</c> StartJoin): new device keys, in memory only,
    /// the network with this device's endpoint, and a pairing offer that answers only pairing messages. Nothing is
    /// written until an existing device delivered the device list.
    /// </summary>
    /// <param name="passphrase">Protects the new keys.</param>
    /// <param name="deviceName">The device's name.</param>
    /// <param name="cancellationToken">Cancels the start.</param>
    /// <param name="only">Join only in this role (TODO 5.10a); <see langword="null"/> for the one the existing device's user chooses.</param>
    public async Task<Status> StartJoinAsync(string passphrase, string? deviceName, CancellationToken cancellationToken, DeviceRole only = DeviceRole.Unspecified)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A passphrase is needed to protect this device's keys.");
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

            DeviceSecrets secrets = DeviceSecrets.Generate();
            SetState(DaemonState.Starting);
            try
            {
                await OpenNetworkAsync(secrets, cancellationToken).ConfigureAwait(false);
                NetworkAddresses addresses = await _network!.GetAddressesAsync(cancellationToken).ConfigureAwait(false);
                using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(secrets.EndpointSeed);
                using Ed25519KeyPair signing = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
                PairOffer offer = PairOffer.Create(
                    Publishing.Genesis.DeviceName(deviceName ?? Environment.MachineName), new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey),
                    new KemKey(X25519.PublicKeyFromSecret(secrets.KemSecret)), [.. addresses.Direct.Take(16)], _clock.GetUtcNow());
                JoinSession join = new(offer, secrets, _clock, CompleteJoinAsync);
                join.Claimed += (_, _) => Publish(new DaemonEvent { StatusChanged = GetStatus() });
                _join = join;
                _joinPassphrase = passphrase;
                _joinOnly = only == DeviceRole.Unspecified ? null : RoleOf(only);
                _network.SetRequestHandler(join.HandleAsync);
                _ = Task.Run(() => ExpireJoinAsync(join), CancellationToken.None);
            }
            catch (Exception e) when (e is NetworkException or IOException or InvalidOperationException)
            {
                await StopNetworkAsync().ConfigureAwait(false);
                SetState(DaemonState.NoIdentity);
                throw new DaemonRefusedException(DaemonRefusal.Unavailable, $"The network couldn't start: {e.Message}");
            }

            SetState(DaemonState.Pairing);
            return GetStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The new device's user compared the codes (<c>daemon.proto</c> ConfirmJoin). A mismatch withdraws the offer,
    /// since another account may have scanned it.
    /// </summary>
    public async Task<Status> ConfirmJoinAsync(bool codesMatch, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            JoinSession join = _state == DaemonState.Pairing && _join is not null ? _join : throw new DaemonRefusedException(DaemonRefusal.WrongState, "This device isn't pairing.");
            if (!join.Decide(codesMatch))
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, join.ClaimedBy is null ? "No device has scanned the pairing code yet." : "The codes were already confirmed.");
            }

            if (!codesMatch)
            {
                await EndJoinAsync("The codes didn't match, so the pairing code was withdrawn.").ConfigureAwait(false);
            }

            return GetStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Withdraws the pairing offer (<c>daemon.proto</c> CancelJoin).</summary>
    public async Task<Status> CancelJoinAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == DaemonState.Pairing)
            {
                await EndJoinAsync(string.Empty).ConfigureAwait(false);
            }

            return GetStatus();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The device a pairing code would add, and the code to compare (<c>daemon.proto</c> PreviewDevice).</summary>
    public DevicePreview PreviewDevice(string pairingUri)
    {
        IdentityKey identity = _state == DaemonState.Running && _keys.ReadIdentity() is IdentityKey i ? i : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        PairOffer offer = ReadOffer(pairingUri);
        return new DevicePreview { Name = offer.Name, Endpoint = offer.Endpoint.ToString(), Code = offer.ConfirmationCodeFor(identity), Expires = Rfc3339.Format(offer.Expires) };
    }

    /// <summary>Adds the device of a scanned pairing code (<c>daemon.proto</c> AddDevice).</summary>
    public async Task<DeviceInfo> AddDeviceAsync(string pairingUri, DeviceRole role, IdentityUnlock unlock, bool canAddDevices, CancellationToken cancellationToken)
    {
        INetworkTransport network = _state == DaemonState.Running && _network is not null ? _network : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        DeviceSecrets secrets = _secrets ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
        PairOffer offer = ReadOffer(pairingUri);
        CoreRole coreRole = RoleOf(role);
        IReadOnlyList<DeviceList> rivals = await _sync.RefreshOwnDevicesAsync(cancellationToken).ConfigureAwait(false);
        DeviceEntry entry = await _adder.AddAsync(network, secrets, identity, offer, coreRole, unlock, canAddDevices, cancellationToken, rivals).ConfigureAwait(false);
        return ToInfo(entry, _own.Current, network.LocalEndpoint);
    }

    /// <summary>
    /// Restores an identity from its 24-word recovery phrase onto this device (SPEC §3.6, <c>daemon.proto</c> Restore):
    /// new device keys, this device the primary. With a folder backup (the identity's feeds are here), the device list
    /// is signed at the next <c>seq</c> at once, the device starts, and friends get <c>DEVICE_ANNOUNCE</c>. Without one,
    /// the state becomes <c>RESTORING</c> until a friend's invite is scanned (<see cref="RecoverWithFriendAsync"/>), since
    /// the current device list can't be guessed.
    /// </summary>
    public async Task<Status> RestoreAsync(string recoveryPhrase, string passphrase, string? deviceName, bool identityOffline, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A passphrase is needed to protect this device's keys.");
        }

        if (!RecoveryPhrase.TryParse(recoveryPhrase, out byte[]? seed, out string? phraseError))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"That recovery phrase can't be used: {phraseError}");
        }

        RestoreSession? session = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != DaemonState.NoIdentity || _keys.HasAnyKeys)
            {
                throw new DaemonRefusedException(DaemonRefusal.AlreadyExists, "This folder already has keys: unlock it, or restore into an empty folder.");
            }

            session = new RestoreSession(seed, passphrase, identityOffline);
            FolderLayout layout = new(_options.Folder, session.Identity);
            bool hasBackup = FeedLoader.TryLoadDevices(layout, session.Identity, out DeviceList? held, out _);
            if (!hasBackup && File.Exists(layout.FileInFeed(session.Identity, FeedName.Main, "devices.json")))
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "The feeds in this folder belong to another identity, or their device list is damaged.");
            }

            DeviceSecrets secrets = DeviceSecrets.Generate();
            SetState(DaemonState.Starting);
            try
            {
                await OpenNetworkAsync(secrets, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is NetworkException or IOException or InvalidOperationException)
            {
                await StopNetworkAsync().ConfigureAwait(false);
                SetState(DaemonState.NoIdentity);
                throw new DaemonRefusedException(DaemonRefusal.Unavailable, $"The network couldn't start: {e.Message}");
            }

            session.Entry = Recovery.Entry(secrets, session.Identity, deviceName ?? Environment.MachineName, _clock.GetUtcNow());
            if (!hasBackup)
            {
                _restore = session;
                session = null;
                SetState(DaemonState.Restoring);
                return GetStatus();
            }

            // The backup's list, this device added as the primary (SPEC §3.6 step 2), then friends are told.
            DeviceList list = Recovery.Sign(session.IdentityKey, [held!], session.Entry);
            await FinishRestoreAsync(session, list, cancellationToken).ConfigureAwait(false);
            foreach (IdentityKey friend in _friends.AcceptedFriends())
            {
                if (_contacts.Get(friend) is { } contact)
                {
                    list = (await AnnounceUntilSettledAsync(session, list, friend, contact.Endpoints, new AddressHints(contact.Addresses, contact.Relay), cancellationToken).ConfigureAwait(false)).List;
                }
            }

            return GetStatus();
        }
        finally
        {
            session?.Dispose();
            _gate.Release();
        }
    }

    /// <summary>
    /// Presents this device to the friend whose invite was scanned (SPEC §3.6 step 3, <c>daemon.proto</c>
    /// RecoverWithFriend). While <c>RESTORING</c>, it learns the current device list from the friend, signs the next
    /// version with this device as the primary, and starts. While <c>RUNNING</c>, it presents the current list again
    /// (opening the identity key with <paramref name="unlock"/>). The friend's user then approves the device.
    /// </summary>
    public async Task<Status> RecoverWithFriendAsync(string inviteUri, IdentityUnlock unlock, CancellationToken cancellationToken)
    {
        if (!Invite.TryParseUri(inviteUri?.Trim(), out Invite? invite, out string? inviteError))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"That isn't a valid invite: {inviteError}.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        RestoreSession? opened = null;
        try
        {
            AddressHints hints = new(invite.Addresses, invite.Relay);
            if (_state == DaemonState.Restoring && _restore is { } restoring)
            {
                // No list is known: the first announcement (never published) only asks for the friend's held one.
                (AnnounceOutcome outcome, string detail, DeviceList list) =
                    await AnnounceUntilSettledAsync(restoring, Recovery.Sign(restoring.IdentityKey, [], restoring.Entry!), invite.Identity, invite.Endpoints, hints, cancellationToken, publish: false)
                        .ConfigureAwait(false);
                RefuseUnlessAccepted(outcome, detail);
                _recoverySources.Add(invite);
                _restore = null;
                try
                {
                    await FinishRestoreAsync(restoring, list, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    restoring.Dispose();
                }

                return GetStatus();
            }

            if (_state != DaemonState.Running || _network is null)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "Restore first (or unlock).");
            }

            IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
            byte[] seed = await unlock.OpenAsync(_keys, identity, "present this device again", cancellationToken).ConfigureAwait(false);
            opened = new RestoreSession(seed, string.Empty, identityOffline: false, takesPrimary: false);
            (AnnounceOutcome again, string why, _) = await AnnounceUntilSettledAsync(opened, _own.Current, invite.Identity, invite.Endpoints, hints, cancellationToken).ConfigureAwait(false);
            RefuseUnlessAccepted(again, why);
            _recoverySources.Add(invite);
            await _friends.RefreshPeersAsync().ConfigureAwait(false);
            return GetStatus();
        }
        finally
        {
            opened?.Dispose();
            _gate.Release();
        }
    }

    /// <summary>Friends' new devices waiting for approval (<c>daemon.proto</c> ListDeviceRequests).</summary>
    public DeviceRequestList ListDeviceRequests()
    {
        INetworkTransport network = _state == DaemonState.Running && _network is not null ? _network : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        DeviceRequestList response = new();
        foreach (DeviceRequest request in _deviceRequests.List())
        {
            PendingDeviceList item = new() { Identity = request.Devices.Identity.ToString(), Seq = (ulong)request.Devices.Seq, List = request.Devices.PayloadHash.ToString() };
            item.NewDevices.AddRange(request.NewDevices.Select(d => ToInfo(d, request.Devices, network.LocalEndpoint)));
            response.Requests.Add(item);
        }

        return response;
    }

    /// <summary>Approves or declines a friend's new devices (<c>daemon.proto</c> DecideDeviceRequest).</summary>
    /// <param name="friend">The friend.</param>
    /// <param name="approve">Yes or no.</param>
    /// <param name="list">The list the user saw (<c>PendingDeviceList.list</c>); nothing is decided about another one. Empty: whichever waits.</param>
    /// <param name="cancellationToken">Cancels it.</param>
    public async Task<bool> DecideDeviceRequestAsync(IdentityKey friend, bool approve, string list, CancellationToken cancellationToken)
    {
        if (_state != DaemonState.Running)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        }

        return approve ? await _deviceRequests.ApproveAsync(friend, list, cancellationToken).ConfigureAwait(false) : _deviceRequests.Reject(friend, list);
    }

    /// <summary>
    /// Revokes a lost device (SPEC §3.2, <c>daemon.proto</c> RevokeDevice): what it wrote after <paramref name="lostAt"/>
    /// (by this device's receive times) stops being valid everywhere, and it can no longer connect or fetch.
    /// </summary>
    public async Task<DeviceInfo> RevokeDeviceAsync(string endpoint, DateTimeOffset? lostAt, IdentityUnlock unlock, CancellationToken cancellationToken)
    {
        INetworkTransport network = _state == DaemonState.Running && _network is not null ? _network : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        DeviceSecrets secrets = _secrets ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
        EndpointKey target = EndpointKey.TryParse(endpoint, out EndpointKey parsed) ? parsed : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "That isn't a device endpoint (bbe1…).");
        IReadOnlyList<DeviceList> rivals = await _sync.RefreshOwnDevicesAsync(cancellationToken, target).ConfigureAwait(false);
        DeviceEntry revoked = await _revoker.RevokeAsync(secrets, identity, network.LocalEndpoint, target, lostAt, unlock, cancellationToken, rivals).ConfigureAwait(false);
        return ToInfo(revoked, _own.Current, network.LocalEndpoint);
    }

    /// <summary>Makes another device the primary (SPEC §3.2.1, <c>daemon.proto</c> MakePrimary).</summary>
    public async Task<DeviceInfo> MakePrimaryAsync(string endpoint, IdentityUnlock unlock, CancellationToken cancellationToken)
    {
        INetworkTransport network = _state == DaemonState.Running && _network is not null ? _network : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        DeviceSecrets secrets = _secrets ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
        EndpointKey target = EndpointKey.TryParse(endpoint, out EndpointKey parsed) ? parsed : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "That isn't a device endpoint (bbe1…).");
        IReadOnlyList<DeviceList> rivals = await _sync.RefreshOwnDevicesAsync(cancellationToken).ConfigureAwait(false);
        DeviceEntry promoted = await _revoker.MakePrimaryAsync(secrets, identity, target, unlock, cancellationToken, rivals).ConfigureAwait(false);
        return ToInfo(promoted, _own.Current, network.LocalEndpoint);
    }

    /// <summary>
    /// Merges every version of the own device list held at the current <c>seq</c> into one, signed at the next (SPEC §3.2
    /// convergence, <c>daemon.proto</c> MergeDevices). Nothing is signed if they already agree.
    /// </summary>
    public async Task<DeviceListResponse> MergeDevicesAsync(IdentityUnlock unlock, CancellationToken cancellationToken)
    {
        DeviceSecrets secrets = _secrets ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
        IReadOnlyList<DeviceList> rivals = await _sync.RefreshOwnDevicesAsync(cancellationToken).ConfigureAwait(false);
        await _revoker.MergeAsync(secrets, identity, rivals, unlock, cancellationToken).ConfigureAwait(false);
        return ListDevices();
    }

    /// <summary>The account's devices (<c>daemon.proto</c> ListDevices).</summary>
    public DeviceListResponse ListDevices()
    {
        INetworkTransport network = _state == DaemonState.Running && _network is not null ? _network : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        DeviceList devices = _own.Current;
        DeviceListResponse response = new() { Seq = (ulong)devices.Seq };
        Dictionary<EndpointKey, DateTimeOffset> seen = LastSeen(devices);
        DateTimeOffset now = _clock.GetUtcNow();
        response.Devices.AddRange(devices.Devices.Select(d =>
        {
            DeviceInfo info = ToInfo(d, devices, network.LocalEndpoint);
            info.LastSeen = d.Endpoint == network.LocalEndpoint ? Rfc3339.Format(now) : seen.TryGetValue(d.Endpoint, out DateTimeOffset at) ? Rfc3339.Format(at) : string.Empty;
            return info;
        }));
        return response;
    }

    /// <summary>When each own device last published its presence: its verified presence document in the main feed.</summary>
    private Dictionary<EndpointKey, DateTimeOffset> LastSeen(DeviceList devices)
    {
        Dictionary<EndpointKey, DateTimeOffset> seen = [];
        if (_keys.ReadIdentity() is not { } identity)
        {
            return seen;
        }

        string directory = Path.Combine(new FolderLayout(_options.Folder, identity).FeedDirectory(identity, FeedName.Main), "presence");
        if (!Directory.Exists(directory))
        {
            return seen;
        }

        foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                if (Core.State.PresenceDocument.TryParse(File.ReadAllBytes(file), out Core.State.PresenceDocument? presence, out _)
                    && presence.CheckBinding(devices, $"presence/{Path.GetFileName(file)}") is null)
                {
                    seen[presence.Endpoint] = presence.Time;
                }
            }
            catch (IOException)
            {
                // Being replaced by a sync: the next listing reads it.
            }
        }

        return seen;
    }

    /// <summary>Events from the moment of this call.</summary>
    /// <param name="cancellationToken">Ends the watching.</param>
    /// <param name="statusFirst">
    /// Begin with where the daemon stands now. It's read once the events are being kept, so no change falls between the two:
    /// who asks for the status separately can be answered before the watching begins, and miss one for good (TODO 5.37).
    /// </param>
    public IAsyncEnumerable<DaemonEvent> WatchAsync(CancellationToken cancellationToken, bool statusFirst = false)
    {
        Channel<DaemonEvent> channel = Channel.CreateBounded<DaemonEvent>(new BoundedChannelOptions(1024) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        lock (_subscribersLock)
        {
            _subscribers.Add(channel);
        }

        return ReadAsync(channel, statusFirst, cancellationToken);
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

    /// <summary>
    /// Protects the device key as <c>unlock.mode</c> says, now that it's open (SPEC §3.4): a node switched to
    /// <c>plaintext</c> or <c>keyring</c> unlocks unattended from its next start; switched back to <c>passphrase</c>, the
    /// passphrase given now protects it again. A mode that can't be applied leaves the key as it was, and says why.
    /// </summary>
    private static CoreRole RoleOf(DeviceRole role) => role switch
    {
        DeviceRole.Unspecified or DeviceRole.Full => CoreRole.Full,
        DeviceRole.Node => CoreRole.Node,
        DeviceRole.Storage => CoreRole.Storage,
        _ => throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Unknown role."),
    };

    private void ProtectAsSettingsSay(DeviceSecrets secrets, string passphrase)
    {
        if (_settings is not { } settings)
        {
            return;
        }

        try
        {
            if (_keys.Reprotect(secrets, settings.Unlock.Mode, passphrase))
            {
                LogReprotected(_logger, settings.Unlock.Mode);
            }
        }
        catch (InvalidOperationException e)
        {
            LogNotReprotected(_logger, settings.Unlock.Mode, e.Message);
        }
    }

    /// <summary>
    /// Unlocks without anyone there (<c>bitbookd --headless</c>, TODO 4.10): when the device key opens unattended
    /// (<c>keyring</c> or <c>plaintext</c>). Otherwise the daemon waits, locked, for <c>bitbook unlock</c>.
    /// </summary>
    public async Task UnlockUnattendedAsync(CancellationToken cancellationToken)
    {
        if (_state != DaemonState.Locked)
        {
            return;
        }

        if (!_keys.OpensUnattended)
        {
            LogNeedsPassphrase(_logger);
            return;
        }

        try
        {
            await UnlockAsync(string.Empty, cancellationToken).ConfigureAwait(false);
        }
        catch (DaemonRefusedException e)
        {
            LogUnattendedFailed(_logger, e.Message);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The device key is now protected as unlock.mode = {Mode} says.")]
    private static partial void LogReprotected(ILogger logger, UnlockMode mode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "unlock.mode = {Mode} wasn't applied: {Reason}")]
    private static partial void LogNotReprotected(ILogger logger, UnlockMode mode, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Headless, but the device key needs a passphrase: run `bitbook unlock`, or set unlock.mode to plaintext or keyring and unlock once.")]
    private static partial void LogNeedsPassphrase(ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "The unattended unlock failed: {Reason}")]
    private static partial void LogUnattendedFailed(ILogger logger, string reason);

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
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "This device key is protected in a way this version of BitBook doesn't know.");
            case UnlockFailure.KeyringUnavailable:
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "The device key is in the OS keyring, which didn't give it (locked or missing). Unlock the keyring, then try again.");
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
        await OpenNetworkAsync(secrets, cancellationToken).ConfigureAwait(false);
        await StartServicesAsync(secrets, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts the network with this device's endpoint key, and nothing else yet (pairing needs only this).</summary>
    private async Task OpenNetworkAsync(DeviceSecrets secrets, CancellationToken cancellationToken)
    {
        await RefreshSettingsAsync(cancellationToken).ConfigureAwait(false);
        _secrets = secrets;
        _network = _networks.Create(secrets.EndpointSeed);
        _networkEvents = new CancellationTokenSource();
        CancellationToken stopped = _networkEvents.Token;
        IAsyncEnumerable<NetworkEvent> events = _network.SubscribeAsync(stopped);
        _ = Task.Run(() => ForwardNetworkEventsAsync(events, stopped), CancellationToken.None);
        NetworkOptions options = NetworkOptions.From(_settings!.Network) with { PreferredPort = Networking.KeptPort.Read(_options.Folder) };
        if (_options.BindAddresses.Count > 0)
        {
            options = options with { BindAddresses = _options.BindAddresses };
        }

        if (options.Dht && _keys.ReadIdentity() is IdentityKey known)
        {
            // Friends' and other own devices' DHT nodes, from the presence documents held here (SPEC §10.1, E10).
            using Ed25519KeyPair self = Ed25519KeyPair.FromSeed(secrets.EndpointSeed);
            options = options with { DhtBootstrap = Presence.PresenceService.HeldDhtNodes(new FolderLayout(_options.Folder, known), new EndpointKey(self.PublicKey)) };
        }

        await _network.StartAsync(options, cancellationToken).ConfigureAwait(false);
        Networking.KeptPort.Write(_options.Folder, (await _network.GetAddressesAsync(cancellationToken).ConfigureAwait(false)).Port);
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(secrets.EndpointSeed);
        if (_network.LocalEndpoint != new EndpointKey(endpoint.PublicKey))
        {
            throw new InvalidOperationException("The network runs with another endpoint key than this device's.");
        }
    }

    /// <summary>Starts every service on the open network, for the folder's identity.</summary>
    private async Task StartServicesAsync(DeviceSecrets secrets, CancellationToken cancellationToken)
    {
        INetworkTransport network = _network ?? throw new InvalidOperationException("The network isn't open.");

        // The publisher first: starting the friend flow may publish (audience reconciliation), and that's announced.
        IdentityKey identity = _keys.ReadIdentity() ?? throw new InvalidOperationException("The folder has no identity.");
        DeviceList ownList = _own.Load(identity);
        network.SetRequestHandler(_router.HandleAsync);
        if (ownList.FindByEndpoint(network.LocalEndpoint) is { Role: CoreRole.Storage })
        {
            // A storage device holds and serves its owner's mirror feeds, and runs nothing that reads content (SPEC §11.4).
            _storageMode = _storage ?? throw new InvalidOperationException("This device is a storage device, but storage isn't available.");
            List<Uri> relays = [.. _settings!.Network.Relays.Select(r => new Uri(r))];
            await _relays.AttachAsync(network, relays, cancellationToken).ConfigureAwait(false);
            _storageMode.Limit((long)_settings.Storage.DiskCapGb * 1000 * 1000 * 1000);
            await _storageMode.StartAsync(network, identity, relays.FirstOrDefault(), cancellationToken).ConfigureAwait(false);

            // Where it is goes into its own chain of main, the only thing it signs (SPEC §3.2, §10.3).
            await _presence.StartAsync(network, secrets, identity, relays, cancellationToken).ConfigureAwait(false);
            _sweep?.Start(network, identity, _timings.RetentionInterval);
            LogUnlocked(_logger, network.LocalEndpoint);
            return;
        }

        await _indexer.StartAsync(identity, cancellationToken).ConfigureAwait(false);
        List<Uri> ownRelays = [.. _settings!.Network.Relays.Select(r => new Uri(r))];
        await _relays.AttachAsync(network, ownRelays, cancellationToken).ConfigureAwait(false);
        await _publisher.StartAsync(network, secrets, identity, (long)_settings!.Media.MaxAttachmentMb * 1024 * 1024, cancellationToken, _settings.Media.DownscaleVideo1080p).ConfigureAwait(false);
        await _access.StartAsync(network, identity, cancellationToken).ConfigureAwait(false);
        await _friends.StartAsync(network, secrets, ownRelays, cancellationToken).ConfigureAwait(false);
        await _presence.StartAsync(network, secrets, identity, ownRelays, cancellationToken).ConfigureAwait(false);
        await _watcher.StartAsync(secrets, identity, cancellationToken).ConfigureAwait(false);
        _copier.Start(secrets, identity);
        _mirrors?.Start(secrets, identity);
        _deviceRequests.Start(network, identity);
        await _sync.StartAsync(network, identity, _settings.Media, _watcher.InitialCheck, cancellationToken).ConfigureAwait(false);
        _retention?.Start(identity, _settings.Retention.Months, (long)_settings.Storage.DiskCapGb * 1000 * 1000 * 1000, _timings.RetentionInterval, _watcher.InitialCheck, _settings.Storage.TrashMonths);
        _snapshots?.Start(identity, Ed25519KeyPair.FromSeed(secrets.SigningSeed), TimeSpan.FromDays(_settings.Retention.SnapshotIntervalDays), _timings.SnapshotCheckInterval, network, _watcher.InitialCheck);
        _sweep?.Start(network, identity, _timings.RetentionInterval);
        LogUnlocked(_logger, network.LocalEndpoint);
    }

    private async Task StopNetworkAsync()
    {
        if (_sweep is not null)
        {
            await _sweep.StopAsync().ConfigureAwait(false);
        }

        if (_storageMode is { } storageMode)
        {
            // A storage device ran only the storage node (and the relays).
            _storageMode = null;
            await _presence.StopAsync().ConfigureAwait(false);
            await storageMode.StopAsync().ConfigureAwait(false);
            _relays.Detach();
        }
        else
        {
            if (_retention is not null)
            {
                await _retention.StopAsync().ConfigureAwait(false);
            }

            if (_snapshots is not null)
            {
                await _snapshots.StopAsync().ConfigureAwait(false);
            }

            await _sync.StopAsync().ConfigureAwait(false);
            _deviceRequests.Stop();
            if (_mirrors is not null)
            {
                await _mirrors.StopAsync().ConfigureAwait(false);
            }

            await _copier.StopAsync().ConfigureAwait(false);
            await _watcher.StopAsync().ConfigureAwait(false);
            await _presence.StopAsync().ConfigureAwait(false);
            await _friends.StopAsync().ConfigureAwait(false);
            _access.Stop();
            await _publisher.StopAsync().ConfigureAwait(false);
            _relays.Detach();
            await _indexer.StopAsync().ConfigureAwait(false);
        }

        _own.Unload();
        _join?.Close();
        _join = null;
        _joinPassphrase = null;
        _restore?.Dispose();
        _restore = null;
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

    /// <summary>
    /// Takes a verified <c>DEVICE_PAIR</c> (called by the join session before it acknowledges): the device list goes
    /// into this device's own chain of <c>main</c> first, then the keys are written, as after Init, so a folder with
    /// keys always has its device list. The services then start on the same network, so the acknowledgement gets out.
    /// </summary>
    private async Task<string?> CompleteJoinAsync(DevicePair pair, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state != DaemonState.Pairing || _secrets is not { } secrets || _joinPassphrase is not { } passphrase)
            {
                return "this device stopped pairing";
            }

            if (_joinOnly is { } only && pair.Role != only)
            {
                return only == CoreRole.Storage
                    ? "it only joins as a storage device, which keeps encrypted copies. Add it again, and choose that"
                    : $"it only joins with the role \"{only.ToString().ToLowerInvariant()}\". Add it again, and choose that";
            }

            SetAsideInterruptedInit(keep: pair.Identity);
            if (pair.Role == CoreRole.Storage)
            {
                // A storage device signs nothing but its presence (SPEC §3.2): it keeps the list it joined with locally.
                _own.KeepLocalCopy(pair.Devices);
                if (_join?.PairedBy is { } by)
                {
                    _sightings?.Note(by.Device, by.SeenAt);
                }
            }
            else
            {
                using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
                await _writer.PublishAsync(pair.Identity, FeedName.Main, signer, [new FileWrite("devices.json", "state", pair.Devices.StoredBytes)], cancellationToken).ConfigureAwait(false);
            }

            // Argon2id is CPU-heavy: keep it off the network's thread.
            await Task.Run(() => _keys.CommitJoined(pair.Identity, secrets, passphrase, pair.IdentitySeed), cancellationToken).ConfigureAwait(false);
            ProtectAsSettingsSay(secrets, passphrase);
            LogJoined(_logger, pair.Identity, pair.Role);
            _join = null;
            _joinPassphrase = null;
            SetState(DaemonState.Starting);
            _ = Task.Run(FinishJoinAsync, CancellationToken.None);
            return null;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogJoinFailed(_logger, e);
            return "the new device couldn't store the device list or its keys";
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Writes a restored device's first state, as Init and pairing do: the device list in its own chain of <c>main</c>,
    /// then the keys (the identity key too unless it stays offline), then the services start on the open network. The
    /// friend flow then takes over as the new primary (new epochs, a rebuilt friend list if there's no self feed).
    /// </summary>
    private async Task FinishRestoreAsync(RestoreSession session, DeviceList list, CancellationToken cancellationToken)
    {
        DeviceSecrets secrets = _secrets ?? throw new InvalidOperationException("The network isn't open.");
        using (Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed))
        {
            await _writer.PublishAsync(session.Identity, FeedName.Main, signer, [new FileWrite("devices.json", "state", list.StoredBytes)], cancellationToken).ConfigureAwait(false);
        }

        await Task.Run(() => _keys.CommitJoined(session.Identity, secrets, session.Passphrase, session.IdentityOffline ? [] : session.Seed), cancellationToken).ConfigureAwait(false);
        LogRestored(_logger, session.Identity, list.Seq);
        SetState(DaemonState.Starting);
        try
        {
            await StartServicesAsync(secrets, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NetworkException or IOException or InvalidOperationException)
        {
            await StopNetworkAsync().ConfigureAwait(false);
            LogNetworkFailed(_logger, e);
            SetState(DaemonState.Failed, $"Restored, but the network couldn't start: {e.Message}. Unlock to try again.");
            return;
        }

        SetState(DaemonState.Running);
    }

    /// <summary>
    /// Announces <paramref name="list"/> to a friend until it's accepted or refused: a held list that's the same or newer
    /// (<c>DEVICES_CURRENT</c>) is merged in and the next version signed (and published, once this device runs).
    /// </summary>
    private async Task<(AnnounceOutcome Outcome, string Detail, DeviceList List)> AnnounceUntilSettledAsync(
        RestoreSession session, DeviceList list, IdentityKey friend, IReadOnlyList<EndpointKey> endpoints, AddressHints hints, CancellationToken cancellationToken, bool publish = true)
    {
        INetworkTransport network = _network ?? throw new InvalidOperationException("The network isn't open.");
        for (int round = 0; round < 4; round++)
        {
            (AnnounceOutcome outcome, DeviceList? current, string detail) = await Recovery.AnnounceAsync(network, list, friend, endpoints, hints, cancellationToken).ConfigureAwait(false);
            if (outcome != AnnounceOutcome.Current || current is null)
            {
                LogAnnounced(_logger, friend, outcome, detail);
                return (outcome, detail, list);
            }

            list = session.Next(publish ? [list, current] : [current]);
            if (publish && _secrets is { } secrets)
            {
                using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
                await _writer.PublishAsync(session.Identity, FeedName.Main, signer, [new FileWrite("devices.json", "state", list.StoredBytes)], cancellationToken).ConfigureAwait(false);
            }
        }

        return (AnnounceOutcome.Refused, "the device lists didn't settle", list);
    }

    private static void RefuseUnlessAccepted(AnnounceOutcome outcome, string detail)
    {
        switch (outcome)
        {
            case AnnounceOutcome.Accepted:
                return;
            case AnnounceOutcome.Unreachable:
                throw new DaemonRefusedException(DaemonRefusal.Unavailable, $"The friend's devices couldn't be reached ({detail}).");
            default:
                throw new DaemonRefusedException(DaemonRefusal.WrongState, $"The friend's device refused: {detail}");
        }
    }

    /// <summary>Starts the services after pairing, on the network that paired.</summary>
    private async Task FinishJoinAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state != DaemonState.Starting || _secrets is not { } secrets)
            {
                return;
            }

            try
            {
                await StartServicesAsync(secrets, CancellationToken.None).ConfigureAwait(false);
                SetState(DaemonState.Running);
            }
            catch (Exception e) when (e is NetworkException or IOException or InvalidOperationException)
            {
                await StopNetworkAsync().ConfigureAwait(false);
                LogNetworkFailed(_logger, e);
                SetState(DaemonState.Failed, $"Paired, but the network couldn't start: {e.Message}. Unlock to try again.");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Withdraws the offer when it expires unused.</summary>
    private async Task ExpireJoinAsync(JoinSession join)
    {
        TimeSpan left = join.Offer.Expires - _clock.GetUtcNow();
        if (left > TimeSpan.Zero)
        {
            await Task.Delay(left, _clock).ConfigureAwait(false);
        }

        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return; // the daemon stopped meanwhile
        }

        try
        {
            if (_join == join && _state == DaemonState.Pairing)
            {
                await EndJoinAsync("The pairing code expired.").ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Ends pairing without an identity: the network stops and the new keys are forgotten (never written).</summary>
    private async Task EndJoinAsync(string problem)
    {
        await StopNetworkAsync().ConfigureAwait(false);
        SetState(DaemonState.NoIdentity, problem);
    }

    private static PairOffer ReadOffer(string? uri)
    {
        return PairOffer.TryParseUri(uri?.Trim(), out PairOffer? offer, out string? error)
            ? offer
            : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"That isn't a valid pairing code: {error}.");
    }

    private static DeviceInfo ToInfo(DeviceEntry entry, DeviceList list, EndpointKey self)
    {
        return new DeviceInfo
        {
            Name = entry.Name,
            Endpoint = entry.Endpoint.ToString(),
            Role = entry.Role switch { CoreRole.Node => DeviceRole.Node, CoreRole.Storage => DeviceRole.Storage, _ => DeviceRole.Full },
            Primary = entry.Endpoint == list.Primary,
            Revoked = entry.IsRevoked,
            ThisDevice = entry.Endpoint == self,
            Added = Rfc3339.Format(entry.Added),
        };
    }

    private Task ForwardNetworkEventsAsync(IAsyncEnumerable<NetworkEvent> events, CancellationToken cancellationToken)
    {
        return LongRunning.FollowAsync("forwarding network events", events, item =>
        {
            _transfers?.Observe(item);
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

            return Task.CompletedTask;
        }, _logger, cancellationToken);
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

    /// <summary>
    /// Downloads an attachment left for the user to ask for (<c>daemon.proto</c> FetchMedia, SPEC §14, TODO 3.5).
    /// </summary>
    public async Task<FetchMediaResponse> FetchMediaAsync(string feedOwner, string feed, string path, CancellationToken cancellationToken)
    {
        IdentityKey owner = IdentityKey.TryParse(feedOwner, out IdentityKey o) ? o : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "feed_owner must be an identity (bb1…).");
        FeedName name = FeedName.TryParse(feed, out FeedName? f) ? f : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "feed must be a feed name.");
        return new FetchMediaResponse { Path = await _sync.FetchMediaAsync(owner, name, path ?? string.Empty, cancellationToken).ConfigureAwait(false) };
    }

    /// <summary>The downloads running now (<c>daemon.proto</c> ListTransfers, TODO 3.7).</summary>
    public TransferList ListTransfers()
    {
        TransferList list = new();
        list.Transfers.AddRange(_transfers?.List() ?? []);
        return list;
    }

    private static AttachmentInfo ToInfo(Index.IndexedAttachment attachment)
    {
        return new AttachmentInfo
        {
            Path = attachment.Attachment.Path,
            Thumb = attachment.Attachment.Thumb ?? string.Empty,
            Mime = attachment.Attachment.Mime,
            Size = (ulong)attachment.Attachment.Size,
            State = attachment.State switch
            {
                Index.MediaState.Present => MediaState.Present,
                Index.MediaState.Downloading => MediaState.Downloading,
                Index.MediaState.Failed => MediaState.Failed,
                _ => MediaState.Missing,
            },
        };
    }

    private static SyncWarning ToWarning(Sync.SyncAlarm alarm)
    {
        return new SyncWarning
        {
            Kind = alarm.Kind switch
            {
                Sync.SyncAlarmKind.Fork => SyncWarningKind.Fork,
                Sync.SyncAlarmKind.StateFork => SyncWarningKind.StateFork,
                Sync.SyncAlarmKind.KeyClash => SyncWarningKind.KeyClash,
                Sync.SyncAlarmKind.DevicesDiverged => SyncWarningKind.DevicesDiverged,
                _ => SyncWarningKind.Conflict,
            },
            Owner = alarm.Owner.ToString(),
            Feed = alarm.Feed.Name,
            Device = alarm.Device?.ToString() ?? string.Empty,
            Detail = alarm.Detail,
            Evidence = alarm.Evidence,
            Time = alarm.Time is DateTimeOffset time ? Rfc3339.Format(time) : string.Empty,
        };
    }

    /// <summary>Tells every watcher something from outside the core (the plugin host, TODO 4.14).</summary>
    internal void Announce(DaemonEvent item) => Publish(item);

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

    private async IAsyncEnumerable<DaemonEvent> ReadAsync(Channel<DaemonEvent> channel, bool statusFirst, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            if (statusFirst)
            {
                yield return new DaemonEvent { StatusChanged = GetStatus() };
            }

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

    /// <summary>A profile name is 1 to 64 bytes of UTF-8 and a bio at most 4 KiB (SPEC §6.5).</summary>
    private static void CheckProfile(string? name, string? bio, bool optional)
    {
        if (optional && string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        int nameBytes = System.Text.Encoding.UTF8.GetByteCount(name?.Trim() ?? string.Empty);
        if (nameBytes is < 1 or > 64)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A name is 1 to 64 bytes of text.");
        }

        if (System.Text.Encoding.UTF8.GetByteCount(bio ?? string.Empty) > 4096)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "A bio is at most 4 KiB.");
        }
    }

    /// <summary>The current own profile, if any. It's this device's own writing, read back strictly.</summary>
    private ProfileRecord? ReadProfile(IdentityKey identity)
    {
        string path = new FolderLayout(_options.Folder, identity).FileInFeed(identity, FeedName.Main, "profile.md");
        return File.Exists(path) && RecordReader.TryRead(File.ReadAllBytes(path), out CoreRecord? record, out _) ? record as ProfileRecord : null;
    }

    /// <summary>
    /// Feeds without keys are what an interrupted Init leaves (the first batches are written before the keys). They're
    /// moved to <c>.local/quarantine/</c>, never deleted, so the new identity starts clean.
    /// </summary>
    /// <param name="keep">
    /// Feeds of this identity stay (a copied folder that pairs as a new device keeps its history, SPEC §3.7).
    /// </param>
    private void SetAsideInterruptedInit(IdentityKey? keep = null)
    {
        string feeds = Path.Combine(_options.Folder, "feeds");
        if (!Directory.Exists(feeds) || !Directory.EnumerateFileSystemEntries(feeds).Any())
        {
            return;
        }

        if (keep is IdentityKey identity && FeedLoader.TryLoadDevices(new FolderLayout(_options.Folder, identity), identity, out _, out _))
        {
            return;
        }

        string aside = Path.Combine(_options.Folder, ".local", "quarantine", $"feeds-without-keys-{_clock.GetUtcNow():yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        PatientFile.MoveDirectory(feeds, aside);
        LogSetAside(_logger, aside);
    }

    private static (BitBookSettings? Settings, string? Problem) LoadSettings(SettingsStore store, ILogger logger)
    {
        (BitBookSettings? settings, string? problem, IReadOnlyList<SettingsProblem> warnings) = store.Load();

        // Unknown keys and tables are kept and ignored with a warning (SPEC §15).
        foreach (SettingsProblem warning in warnings)
        {
            LogSettingsWarning(logger, warning.ToString());
        }

        return (settings, problem);
    }

    /// <summary>
    /// Reads <c>bitbook.toml</c> again before the network starts, with the self feed's shared values over it (SPEC §15),
    /// folded from the folder without the network, so the network and every service start with the effective values.
    /// </summary>
    /// <exception cref="InvalidOperationException">The file can't be used (E7).</exception>
    private async Task RefreshSettingsAsync(CancellationToken cancellationToken)
    {
        (BitBookSettings? file, string? problem) = LoadSettings(_settingsStore, _logger);
        if (file is null)
        {
            throw new InvalidOperationException(problem);
        }

        _settings = file;
        if (_keys.ReadIdentity() is not IdentityKey identity || !FeedLoader.TryLoadDevices(new FolderLayout(_options.Folder, identity), identity, out DeviceList? devices, out _))
        {
            return;
        }

        Friends.SelfFeedLog log = new(_options.Folder, identity, _writer, _clock);
        await log.LoadAsync(devices, cancellationToken).ConfigureAwait(false);
        _settings = _settingsStore.ApplyShared(log.State.Settings, out _) ?? file;
    }

    /// <summary>
    /// Follows the self feed's shared settings while running (a change here or on another own device, SPEC §15): writes
    /// them back to <c>bitbook.toml</c>, applies what applies at once, and tells clients.
    /// </summary>
    private void FollowSharedSettings(IReadOnlyDictionary<string, JsonValue> shared)
    {
        if (_state != DaemonState.Running || _settings is not { } before || _settingsStore.ApplyShared(shared, out _) is not { } after)
        {
            return;
        }

        ApplySettings(before, after);
    }

    /// <summary>Takes new effective settings: applies the live ones to the running services, and announces what changed.</summary>
    private void ApplySettings(BitBookSettings before, BitBookSettings after)
    {
        _settings = after;
        Dictionary<string, string> old = SettingsFile.Describe(before).ToDictionary(s => s.Key, s => Jcs.Serialize(s.Value), StringComparer.Ordinal);
        List<string> changed = [.. SettingsFile.Describe(after).Where(s => old[s.Key] != Jcs.Serialize(s.Value)).Select(s => s.Key)];
        if (changed.Count == 0)
        {
            return;
        }

        if (_state == DaemonState.Running)
        {
            _publisher.ConfigureLimits((long)after.Media.MaxAttachmentMb * 1024 * 1024, after.Media.DownscaleVideo1080p);
            _sync.ConfigureMedia(after.Media);
            if (_storageMode is { } storage)
            {
                // A storage device runs no retention: only its own limit applies there.
                storage.Limit((long)after.Storage.DiskCapGb * 1000 * 1000 * 1000);
            }
            else if (_retention is not null && changed.Any(k => k is "retention.months" or "storage.disk_cap_gb" or "storage.trash_months") && _keys.ReadIdentity() is IdentityKey identity)
            {
                _ = Task.Run(() => RestartRetentionAsync(identity, after), CancellationToken.None);
            }
        }

        SettingsChanged change = new();
        change.Keys.AddRange(changed);
        Publish(new DaemonEvent { Settings = change });
    }

    private async Task RestartRetentionAsync(IdentityKey identity, BitBookSettings settings)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_state == DaemonState.Running && _retention is not null)
            {
                await _retention.StopAsync().ConfigureAwait(false);
                _retention.Start(identity, settings.Retention.Months, (long)settings.Storage.DiskCapGb * 1000 * 1000 * 1000, _timings.RetentionInterval, Task.CompletedTask, settings.Storage.TrashMonths);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether a change of <paramref name="key"/> applies at once while running; the rest at the next unlock.</summary>
    private static bool IsLive(string key)
    {
        return key is "retention.months" or "storage.disk_cap_gb" or "storage.trash_months" or "ui.theme" || key.StartsWith("media.", StringComparison.Ordinal);
    }

    /// <summary>
    /// Changes the passphrase that opens this device's keys (<c>daemon.proto</c> ChangePassphrase), locked or running.
    /// </summary>
    public async Task<ChangePassphraseResponse> ChangePassphraseAsync(string current, string next, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(next))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Choose a new passphrase.");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state is not (DaemonState.Locked or DaemonState.Running))
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, $"The passphrase can be changed once this device is set up and its keys are in place ({_state}).");
            }

            (bool changed, UnlockFailure failure) = await Task.Run(() => (_keys.TryChangePassphrase(current ?? string.Empty, next, out UnlockFailure f), f), cancellationToken).ConfigureAwait(false);
            if (!changed)
            {
                if (failure == UnlockFailure.WrongPassphrase)
                {
                    await Task.Delay(FailedUnlockDelay, cancellationToken).ConfigureAwait(false);
                    throw new DaemonRefusedException(DaemonRefusal.WrongPassphrase, "The current passphrase is wrong.");
                }

                throw new DaemonRefusedException(DaemonRefusal.WrongState, $"The keys can't be opened here ({failure}).");
            }

            LogPassphraseChanged(_logger);
            return new ChangePassphraseResponse();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Writes a backup of the folder (<c>daemon.proto</c> ExportBackup): feeds, settings and contacts, no keys.</summary>
    public async Task<ExportBackupResponse> ExportBackupAsync(string destination, CancellationToken cancellationToken)
    {
        if (!_keys.HasAnyKeys)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity yet: there's nothing to back up.");
        }

        try
        {
            BackupResult result = await FolderBackup.ExportAsync(_options.Folder, destination ?? string.Empty, cancellationToken).ConfigureAwait(false);
            return new ExportBackupResponse { Files = (ulong)result.Files, Bytes = (ulong)result.Bytes };
        }
        catch (ArgumentException e)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, $"The backup couldn't be written: {e.Message}");
        }
    }

    /// <summary>Every setting with its effective value (<c>daemon.proto</c> GetSettings).</summary>
    public SettingsResponse GetSettings()
    {
        SettingsResponse response = new() { Problem = _settings is null ? _settingsProblem ?? string.Empty : string.Empty };
        if (_settings is { } settings)
        {
            response.Settings.AddRange(SettingsFile.Describe(settings).Select(ToSetting));
        }

        return response;
    }

    /// <summary>
    /// Changes one setting (<c>daemon.proto</c> SetSetting): in <c>bitbook.toml</c>, and for a shared key also in the self
    /// feed, so every own device follows (which is why a shared key needs the daemon running).
    /// </summary>
    public async Task<SetSettingResponse> SetSettingAsync(string key, JsonValue value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (!SettingsFile.IsKnown(key ?? string.Empty))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"{key} is an unknown setting.");
        }

        bool shared = SettingsFile.SharedKeys.Contains(key!);
        bool running = _state == DaemonState.Running;
        if (shared && !running)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, $"Unlock first: {key} is shared through the self feed, so your other devices follow.");
        }

        // An unattended mode must be possible here before it's saved: the next unlock applies it (SPEC §3.4).
        UnlockMode? unattended = key == "unlock.mode" && value is JsonString chosen
            ? chosen.Value switch { "plaintext" => UnlockMode.Plaintext, "keyring" => UnlockMode.Keyring, _ => null }
            : null;
        if (unattended is { } mode && _keys.HasIdentity && _keys.ProtectionProblem(mode) is { } cannot)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, cannot);
        }

        if (_settingsStore.Set(key!, value) is string refused)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, refused);
        }

        if (shared)
        {
            // The new self event folds in, and FollowSharedSettings takes it from there.
            await _friends.SetSharedSettingAsync(key!, value, cancellationToken).ConfigureAwait(false);
        }
        else if (_settingsStore.ApplyShared(running ? _friends.SharedSettings : new Dictionary<string, JsonValue>(), out _) is { } after)
        {
            ApplySettings(_settings ?? after, after);
        }

        Setting setting = GetSettings().Settings.Single(s => s.Key == key);
        return new SetSettingResponse { Setting = setting, AppliesNow = running && IsLive(key!) };
    }

    internal static Setting ToSetting(Core.Settings.SettingValue setting)
    {
        return new Setting { Key = setting.Key, Shared = setting.Shared, Value = ToProto(setting.Value), Rule = setting.Rule, Live = IsLive(setting.Key) };
    }

    private static Contracts.Daemon.V1.SettingValue ToProto(JsonValue value)
    {
        return value switch
        {
            JsonInt i => new Contracts.Daemon.V1.SettingValue { Integer = i.Value },
            JsonBool b => new Contracts.Daemon.V1.SettingValue { Flag = b.Value },
            JsonString s => new Contracts.Daemon.V1.SettingValue { Text = s.Value },
            JsonArray a => new Contracts.Daemon.V1.SettingValue { List = new StringList { Items = { a.Items.OfType<JsonString>().Select(s => s.Value) } } },
            _ => new Contracts.Daemon.V1.SettingValue(),
        };
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "The passphrase was changed.")]
    private static partial void LogPassphraseChanged(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "bitbook.toml: {Warning}")]
    private static partial void LogSettingsWarning(ILogger logger, string warning);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Feeds without keys (an interrupted Init) were moved to {Path}.")]
    private static partial void LogSetAside(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the identity {Identity}.")]
    private static partial void LogCreated(ILogger logger, IdentityKey identity);

    [LoggerMessage(Level = LogLevel.Information, Message = "Unlocked; the network runs as {Endpoint}.")]
    private static partial void LogUnlocked(ILogger logger, EndpointKey endpoint);

    [LoggerMessage(Level = LogLevel.Information, Message = "The folder was moved here: its keys are now bound to this computer.")]
    private static partial void LogMoved(ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "The folder was copied here: the original device's keys were set aside to {Path}; this device pairs with new keys.")]
    private static partial void LogCopied(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Restored {Identity} onto this device (device list version {Seq}).")]
    private static partial void LogRestored(ILogger logger, IdentityKey identity, long seq);

    [LoggerMessage(Level = LogLevel.Information, Message = "Announced this device to {Friend}: {Outcome} {Detail}")]
    private static partial void LogAnnounced(ILogger logger, IdentityKey friend, AnnounceOutcome outcome, string detail);

    [LoggerMessage(Level = LogLevel.Information, Message = "Paired into {Identity} as a {Role} device.")]
    private static partial void LogJoined(ILogger logger, IdentityKey identity, CoreRole role);

    [LoggerMessage(Level = LogLevel.Error, Message = "Storing the paired device list or keys failed.")]
    private static partial void LogJoinFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The network couldn't start.")]
    private static partial void LogNetworkFailed(ILogger logger, Exception exception);
}
