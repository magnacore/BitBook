// SPDX-License-Identifier: GPL-3.0-or-later
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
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
    private readonly FeedWriter _writer;
    private readonly FriendService _friends;
    private readonly Publisher _publisher;
    private readonly Watching.FolderWatcher _watcher;
    private readonly Messaging.RequestRouter _router;
    private readonly Sync.AccessControl _access;
    private readonly Sync.FeedIndexer _indexer;
    private readonly Sync.SyncService _sync;
    private readonly Networking.RelayRegistry _relays;
    private readonly Presence.PresenceService _presence;
    private readonly CommentCopier _copier;
    private readonly OwnDevices _own;
    private readonly DeviceAdder _adder;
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
    private JoinSession? _join;
    private string? _joinPassphrase;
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
    /// <param name="clock">The clock (tests set it).</param>
    /// <param name="logger">Logging.</param>
    public DaemonCore(
        DaemonOptions options, FolderLock folderLock, KeyStore keys, INetworkFactory networks, InviteStore invites, FeedWriter writer, FriendService friends, Publisher publisher,
        Watching.FolderWatcher watcher, Messaging.RequestRouter router, Sync.AccessControl access, Sync.FeedIndexer indexer, Sync.SyncService sync,
        Networking.RelayRegistry relays, Presence.PresenceService presence, CommentCopier copier, OwnDevices own, DeviceAdder adder, TimeProvider clock, ILogger<DaemonCore> logger)
    {
        _own = own ?? throw new ArgumentNullException(nameof(own));
        _adder = adder ?? throw new ArgumentNullException(nameof(adder));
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
        _indexer.Updated += (_, updated) => Publish(new DaemonEvent { FeedUpdated = updated });
        _sync = sync ?? throw new ArgumentNullException(nameof(sync));
        _relays = relays ?? throw new ArgumentNullException(nameof(relays));
        _presence = presence ?? throw new ArgumentNullException(nameof(presence));
        _copier = copier ?? throw new ArgumentNullException(nameof(copier));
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
        return new Status
        {
            State = _state,
            Folder = _options.Folder,
            Identity = _keys.ReadIdentity()?.ToString() ?? string.Empty,
            Endpoint = _state is DaemonState.Running or DaemonState.Pairing && _network is not null ? _network.LocalEndpoint.ToString() : string.Empty,
            Pairing = _state == DaemonState.Pairing && join is not null
                ? new Pairing { Uri = join.Offer.ToUri(), Expires = Rfc3339.Format(join.Offer.Expires), Identity = join.ClaimedBy?.ToString() ?? string.Empty, Code = join.Code ?? string.Empty }
                : null,
            DaemonVersion = typeof(DaemonCore).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0",
            ApiVersion = ApiVersion,
            NetworkRestarts = (uint)Volatile.Read(ref _restarts),
            Problem = _problem,
        };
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
            string shown = string.IsNullOrWhiteSpace(name) ? ReadProfile(identity)?.Name ?? string.Empty : name;
            Invite invite = Invite.Create(identity, shown, [network.LocalEndpoint], [.. addresses.Direct.Take(16)], relay, _clock.GetUtcNow(), lifetime);
            return _invites.Add(invite);
        }
        catch (ArgumentException e)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, e.Message);
        }
    }

    /// <summary>Publishes a new <c>profile.md</c> (SPEC §6.5): the next <c>seq</c>, signed by this device.</summary>
    public async Task SetProfileAsync(string name, string bio, CancellationToken cancellationToken)
    {
        CheckProfile(name, bio, optional: false);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            DeviceSecrets secrets = _state == DaemonState.Running && _secrets is not null ? _secrets : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
            IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
            DateTimeOffset now = _clock.GetUtcNow();
            long seq = (ReadProfile(identity)?.Seq ?? 0) + 1;
            using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
            byte[] profile = RecordWriter.Profile(new RecordHeader(Ulid.New(now), identity, now), seq, name.Trim(), null, bio ?? string.Empty, signer);
            await _writer.PublishAsync(identity, FeedName.Main, signer, [new FileWrite("profile.md", "profile", profile)], cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Publishes a post (<c>daemon.proto</c> CreatePost).</summary>
    public Task<PublishedPost> CreatePostAsync(string audience, string body, IReadOnlyList<string> attachmentFiles, CancellationToken cancellationToken)
    {
        return _state == DaemonState.Running
            ? _publisher.CreatePostAsync(audience, body, attachmentFiles, cancellationToken)
            : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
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
        foreach (Index.IndexedRecord post in await reader.TimelineAsync(limit is < 1 or > 500 ? 50 : limit, cursor, cancellationToken).ConfigureAwait(false))
        {
            response.Posts.Add(new TimelinePost
            {
                FeedOwner = post.FeedOwner.ToString(),
                Feed = post.Feed.Name,
                Author = post.Key.Author.ToString(),
                Id = post.Key.Id.ToString(),
                AuthorName = post.AuthorName ?? string.Empty,
                Body = post.Body,
                Edited = post.Edited,
                Attachments = (uint)post.Attachments.Count,
                AttachmentsHere = (uint)post.Attachments.Count(a => a.State == Index.MediaState.Present),
                Comments = (uint)post.CommentCount,
                Reactions = (uint)post.ReactionCount,
            });
        }

        return response;
    }

    /// <summary>Sends a chat message to an accepted friend (<c>daemon.proto</c> SendChat).</summary>
    public Task<PublishedPost> SendChatAsync(IdentityKey friend, string body, IReadOnlyList<string> attachmentFiles, CancellationToken cancellationToken)
    {
        if (_state != DaemonState.Running)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        }

        return _friends.AcceptedFriends().Contains(friend)
            ? _publisher.SendChatAsync(friend, body, attachmentFiles, cancellationToken)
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

    /// <summary>Reacts to an own or a friend's post (<c>daemon.proto</c> React).</summary>
    public Task<PublishedPost> ReactAsync(RecordTarget post, string reaction, CancellationToken cancellationToken)
    {
        RequireOwnOrFriend(post);
        return _publisher.ReactAsync(post, reaction, cancellationToken);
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

        foreach (Index.ReactionCount reaction in await reader.ReactionsAsync(post, cancellationToken).ConfigureAwait(false))
        {
            response.Reactions.Add(new PostReaction { Reaction = reaction.Reaction, Count = (uint)reaction.Count });
        }

        return response;
    }

    /// <summary>Edits an own record (<c>daemon.proto</c> EditRecord).</summary>
    public Task<PublishedPost> EditAsync(Ulid id, string body, IReadOnlyList<string> keep, IReadOnlyList<string> add, CancellationToken cancellationToken)
    {
        return _state == DaemonState.Running ? _publisher.EditAsync(id, body, keep, add, cancellationToken) : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
    }

    /// <summary>Deletes an own record (<c>daemon.proto</c> DeleteRecord).</summary>
    public Task<PublishedPost> DeleteAsync(Ulid id, CancellationToken cancellationToken)
    {
        return _state == DaemonState.Running ? _publisher.DeleteAsync(id, cancellationToken) : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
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
    public async Task<Status> StartJoinAsync(string passphrase, string? deviceName, CancellationToken cancellationToken)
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
    public async Task<DeviceInfo> AddDeviceAsync(string pairingUri, DeviceRole role, string passphrase, bool canAddDevices, CancellationToken cancellationToken)
    {
        INetworkTransport network = _state == DaemonState.Running && _network is not null ? _network : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        DeviceSecrets secrets = _secrets ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        IdentityKey identity = _keys.ReadIdentity() ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "This folder has no identity.");
        PairOffer offer = ReadOffer(pairingUri);
        CoreRole coreRole = role switch
        {
            DeviceRole.Unspecified or DeviceRole.Full => CoreRole.Full,
            DeviceRole.Node => CoreRole.Node,
            DeviceRole.Storage => CoreRole.Storage,
            _ => throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Unknown role."),
        };
        DeviceEntry entry = await _adder.AddAsync(network, secrets, identity, offer, coreRole, passphrase, canAddDevices, cancellationToken).ConfigureAwait(false);
        return ToInfo(entry, _own.Current, network.LocalEndpoint);
    }

    /// <summary>The account's devices (<c>daemon.proto</c> ListDevices).</summary>
    public DeviceListResponse ListDevices()
    {
        INetworkTransport network = _state == DaemonState.Running && _network is not null ? _network : throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        DeviceList devices = _own.Current;
        DeviceListResponse response = new() { Seq = (ulong)devices.Seq };
        response.Devices.AddRange(devices.Devices.Select(d => ToInfo(d, devices, network.LocalEndpoint)));
        return response;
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
        await OpenNetworkAsync(secrets, cancellationToken).ConfigureAwait(false);
        await StartServicesAsync(secrets, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts the network with this device's endpoint key, and nothing else yet (pairing needs only this).</summary>
    private async Task OpenNetworkAsync(DeviceSecrets secrets, CancellationToken cancellationToken)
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
    }

    /// <summary>Starts every service on the open network, for the folder's identity.</summary>
    private async Task StartServicesAsync(DeviceSecrets secrets, CancellationToken cancellationToken)
    {
        INetworkTransport network = _network ?? throw new InvalidOperationException("The network isn't open.");

        // The publisher first: starting the friend flow may publish (audience reconciliation), and that's announced.
        IdentityKey identity = _keys.ReadIdentity() ?? throw new InvalidOperationException("The folder has no identity.");
        _own.Load(identity);
        network.SetRequestHandler(_router.HandleAsync);
        await _indexer.StartAsync(identity, cancellationToken).ConfigureAwait(false);
        List<Uri> ownRelays = [.. _settings!.Network.Relays.Select(r => new Uri(r))];
        await _relays.AttachAsync(network, ownRelays, cancellationToken).ConfigureAwait(false);
        await _publisher.StartAsync(network, secrets, identity, (long)_settings!.Media.MaxAttachmentMb * 1024 * 1024, cancellationToken).ConfigureAwait(false);
        await _access.StartAsync(network, identity, cancellationToken).ConfigureAwait(false);
        await _friends.StartAsync(network, secrets, ownRelays, cancellationToken).ConfigureAwait(false);
        await _presence.StartAsync(network, secrets, identity, ownRelays, cancellationToken).ConfigureAwait(false);
        await _watcher.StartAsync(secrets, identity, cancellationToken).ConfigureAwait(false);
        _copier.Start(secrets, identity);
        await _sync.StartAsync(network, identity, _settings.Media, _watcher.InitialCheck, cancellationToken).ConfigureAwait(false);
        LogUnlocked(_logger, network.LocalEndpoint);
    }

    private async Task StopNetworkAsync()
    {
        await _sync.StopAsync().ConfigureAwait(false);
        await _copier.StopAsync().ConfigureAwait(false);
        await _watcher.StopAsync().ConfigureAwait(false);
        await _presence.StopAsync().ConfigureAwait(false);
        await _friends.StopAsync().ConfigureAwait(false);
        _access.Stop();
        await _publisher.StopAsync().ConfigureAwait(false);
        _relays.Detach();
        await _indexer.StopAsync().ConfigureAwait(false);
        _own.Unload();
        _join?.Close();
        _join = null;
        _joinPassphrase = null;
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

            SetAsideInterruptedInit();
            using (Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed))
            {
                await _writer.PublishAsync(pair.Identity, FeedName.Main, signer, [new FileWrite("devices.json", "state", pair.Devices.StoredBytes)], cancellationToken).ConfigureAwait(false);
            }

            // Argon2id is CPU-heavy: keep it off the network's thread.
            await Task.Run(() => _keys.CommitJoined(pair.Identity, secrets, passphrase, pair.IdentitySeed), cancellationToken).ConfigureAwait(false);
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
    private void SetAsideInterruptedInit()
    {
        string feeds = Path.Combine(_options.Folder, "feeds");
        if (!Directory.Exists(feeds) || !Directory.EnumerateFileSystemEntries(feeds).Any())
        {
            return;
        }

        string aside = Path.Combine(_options.Folder, ".local", "quarantine", $"feeds-without-keys-{_clock.GetUtcNow():yyyyMMdd'T'HHmmss'Z'}-{Guid.NewGuid().ToString("N")[..8]}");
        Directory.CreateDirectory(Path.GetDirectoryName(aside)!);
        Directory.Move(feeds, aside);
        LogSetAside(_logger, aside);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Feeds without keys (an interrupted Init) were moved to {Path}.")]
    private static partial void LogSetAside(ILogger logger, string path);

    [LoggerMessage(Level = LogLevel.Information, Message = "Created the identity {Identity}.")]
    private static partial void LogCreated(ILogger logger, IdentityKey identity);

    [LoggerMessage(Level = LogLevel.Information, Message = "Unlocked; the network runs as {Endpoint}.")]
    private static partial void LogUnlocked(ILogger logger, EndpointKey endpoint);

    [LoggerMessage(Level = LogLevel.Information, Message = "Paired into {Identity} as a {Role} device.")]
    private static partial void LogJoined(ILogger logger, IdentityKey identity, CoreRole role);

    [LoggerMessage(Level = LogLevel.Error, Message = "Storing the paired device list or keys failed.")]
    private static partial void LogJoinFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "The network couldn't start.")]
    private static partial void LogNetworkFailed(ILogger logger, Exception exception);
}
