// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Security.Cryptography;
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
using BitBook.Core.SelfFeed;
using BitBook.Core.State;
using BitBook.Daemon.Invites;
using BitBook.Daemon.Messaging;
using BitBook.Daemon.Publishing;
using BitBook.Net;
using DeviceRole = BitBook.Core.Devices.DeviceRole;
using CoreRecord = BitBook.Core.Records.Record;

namespace BitBook.Daemon.Friends;

/// <summary>
/// The friend flow (SPEC §9.3, TODO 2.6): friend requests from scanned invites, approval with the confirmation code,
/// <c>FRIEND_ACCEPT</c> and its ack, <c>FRIEND_REJECT</c>, <c>UNFRIEND</c>, blocking, and the effects of every
/// decision: self-feed events (the source of truth), <c>audience.json</c> of <c>main</c> (the primary only), and the
/// network's allowlist and relays. Accepts and rejects that couldn't be delivered are retried. Decisions are
/// serialized; network round trips happen outside that lock, so a slow peer never stalls incoming messages.
/// </summary>
public sealed partial class FriendService : IAsyncDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CourtesyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>The <c>bitbook/1</c> messages this service answers (the router applies the stranger rule).</summary>
    private static readonly string[] HandledTypes = [MessageTypes.FriendRequest, MessageTypes.FriendAccept, MessageTypes.FriendReject, MessageTypes.Unfriend];

    private readonly DaemonOptions _options;
    private readonly KeyStore _keys;
    private readonly FeedWriter _writer;
    private readonly Devices.OwnDevices _own;
    private readonly Devices.RecoverySources _sources;
    private readonly InviteStore _invites;
    private readonly ContactStore _contacts;

    /// <summary>Where a friend's unknown device said it is, until the user has approved its list.</summary>
    private readonly ConcurrentDictionary<IdentityKey, (HashValue List, IReadOnlyList<string> Addresses, Uri? Relay)> _offered = new();
    private readonly RequestRouter _router;
    private readonly DaemonTimings _timings;
    private readonly Networking.RelayRegistry _relays;
    private readonly TimeProvider _clock;
    private readonly ILogger<FriendService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Encryption.EpochKeys? _epochKeys;
    private Running? _running;

    /// <summary>Creates the service; it works while <see cref="StartAsync"/> has run and <see cref="StopAsync"/> hasn't.</summary>
    public FriendService(
        DaemonOptions options, KeyStore keys, FeedWriter writer, InviteStore invites, ContactStore contacts, RequestRouter router, Networking.RelayRegistry relays, DaemonTimings timings,
        Devices.OwnDevices own, Devices.RecoverySources sources, TimeProvider clock, ILogger<FriendService> logger, Encryption.EpochKeys? epochKeys = null)
    {
        _epochKeys = epochKeys;
        _sources = sources ?? throw new ArgumentNullException(nameof(sources));
        _own = own ?? throw new ArgumentNullException(nameof(own));
        // A paired or revoked own device: peers follow, and the self feed is folded again without what a revoked device
        // wrote too late, before the primary republishes the shared state (SPEC §3.2).
        _own.Changed += (_, _) => _ = Task.Run(ReloadSelfAsync);
        _relays = relays ?? throw new ArgumentNullException(nameof(relays));
        _timings = timings ?? throw new ArgumentNullException(nameof(timings));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _keys = keys ?? throw new ArgumentNullException(nameof(keys));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _writer.Subscribe((published, unused) =>
        {
            // Another own device's decisions (SPEC §7.5), or own audiences restored from elsewhere (SPEC §3.6): the self feed
            // is folded again, and the primary reconciles.
            if (published.FromOtherDevice && (published.Feed.Kind == FeedKind.Self || published.Files.Any(f => f.Path == "audience.json")))
            {
                _ = Task.Run(ReloadSelfAsync, CancellationToken.None);
            }

            return Task.CompletedTask;
        });
        _invites = invites ?? throw new ArgumentNullException(nameof(invites));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _contacts = contacts ?? throw new ArgumentNullException(nameof(contacts));
    }

    /// <summary>A friend's state changed, by this user's decision or the other side's message.</summary>
    public event EventHandler<FriendChange>? Changed;

    /// <summary>
    /// A friend's device that isn't known here sent a friend request with a newer device list: the user decides about it
    /// (<see cref="DeviceRequests"/>). Until then nothing changes.
    /// </summary>
    public event EventHandler<DeviceList>? DevicesOffered;

    /// <summary>The folded self feed changed (friends, audiences, read markers, settings): the index follows it.</summary>
    public event EventHandler<SelfState>? SelfStateChanged;

    /// <summary>The shared settings the self feed holds (folded <c>setting.set</c> values, SPEC §15), while running.</summary>
    public IReadOnlyDictionary<string, JsonValue> SharedSettings => _running?.Log.State.Settings ?? new Dictionary<string, JsonValue>();

    /// <summary>Writes a shared setting as a <c>setting.set</c> self event (SPEC §7.5, §15): every own device follows.</summary>
    /// <exception cref="InvalidOperationException">Not running.</exception>
    public async Task SetSharedSettingAsync(string key, JsonValue value, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Running running = _running ?? throw new InvalidOperationException("The friend service isn't running.");
            await running.Log.AppendAsync(SelfEventNames.SettingSet, new JsonObject([new("key", new JsonString(key)), new("value", value)]), running.Signer, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Moves the read marker of a feed (by its feed ID) up to <paramref name="upto"/>: a <c>read.marker</c> self event
    /// (SPEC §7.5), which every own device follows. A marker never moves back: returns whether it moved.
    /// </summary>
    /// <exception cref="InvalidOperationException">Not running.</exception>
    public async Task<bool> MarkReadAsync(Key32 feedId, Ulid upto, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Running running = _running ?? throw new InvalidOperationException("The friend service isn't running.");
            string feed = feedId.ToHex();
            if (running.Log.State.ReadMarkers.TryGetValue(feed, out Ulid current) && current >= upto)
            {
                return false;
            }

            await running.Log.AppendAsync(SelfEventNames.ReadMarker, new JsonObject([new("feed", new JsonString(feed)), new("upto", new JsonString(upto.ToString()))]), running.Signer, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Starts with an unlocked device: loads the self feed and the own device list, configures the network's peers,
    /// relays and address hints, takes over incoming <c>bitbook/1</c> messages, and starts retrying owed replies.
    /// </summary>
    /// <exception cref="InvalidOperationException">The folder has no valid own <c>devices.json</c>.</exception>
    public async Task StartAsync(INetworkTransport network, DeviceSecrets secrets, IReadOnlyList<Uri> ownRelays, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(secrets);
        IdentityKey identity = _keys.ReadIdentity() ?? throw new InvalidOperationException("The folder has no identity.");
        FolderLayout layout = new(_options.Folder, identity);
        DeviceList devices = _own.Current;
        Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
        SelfFeedLog log = new(_options.Folder, identity, _writer, _clock);
        log.Folded += (_, state) => SelfStateChanged?.Invoke(this, state);
        foreach (LoadProblem problem in await log.LoadAsync(devices, cancellationToken).ConfigureAwait(false))
        {
            LogSelfProblem(_logger, problem.Path, problem.Reason);
        }

        Running running = new(network, identity, layout, signer, log, [.. ownRelays], new CancellationTokenSource());
        _epochKeys?.Start(secrets);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _running = running;

            // A new primary (a recovered or promoted device) takes over the shared state at once (SPEC §3.2.1).
            await ReconcileAudiencesAsync(running, cancellationToken).ConfigureAwait(false);
            await ApplyNetworkAsync(running, cancellationToken).ConfigureAwait(false);
            await MaintainSelfFeedLockedAsync(running, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        foreach (string type in HandledTypes)
        {
            _router.Register(type, (from, fromStranger, _, message, ct) => HandleAsync(type, from, fromStranger, message, ct));
        }
        running.Retries = Task.Run(() => RetryLoopAsync(running.Stop.Token), CancellationToken.None);
    }

    /// <summary>Stops: incoming messages are no longer answered, retries stop, and the signing key is zeroed.</summary>
    public async Task StopAsync()
    {
        Running? running;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            running = _running;
            _running = null;
        }
        finally
        {
            _gate.Release();
        }

        if (running is null)
        {
            return;
        }

        foreach (string type in HandledTypes)
        {
            _router.Unregister(type);
        }
        await running.Stop.CancelAsync().ConfigureAwait(false);
        if (running.Retries is not null)
        {
            await running.Retries.ConfigureAwait(false);
        }

        running.Stop.Dispose();
        running.Signer.Dispose();
        _epochKeys?.Stop();
    }

    /// <summary>Stops and releases the lock.</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>The accepted friends now (none while locked). The folded state is immutable, so no lock is needed.</summary>
    public IReadOnlyList<IdentityKey> AcceptedFriends()
    {
        Running? running = _running;
        return running is null ? [] : [.. running.Log.State.Friends.Values.Where(f => f.Status == FriendStatus.Accepted).Select(f => f.Identity)];
    }

    /// <summary>Whether <paramref name="identity"/> is a member of the own audience feed <paramref name="audience"/> (<c>aud-*</c>).</summary>
    public bool IsInAudience(string audience, IdentityKey identity)
    {
        return _running?.Log.State.Audiences.TryGetValue(audience, out IReadOnlyList<IdentityKey>? members) == true && members.Contains(identity);
    }

    /// <summary>
    /// Takes a friend's newer verified device list (a device they paired or revoked, SPEC §3.5 step 6), from their
    /// <c>main</c> feed: their contact follows it, created from it if this device has none yet (a device paired after
    /// the friendship began, which knows the friend only from the self feed), and so do the network's peers. Returns
    /// whether anything changed.
    /// </summary>
    public async Task<bool> UpdateDevicesAsync(DeviceList devices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(devices);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_running is not { } running || !running.Log.State.Friends.TryGetValue(devices.Identity, out FriendView? friend) || friend.Status != FriendStatus.Accepted)
            {
                return false;
            }

            Contact? contact = _contacts.Get(devices.Identity);
            if (contact is not null && !DeviceListRules.Replaces(contact.Devices, devices))
            {
                return false;
            }

            if (KeyClash(devices) is string clash)
            {
                LogKeyClash(_logger, devices.Identity, clash);
                return false;
            }

            Uri? relay = friend.Relay is string r && AddressRules.CheckRelay(r) is null ? new Uri(r) : null;
            Contact updated = contact is null ? new Contact(devices, [], relay, PendingDelivery.None) : contact with { Devices = devices };
            if (_offered.TryRemove(devices.Identity, out (HashValue List, IReadOnlyList<string> Addresses, Uri? Relay) offered) && offered.List == devices.PayloadHash)
            {
                updated = updated with { Addresses = offered.Addresses, Relay = offered.Relay };
            }

            _contacts.Save(updated);
            await ApplyNetworkAsync(running, cancellationToken).ConfigureAwait(false);

            // A friend's new or revoked device: the epoch keys of the feeds they read follow (SPEC §12.2), and a revoked one
            // that held a key starts a new epoch there (§12.1).
            await ReconcileAudiencesAsync(running, cancellationToken).ConfigureAwait(false);
            LogDevicesUpdated(_logger, devices.Identity, devices.Seq);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The accepted friend one of whose reading devices is <paramref name="endpoint"/>, if any: a friend's <c>storage</c>
    /// device is served nothing of this user's, not even heads (SPEC §11.2), so it counts as nobody here.
    /// </summary>
    public IdentityKey? FriendOf(EndpointKey endpoint)
    {
        Running? running = _running;
        IdentityKey? friend = running is null ? null : FriendOwning(running, endpoint);
        return friend is IdentityKey f && _contacts.Get(f)?.Devices.FindByEndpoint(endpoint) is { Role: not DeviceRole.Storage } ? f : null;
    }

    /// <summary>Audiences the self feed says were deleted (their feeds are closed, E11).</summary>
    public IReadOnlyList<string> DeletedAudiences()
    {
        return _running?.Log.State.DeletedAudiences ?? [];
    }

    /// <summary>
    /// The first device of <paramref name="list"/> that's in another person's list held here, their own or a contact's, as
    /// the reason to refuse it (SPEC §3.2 key uniqueness); <see langword="null"/> if none is.
    /// </summary>
    public string? KeyClash(DeviceList list)
    {
        ArgumentNullException.ThrowIfNull(list);
        return _running is { } running ? DeviceListRules.KeyClash(list, FeedLoader.HeldLists(running.Layout).Concat(_contacts.List().Select(c => c.Devices))) : null;
    }

    /// <summary>
    /// The audiences: <c>main</c> (every accepted friend) and each <c>aud-*</c> feed that exists, with members and the mesh
    /// choice, as the self feed says (SPEC §7.5, E11). The primary turns that into each feed's <c>audience.json</c>.
    /// </summary>
    public IReadOnlyList<(string Name, IReadOnlyList<IdentityKey> Members, bool Mesh)> ListAudiences()
    {
        if (_running is not { } running)
        {
            return [];
        }

        SelfState state = running.Log.State;
        List<(string, IReadOnlyList<IdentityKey>, bool)> audiences =
        [
            (FeedName.Main.Name, [.. state.Friends.Values.Where(f => f.Status == FriendStatus.Accepted).Select(f => f.Identity).OrderBy(i => i.ToString(), StringComparer.Ordinal)],
                state.Mesh.GetValueOrDefault(FeedName.Main.Name, true)),
        ];
        audiences.AddRange(state.Audiences.OrderBy(a => a.Key, StringComparer.Ordinal).Select(a => (a.Key, a.Value, state.Mesh.GetValueOrDefault(a.Key, true))));
        return audiences;
    }

    /// <summary>Creates an audience feed <c>aud-&lt;name&gt;</c> with these accepted friends (SPEC §7.5).</summary>
    public async Task<string> CreateAudienceAsync(string name, IReadOnlyList<IdentityKey> members, bool mesh, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(members);
        FeedName feed = AudienceFeed(name);
        await ChangeAudiencesAsync(running =>
        {
            SelfState state = running.Log.State;
            if (state.Audiences.ContainsKey(feed.Name))
            {
                throw new DaemonRefusedException(DaemonRefusal.AlreadyExists, $"The audience '{name}' exists already.");
            }

            RequireFriends(state, members);
            FolderFeeds.RequireRoomForANewFeed(running.Layout);
            return [
                (SelfEventNames.AudienceCreated, Body(feed.Name)),
                .. members.Distinct().Select(m => (SelfEventNames.MemberAdded, Body(feed.Name, m))),
                (SelfEventNames.AudienceMesh, Body(feed.Name, mesh: mesh)),
            ];
        }, cancellationToken).ConfigureAwait(false);
        return feed.Name;
    }

    /// <summary>Deletes an audience: its feed is closed (E11), and what it holds stays.</summary>
    public Task DeleteAudienceAsync(string name, CancellationToken cancellationToken)
    {
        FeedName feed = AudienceFeed(name);
        return ChangeAudiencesAsync(running => RequireAudience(running.Log.State, feed) is { } ? [(SelfEventNames.AudienceDeleted, Body(feed.Name))] : [], cancellationToken);
    }

    /// <summary>Adds an accepted friend to an audience, or removes someone from it.</summary>
    public Task SetAudienceMemberAsync(string name, IdentityKey identity, bool member, CancellationToken cancellationToken)
    {
        FeedName feed = AudienceFeed(name);
        return ChangeAudiencesAsync(running =>
        {
            RequireAudience(running.Log.State, feed);
            if (member)
            {
                RequireFriends(running.Log.State, [identity]);
            }

            return [(member ? SelfEventNames.MemberAdded : SelfEventNames.MemberRemoved, Body(feed.Name, identity))];
        }, cancellationToken);
    }

    /// <summary>Whether friends in an audience may serve its feed to each other while this user is offline (SPEC §11.3, E11).</summary>
    public Task SetAudienceMeshAsync(string name, bool mesh, CancellationToken cancellationToken)
    {
        FeedName feed = name is "" or "main" ? FeedName.Main : AudienceFeed(name);
        return ChangeAudiencesAsync(running =>
        {
            if (feed.Kind == FeedKind.Audience)
            {
                RequireAudience(running.Log.State, feed);
            }

            return [(SelfEventNames.AudienceMesh, Body(feed.Name, mesh: mesh))];
        }, cancellationToken);
    }

    /// <summary>
    /// Writes audience events (every device may; SPEC §3.2.1), then the primary reconciles the feeds and the network
    /// follows. On another device the primary publishes when it next sees the events.
    /// </summary>
    private async Task ChangeAudiencesAsync(Func<Running, IReadOnlyList<(string Name, JsonObject Data)>> events, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Running running = RequireRunning();
            foreach ((string eventName, JsonObject data) in events(running))
            {
                await running.Log.AppendAsync(eventName, data, running.Signer, cancellationToken).ConfigureAwait(false);
            }

            await ReconcileAudiencesAsync(running, cancellationToken).ConfigureAwait(false);
            await ApplyNetworkAsync(running, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static FeedName AudienceFeed(string name)
    {
        string bare = (name ?? string.Empty).StartsWith("aud-", StringComparison.Ordinal) ? name![4..] : name ?? string.Empty;
        return FeedName.TryParse($"aud-{bare}", out FeedName? feed) && feed.Kind == FeedKind.Audience
            ? feed
            : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "An audience name is 1 to 32 of a-z, 0-9 and '-'.");
    }

    private static IReadOnlyList<IdentityKey> RequireAudience(SelfState state, FeedName feed)
    {
        return state.Audiences.TryGetValue(feed.Name, out IReadOnlyList<IdentityKey>? members)
            ? members
            : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"There's no audience '{feed.Name[4..]}'.");
    }

    private static void RequireFriends(SelfState state, IEnumerable<IdentityKey> identities)
    {
        foreach (IdentityKey identity in identities)
        {
            if (!state.Friends.TryGetValue(identity, out FriendView? friend) || friend.Status != FriendStatus.Accepted)
            {
                throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Audiences are made of friends only.");
            }
        }
    }

    private static JsonObject Body(string audience, IdentityKey? identity = null, bool? mesh = null)
    {
        List<KeyValuePair<string, JsonValue>> fields = [new("name", new JsonString(audience))];
        if (identity is IdentityKey i)
        {
            fields.Add(new("identity", new JsonString(i.ToString())));
        }

        if (mesh is bool m)
        {
            fields.Add(new("mesh", new JsonBool(m)));
        }

        return new JsonObject(fields);
    }

    /// <summary>The friend list (<c>daemon.proto</c> ListFriends).</summary>
    public async Task<FriendList> ListAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Running running = RequireRunning();
            SelfState state = running.Log.State;
            FriendList list = new();
            foreach (FriendView friend in state.Friends.Values.Where(f => f.Status == FriendStatus.Accepted).OrderBy(f => f.Name, StringComparer.CurrentCulture))
            {
                Friend item = new()
                {
                    Identity = friend.Identity.ToString(),
                    Name = friend.Name ?? string.Empty,
                    Since = Rfc3339.Format(friend.Since),
                    Relay = friend.Relay ?? string.Empty,
                    AwaitingDelivery = _contacts.Get(friend.Identity)?.Deliver == PendingDelivery.Accept,
                };
                item.Audiences.AddRange(friend.Audiences);
                list.Friends.Add(item);
            }

            foreach ((IdentityKey identity, SelfEvent received) in state.PendingIn.OrderBy(p => p.Value.Id))
            {
                FriendRequest? request = ReadStoredRequest(received);
                list.PendingIn.Add(new ReceivedFriendRequest
                {
                    Identity = identity.ToString(),
                    Name = request?.From.Profile.Name ?? string.Empty,
                    Received = Rfc3339.Format(received.Time),
                    Code = request is null ? string.Empty : ConfirmationCode.Friend(running.Identity, identity, request.Token.Span),
                });
            }

            foreach ((IdentityKey identity, SelfEvent sent) in state.PendingOut.OrderBy(p => p.Value.Id))
            {
                list.PendingOut.Add(new SentFriendRequest { Identity = identity.ToString(), Sent = Rfc3339.Format(sent.Time) });
            }

            list.Blocked.AddRange(state.Friends.Values.Where(f => f.Status == FriendStatus.Blocked).Select(f => f.Identity.ToString()).Order(StringComparer.Ordinal));
            return list;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Answers a scanned invite with <c>FRIEND_REQUEST</c> (SPEC §9.3) and, once the inviter's device has it, records
    /// <c>friend.request_sent</c>. Returns the inviter and the confirmation code.
    /// </summary>
    public async Task<SendFriendRequestResponse> SendRequestAsync(string inviteUri, CancellationToken cancellationToken)
    {
        if (!Invite.TryParseUri(inviteUri, out Invite? invite, out string? error))
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"That isn't a valid BitBook invite: {error}.");
        }

        Running running;
        byte[] message;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            running = RequireRunning();
            if (invite.IsExpired(_clock.GetUtcNow()))
            {
                throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "This invite has expired. Ask for a new one.");
            }

            if (invite.Identity == running.Identity)
            {
                throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "This is your own invite.");
            }

            FriendStatus status = StatusOf(running, invite.Identity);
            if (status is FriendStatus.Accepted or FriendStatus.Blocked)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, status == FriendStatus.Accepted ? "You're already friends." : "You blocked this person. Unblock them first.");
            }

            NetworkAddresses addresses = await running.Network.GetAddressesAsync(cancellationToken).ConfigureAwait(false);
            message = new FriendRequest(invite.Token, OwnIntroduction(running), OwnRelay(running, addresses), [.. addresses.Direct.Take(AddressRules.MaxAddresses)]).ToBytes();
        }
        finally
        {
            _gate.Release();
        }

        AddressHints hints = new(invite.Addresses, invite.Relay);
        (JsonObject? reply, string? type) = await SendToAnyAsync(running, invite.Endpoints, message, hints, RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (reply is null)
        {
            throw new DaemonRefusedException(DaemonRefusal.Unavailable, $"None of {invite.Name}'s devices could be reached. Make sure they're online, and try again.");
        }

        if (type != MessageTypes.FriendPending)
        {
            (string code, string text) = type == MessageTypes.Error ? Message.ReadError(reply) : (ErrorCodes.BadRequest, $"an unexpected {type}");
            throw new DaemonRefusedException(DaemonRefusal.WrongState, code switch
            {
                ErrorCodes.InvalidToken => "This invite was already used or withdrawn. Ask for a new one.",
                ErrorCodes.ExpiredToken => "This invite has expired. Ask for a new one.",
                _ => $"{invite.Name}'s device refused the request ({code}: {text}).",
            });
        }

        _contacts.KeepInviteAddresses(invite.Identity, invite.Addresses);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await AppendAsync(RequireRunning(), SelfEventNames.RequestSent, invite.Identity, [], FriendState.PendingOut, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return new SendFriendRequestResponse
        {
            Identity = invite.Identity.ToString(),
            Name = invite.Name,
            Code = ConfirmationCode.Friend(invite.Identity, running.Identity, invite.Token.Span),
        };
    }

    /// <summary>Approves a received request (SPEC §9.3): <c>friend.accepted</c>, then <c>FRIEND_ACCEPT</c>.</summary>
    public async Task<bool> AcceptAsync(IdentityKey identity, IReadOnlyList<string> audiences, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(audiences);
        Running running;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            running = RequireRunning();
            SelfEvent received = running.Log.State.PendingIn.GetValueOrDefault(identity)
                ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "There's no friend request from this identity.");
            FriendRequest request = ReadStoredRequest(received)
                ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "The stored request can't be read any more. Ask them to send a new one.");
            List<string> granted = audiences.Count == 0 ? [FeedName.Main.Name] : [.. audiences.Distinct(StringComparer.Ordinal)];
            string? unknown = granted.FirstOrDefault(a => a != FeedName.Main.Name && !running.Log.State.Audiences.ContainsKey(a));
            if (unknown is not null)
            {
                throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, $"'{unknown}' isn't one of your feeds.");
            }

            _contacts.Save(new Contact(request.From.Devices, request.Addresses, request.Relay, PendingDelivery.Accept));
            await AppendAcceptedAsync(running, identity, request.From.Profile.Name, request.Relay, granted, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return await DeliverAsync(running, identity, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Declines a received request: <c>friend.rejected</c>, then <c>FRIEND_REJECT</c>.</summary>
    public async Task<bool> RejectAsync(IdentityKey identity, CancellationToken cancellationToken)
    {
        Running running;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            running = RequireRunning();
            SelfEvent received = running.Log.State.PendingIn.GetValueOrDefault(identity)
                ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "There's no friend request from this identity.");
            FriendRequest? request = ReadStoredRequest(received);
            if (request is not null)
            {
                _contacts.Save(new Contact(request.From.Devices, request.Addresses, request.Relay, PendingDelivery.Reject));
            }

            await AppendAsync(running, SelfEventNames.Rejected, identity, [], FriendState.Rejected, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return await DeliverAsync(running, identity, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes a friend: <c>friend.removed</c>, a new <c>main</c> audience (new topic key), then a courtesy <c>UNFRIEND</c>.</summary>
    public async Task<bool> RemoveAsync(IdentityKey identity, CancellationToken cancellationToken)
    {
        Running running;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            running = RequireRunning();
            if (StatusOf(running, identity) != FriendStatus.Accepted)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "This identity isn't a friend.");
            }

            await EndFriendshipAsync(running, SelfEventNames.Removed, identity, FriendState.Removed, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        return await SendUnfriendAsync(running, identity, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Blocks an identity (SPEC §7.5): no friendship and no requests from it, until it's unblocked.</summary>
    public async Task BlockAsync(IdentityKey identity, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Running running = RequireRunning();
            if (identity == running.Identity)
            {
                throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "You can't block yourself.");
            }

            if (StatusOf(running, identity) != FriendStatus.Blocked)
            {
                await EndFriendshipAsync(running, SelfEventNames.Blocked, identity, FriendState.Blocked, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Lifts a block: the identity is neither friend nor blocked.</summary>
    public async Task UnblockAsync(IdentityKey identity, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Running running = RequireRunning();
            if (StatusOf(running, identity) != FriendStatus.Blocked)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "This identity isn't blocked.");
            }

            await AppendAsync(running, SelfEventNames.Unblocked, identity, [], FriendState.None, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Handles one incoming friend message (SPEC §9.3).</summary>
    private async Task<byte[]?> HandleAsync(string type, EndpointKey from, bool fromStranger, JsonObject message, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Running? running = _running;
            if (running is null)
            {
                return null;
            }

            return type switch
            {
                MessageTypes.FriendRequest => await OnFriendRequestAsync(running, from, message, cancellationToken).ConfigureAwait(false),
                MessageTypes.FriendAccept => await OnFriendAcceptAsync(running, from, fromStranger, message, cancellationToken).ConfigureAwait(false),
                MessageTypes.FriendReject => await OnFriendRejectAsync(running, from, message, cancellationToken).ConfigureAwait(false),
                MessageTypes.Unfriend => await OnUnfriendAsync(running, from, cancellationToken).ConfigureAwait(false),
                _ => Message.Error(ErrorCodes.BadRequest, $"{type} isn't supported yet"),
            };
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogHandlerFailed(_logger, type, e);
            return Message.Error(ErrorCodes.Internal, "the request couldn't be stored");
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<byte[]> OnFriendRequestAsync(Running running, EndpointKey from, JsonObject message, CancellationToken cancellationToken)
    {
        if (!FriendRequest.TryRead(message, out FriendRequest? request, out string? error))
        {
            return Message.Error(ErrorCodes.BadRequest, error);
        }

        IdentityKey identity = request.From.Identity;
        if (!request.From.IsSentBy(from) || identity == running.Identity)
        {
            return Message.Error(ErrorCodes.NotAllowed, "the sender isn't a device of the devices.json it sent");
        }

        if (KeyClash(request.From.Devices) is string clash)
        {
            return Message.Error(ErrorCodes.NotAllowed, clash);
        }

        FriendStatus status = StatusOf(running, identity);
        if (status == FriendStatus.Blocked)
        {
            return Message.Error(ErrorCodes.NotAllowed, "not allowed");
        }

        switch (_invites.TryConsume(request.TokenText))
        {
            case TokenCheck.Unknown:
                return Message.Error(ErrorCodes.InvalidToken, "this invite isn't valid here");
            case TokenCheck.Expired:
                return Message.Error(ErrorCodes.ExpiredToken, "this invite has expired");
        }

        Contact? known = _contacts.Get(identity);
        if (status == FriendStatus.Accepted && known is not null && known.Devices.FindByEndpoint(from) is not { IsRevoked: false, Role: not DeviceRole.Storage })
        {
            // Already friends, but not with this device. An invite is no approval of it: whoever holds the friend's recovery
            // phrase and any open invite could come in this way (THREAT_MODEL A16). The user decides, as after a
            // DEVICE_ANNOUNCE, and the acceptance goes out once they have. A list that can't follow the held one (an
            // older one, from before a revocation) is refused.
            if (!DeviceListRules.Replaces(known.Devices, request.From.Devices))
            {
                return Message.Error(ErrorCodes.NotAllowed, "this device isn't in the device list held here");
            }

            // Where it says it is counts only once it's approved: nothing of this device goes there before.
            _contacts.Save(known with { Deliver = PendingDelivery.Accept });
            _offered[identity] = (request.From.Devices.PayloadHash, request.Addresses, request.Relay);
            DevicesOffered?.Invoke(this, request.From.Devices);
            return Message.Write(MessageTypes.FriendPending);
        }

        DeviceList devices = known is null || DeviceListRules.Replaces(known.Devices, request.From.Devices) ? request.From.Devices : known.Devices;
        if (devices.FindByEndpoint(from) is not { IsRevoked: false })
        {
            return Message.Error(ErrorCodes.NotAllowed, "this device isn't in the device list held here");
        }

        if (status == FriendStatus.Accepted)
        {
            // Already friends (they may have lost their state): send the acceptance again rather than asking twice.
            _contacts.Save(new Contact(devices, request.Addresses, request.Relay, PendingDelivery.Accept));
            _ = Task.Run(() => DeliverAsync(running, identity, running.Stop.Token), CancellationToken.None);
            return Message.Write(MessageTypes.FriendPending);
        }

        _contacts.Save(new Contact(devices, request.Addresses, request.Relay, PendingDelivery.None));
        await AppendAsync(running, SelfEventNames.RequestReceived, identity, [new("request", request.ToJson())], FriendState.PendingIn, cancellationToken).ConfigureAwait(false);
        LogRequestReceived(_logger, identity);
        return Message.Write(MessageTypes.FriendPending);
    }

    private async Task<byte[]> OnFriendAcceptAsync(Running running, EndpointKey from, bool fromStranger, JsonObject message, CancellationToken cancellationToken)
    {
        if (!FriendAccept.TryRead(message, out FriendAccept? accept, out string? error))
        {
            return Message.Error(ErrorCodes.BadRequest, error);
        }

        IdentityKey identity = accept.From.Identity;
        if (!accept.From.IsSentBy(from))
        {
            return Message.Error(ErrorCodes.NotAllowed, "the sender isn't a device of the devices.json it sent");
        }

        if (KeyClash(accept.From.Devices) is string clash)
        {
            return Message.Error(ErrorCodes.NotAllowed, clash);
        }

        FriendStatus status = StatusOf(running, identity);
        bool pendingOut = running.Log.State.PendingOut.ContainsKey(identity);
        if (!pendingOut && (status != FriendStatus.Accepted || fromStranger))
        {
            // Only an invite this device answered may be accepted, and only by that invite's identity (SPEC §9.3). A
            // friend's repeated accept is taken only from a device already on the allowlist, so a stranger can never
            // add an endpoint to it this way: a friend's new devices arrive in their feed or by DEVICE_ANNOUNCE.
            return Message.Error(ErrorCodes.NotAllowed, "no friend request was sent to this identity");
        }

        // Never an older list than the one held, which may have a device that was revoked since.
        Contact? held = _contacts.Get(identity);
        DeviceList devices = held is null || DeviceListRules.Replaces(held.Devices, accept.From.Devices) ? accept.From.Devices : held.Devices;
        if (devices.FindByEndpoint(from) is not { IsRevoked: false, Role: not DeviceRole.Storage })
        {
            return Message.Error(ErrorCodes.NotAllowed, "this device isn't in the device list held here");
        }

        IReadOnlyList<string> direct = held?.Addresses is { Count: > 0 } known ? known : _contacts.TakeInviteAddresses(identity);
        _contacts.Save(new Contact(devices, direct, accept.Relay, held?.Deliver ?? PendingDelivery.None));
        if (status != FriendStatus.Accepted)
        {
            await AppendAcceptedAsync(running, identity, accept.From.Profile.Name, accept.Relay, [FeedName.Main.Name], cancellationToken).ConfigureAwait(false);
            LogBecameFriends(_logger, identity);
        }
        else
        {
            await ApplyNetworkAsync(running, cancellationToken).ConfigureAwait(false);
        }

        NetworkAddresses addresses = await running.Network.GetAddressesAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> theirs = running.Log.State.Friends.GetValueOrDefault(identity)?.Audiences ?? [FeedName.Main.Name];
        return new FriendAcceptAck(theirs, OwnRelay(running, addresses)).ToBytes();
    }

    private async Task<byte[]> OnFriendRejectAsync(Running running, EndpointKey from, JsonObject message, CancellationToken cancellationToken)
    {
        if (!FriendReject.TryRead(message, out FriendReject? reject, out string? error))
        {
            return Message.Error(ErrorCodes.BadRequest, error);
        }

        IdentityKey identity = reject.Devices.Identity;
        if (!reject.IsSentBy(from) || !running.Log.State.PendingOut.ContainsKey(identity))
        {
            return Message.Error(ErrorCodes.NotAllowed, "no friend request was sent to this identity");
        }

        await AppendAsync(running, SelfEventNames.Rejected, identity, [], FriendState.Rejected, cancellationToken).ConfigureAwait(false);
        return Message.Write(MessageTypes.Ok);
    }

    private async Task<byte[]> OnUnfriendAsync(Running running, EndpointKey from, CancellationToken cancellationToken)
    {
        // A storage device has no say in its owner's friendships (SPEC §11.2, THREAT_MODEL A8).
        if (FriendOf(from) is not IdentityKey friend)
        {
            return Message.Error(ErrorCodes.NotAllowed, "not a friend");
        }

        // Friendship is mutual: when one side ends it, the other stops sharing too.
        await EndFriendshipAsync(running, SelfEventNames.Removed, friend, FriendState.Removed, cancellationToken).ConfigureAwait(false);
        return Message.Write(MessageTypes.Ok);
    }

    /// <summary>Sends the reply owed to <paramref name="identity"/>, if any. Returns whether it was delivered.</summary>
    private async Task<bool> DeliverAsync(Running running, IdentityKey identity, CancellationToken cancellationToken)
    {
        byte[] message;
        Contact contact;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_running != running || _contacts.Get(identity) is not { Deliver: not PendingDelivery.None } owed)
            {
                return false;
            }

            contact = owed;
            if (contact.Deliver == PendingDelivery.Accept)
            {
                NetworkAddresses addresses = await running.Network.GetAddressesAsync(cancellationToken).ConfigureAwait(false);
                IReadOnlyList<string> audiences = running.Log.State.Friends.GetValueOrDefault(identity)?.Audiences ?? [FeedName.Main.Name];
                message = new FriendAccept(OwnIntroduction(running), audiences, OwnRelay(running, addresses)).ToBytes();
            }
            else
            {
                message = new FriendReject(_own.Current).ToBytes();
            }
        }
        finally
        {
            _gate.Release();
        }

        (JsonObject? reply, string? type) = await SendToAnyAsync(running, contact.Endpoints, message, new AddressHints(contact.Addresses, contact.Relay), RequestTimeout, cancellationToken).ConfigureAwait(false);
        if (reply is null)
        {
            return false;
        }

        bool delivered = (contact.Deliver, type) is (PendingDelivery.Accept, MessageTypes.FriendAcceptAck) or (PendingDelivery.Reject, MessageTypes.Ok);
        if (!delivered)
        {
            // A refusal is final (for example, they cancelled): retrying wouldn't change it.
            (string code, string text) = type == MessageTypes.Error ? Message.ReadError(reply) : (string.Empty, type ?? string.Empty);
            LogDeliveryRefused(_logger, identity, code, text);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Uri? relay = contact.Relay;
            if (delivered && type == MessageTypes.FriendAcceptAck && FriendAcceptAck.TryRead(reply, out FriendAcceptAck? ack, out _))
            {
                relay = ack.Relay ?? relay;
            }

            _contacts.Save((_contacts.Get(identity) ?? contact) with { Relay = relay, Deliver = PendingDelivery.None });
            if (_running == running)
            {
                await ApplyNetworkAsync(running, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }

        return delivered;
    }

    private async Task<bool> SendUnfriendAsync(Running running, IdentityKey identity, CancellationToken cancellationToken)
    {
        if (_contacts.Get(identity) is not Contact contact)
        {
            return false;
        }

        (JsonObject? reply, string? type) = await SendToAnyAsync(running, contact.Endpoints, Message.Write(MessageTypes.Unfriend), new AddressHints(contact.Addresses, contact.Relay), CourtesyTimeout, cancellationToken).ConfigureAwait(false);
        return reply is not null && type == MessageTypes.Ok;
    }

    /// <summary>Tries each endpoint in turn until one answers. Returns the parsed reply, or nothing if none answered.</summary>
    private async Task<(JsonObject? Reply, string? Type)> SendToAnyAsync(
        Running running, IReadOnlyList<EndpointKey> endpoints, byte[] message, AddressHints hints, TimeSpan timeout, CancellationToken cancellationToken)
    {
        foreach (EndpointKey endpoint in endpoints)
        {
            try
            {
                await running.Network.AddAddressHintsAsync(endpoint, hints, cancellationToken).ConfigureAwait(false);
                byte[] bytes = await running.Network.RequestAsync(endpoint, message, hints, timeout, cancellationToken).ConfigureAwait(false);
                if (Message.TryParse(bytes, out JsonObject? reply, out string? type, out _))
                {
                    return (reply, type);
                }
            }
            catch (NetworkException e)
            {
                LogUnreachable(_logger, endpoint, e.Message);
            }
        }

        return (null, null);
    }

    private async Task RetryLoopAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset maintained = _clock.GetUtcNow();
        await LongRunning.RepeatAsync("friends", async ct =>
        {
            if (_running is { } running)
            {
                foreach (Contact contact in _contacts.List().Where(c => c.Deliver != PendingDelivery.None))
                {
                    await LongRunning.TryAsync("delivering an answer to a friend request", () => DeliverAsync(running, contact.Identity, ct), _logger, ct).ConfigureAwait(false);
                }

                if (_clock.GetUtcNow() - maintained >= _timings.SelfMaintenanceInterval)
                {
                    maintained = _clock.GetUtcNow();
                    await MaintainSelfFeedAsync(ct).ConfigureAwait(false);
                }
            }

            return _timings.FriendRetry;
        }, _timings.FriendRetry, _clock, _logger, cancellationToken).ConfigureAwait(false);
    }

    private async Task AppendAcceptedAsync(Running running, IdentityKey identity, string name, Uri? relay, IReadOnlyList<string> audiences, CancellationToken cancellationToken)
    {
        await AppendAsync(running, SelfEventNames.Accepted, identity, [
            new("name", new JsonString(name)),
            new("relay", relay is null ? JsonNull.Instance : new JsonString(relay.OriginalString)),
            new("audiences", new JsonArray(audiences.Select(a => (JsonValue)new JsonString(a)))),
        ], FriendState.Accepted, cancellationToken).ConfigureAwait(false);
    }

    private async Task EndFriendshipAsync(Running running, string eventName, IdentityKey identity, FriendState state, CancellationToken cancellationToken)
    {
        Contact? contact = _contacts.Get(identity);
        if (contact is not null && contact.Deliver != PendingDelivery.None)
        {
            _contacts.Save(contact with { Deliver = PendingDelivery.None });
        }

        await AppendAsync(running, eventName, identity, [], state, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Writes a friend event, then brings the audiences and the network in line with the new state.</summary>
    private async Task AppendAsync(Running running, string eventName, IdentityKey identity, IEnumerable<KeyValuePair<string, JsonValue>> data, FriendState state, CancellationToken cancellationToken)
    {
        JsonObject body = new([new("identity", new JsonString(identity.ToString())), .. data]);
        await running.Log.AppendAsync(eventName, body, running.Signer, cancellationToken).ConfigureAwait(false);
        await ReconcileAudiencesAsync(running, cancellationToken).ConfigureAwait(false);
        await ApplyNetworkAsync(running, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, new FriendChange { Identity = identity.ToString(), State = state });
    }

    /// <summary>
    /// The primary turns the self feed's intent into access control (SPEC §7.5 reconciliation): <c>main</c>'s and every
    /// existing <c>aud-*</c>'s <c>audience.json</c> list exactly the folded members. Removing anyone gives the feed a
    /// new topic key and epoch (SPEC §7.3).
    /// </summary>
    private async Task ReconcileAudiencesAsync(Running running, CancellationToken cancellationToken)
    {
        SigningKey self = new(running.Signer.PublicKey);
        if (!StateRules.IsCurrentPrimary(self, _own.Current))
        {
            return;
        }

        await RebuildSelfFromAudienceAsync(running, cancellationToken).ConfigureAwait(false);
        SelfState state = running.Log.State;
        Dictionary<string, IReadOnlyList<IdentityKey>> wanted = new(StringComparer.Ordinal)
        {
            [FeedName.Main.Name] = [.. state.Friends.Values.Where(f => f.Status == FriendStatus.Accepted).Select(f => f.Identity)],
        };
        foreach ((string name, IReadOnlyList<IdentityKey> members) in state.Audiences)
        {
            wanted[name] = members;
        }

        // A deleted audience's feed is closed (E11): nobody receives anything new there.
        foreach (string deleted in state.DeletedAudiences)
        {
            wanted[deleted] = [];
        }

        foreach ((string name, IReadOnlyList<IdentityKey> members) in wanted)
        {
            if (!FeedName.TryParse(name, out FeedName? feed) || feed.Kind is not (FeedKind.Main or FeedKind.Audience))
            {
                continue;
            }

            bool mesh = state.Mesh.GetValueOrDefault(name, true);
            string path = running.Layout.FileInFeed(running.Identity, feed, "audience.json");
            if (!File.Exists(path) || !AudienceDocument.TryParse(File.ReadAllBytes(path), out AudienceDocument? current, out _))
            {
                // main starts at Init; an aud-* feed starts with its first audience.created (E11), unless already deleted.
                if (feed.Kind == FeedKind.Audience && !state.DeletedAudiences.Contains(name))
                {
                    // An audience feed starts at epoch 1: epoch 0 is for feeds that are never mirrored (SPEC §7.3, 1.2).
                    AudienceDocument first = AudienceDocument.Create(
                        name, running.Identity, 1, _clock.GetUtcNow(), members, mesh, 1, new Key32(RandomNumberGenerator.GetBytes(Key32.Length)), running.Signer);
                    await _writer.PublishAsync(running.Identity, feed, running.Signer, [new FileWrite("audience.json", "state", first.State.StoredBytes)], cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            // A new primary continues the seq and starts a new epoch (SPEC §3.2.1), even with the same members.
            HashSet<IdentityKey> now = [.. members];
            bool takeover = current.State.Signer != self;

            // An audience feed still at epoch 0 (written before SPEC 1.2) moves to epoch 1, so it can have epoch keys.
            bool unkeyed = current.Epoch == 0;

            // A device revoked since (an own device, or a member's) can open this epoch's key: a new epoch (SPEC §12.1, TODO 5.2).
            bool revoked = _epochKeys?.KeyHeldByRevoked(running.Layout, running.Identity, feed, current.Epoch, _own.Current, current.Members) == true;
            if (!takeover && !unkeyed && !revoked && now.SetEquals(current.Members) && current.Mesh == mesh)
            {
                continue;
            }

            bool removed = current.Members.Any(m => !now.Contains(m));
            bool newEpoch = removed || takeover || unkeyed || revoked;
            AudienceDocument next = AudienceDocument.Create(
                name, running.Identity, current.State.Seq + 1, _clock.GetUtcNow(), now, mesh,
                newEpoch ? current.Epoch + 1 : current.Epoch, newEpoch ? new Key32(RandomNumberGenerator.GetBytes(Key32.Length)) : current.TopicKey, running.Signer);
            await _writer.PublishAsync(running.Identity, feed, running.Signer, [new FileWrite("audience.json", "state", next.State.StoredBytes)], cancellationToken).ConfigureAwait(false);
        }

        await TakeOverSelfAudienceAsync(running, self, cancellationToken).ConfigureAwait(false);
        await ReconcileEpochKeysAsync(running, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The primary's epoch keys for <c>main</c> and every open <c>aud-*</c> (SPEC §12.2, TODO 5.1b).</summary>
    private async Task ReconcileEpochKeysAsync(Running running, CancellationToken cancellationToken)
    {
        if (_epochKeys is null || !StateRules.IsCurrentPrimary(new SigningKey(running.Signer.PublicKey), _own.Current))
        {
            return;
        }

        SelfState state = running.Log.State;
        IEnumerable<FeedName> feeds = state.Audiences.Keys.Where(a => !state.DeletedAudiences.Contains(a))
            .Select(a => FeedName.TryParse(a, out FeedName? f) ? f : null).OfType<FeedName>().Prepend(FeedName.Main);
        await _epochKeys.ReconcileAsync(running.Layout, running.Identity, _own.Current, feeds, running.Signer, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The self feed's <c>audience.json</c> under this primary (SPEC §3.2.1, §3.6 step 4): continued at the next
    /// <c>seq</c> if another device signed it (its epoch stays 0, SPEC §7.3), or started with a new topic key if there's
    /// none (a recovery without an own node).
    /// </summary>
    private async Task TakeOverSelfAudienceAsync(Running running, SigningKey self, CancellationToken cancellationToken)
    {
        string path = running.Layout.FileInFeed(running.Identity, FeedName.Self, "audience.json");
        AudienceDocument? current = File.Exists(path) && AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), out AudienceDocument? held, out _)
            ? held
            : null;
        if (current is not null && current.State.Signer == self)
        {
            return;
        }

        AudienceDocument next = current is null
            ? AudienceDocument.Create(FeedName.Self.Name, running.Identity, 1, _clock.GetUtcNow(), [], false, 0, new Key32(RandomNumberGenerator.GetBytes(Key32.Length)), running.Signer)
            : AudienceDocument.Create(FeedName.Self.Name, running.Identity, current.State.Seq + 1, _clock.GetUtcNow(), [], false, 0, current.TopicKey, running.Signer);
        await _writer.PublishAsync(running.Identity, FeedName.Self, running.Signer, [new FileWrite("audience.json", "state", next.State.StoredBytes)], cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A recovered primary with no self feed (no own node to restore it from, SPEC §3.6 step 4) rebuilds the friend list
    /// from <c>main</c>'s <c>audience.json</c>: a <c>friend.accepted</c> event for every member.
    /// </summary>
    private async Task RebuildSelfFromAudienceAsync(Running running, CancellationToken cancellationToken)
    {
        SelfState state = running.Log.State;
        if (state.Friends.Count > 0 || state.PendingIn.Count > 0 || state.PendingOut.Count > 0 || state.Unknown.Count > 0)
        {
            return;
        }

        string path = running.Layout.FileInFeed(running.Identity, FeedName.Main, "audience.json");
        if (!File.Exists(path) || !AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), out AudienceDocument? audience, out _)
            || audience.Members.Count == 0)
        {
            return;
        }

        foreach (IdentityKey member in audience.Members)
        {
            string profile = running.Layout.FileInFeed(member, FeedName.Main, "profile.md");
            string name = File.Exists(profile) && RecordReader.TryRead(await File.ReadAllBytesAsync(profile, cancellationToken).ConfigureAwait(false), out CoreRecord? record, out _)
                && record is ProfileRecord p ? p.Name : member.ToString();
            JsonObject body = new([
                new("identity", new JsonString(member.ToString())),
                new("name", new JsonString(name)),
                new("relay", JsonNull.Instance),
                new("audiences", new JsonArray([new JsonString(FeedName.Main.Name)])),
            ]);
            await running.Log.AppendAsync(SelfEventNames.Accepted, body, running.Signer, cancellationToken).ConfigureAwait(false);
        }

        LogSelfRebuilt(_logger, audience.Members.Count);
    }

    /// <summary>
    /// Folds the self feed again after another own device's events were stored (SPEC §7.5), then brings audiences (if
    /// primary) and the network in line, and tells clients about every friend whose state changed.
    /// </summary>
    private async Task ReloadSelfAsync()
    {
        List<FriendChange> changes = [];
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_running is not { } running)
            {
                return;
            }

            SelfState before = running.Log.State;
            foreach (LoadProblem problem in await running.Log.LoadAsync(_own.Current, running.Stop.Token).ConfigureAwait(false))
            {
                LogSelfProblem(_logger, problem.Path, problem.Reason);
            }

            await ReconcileAudiencesAsync(running, running.Stop.Token).ConfigureAwait(false);
            await ApplyNetworkAsync(running, running.Stop.Token).ConfigureAwait(false);
            await MaintainSelfFeedLockedAsync(running, running.Stop.Token).ConfigureAwait(false);
            SelfState after = running.Log.State;
            foreach (IdentityKey identity in after.Friends.Keys.Union(after.PendingIn.Keys).Union(after.PendingOut.Keys))
            {
                FriendState was = StateOf(before, identity);
                FriendState now = StateOf(after, identity);
                if (was != now)
                {
                    changes.Add(new FriendChange { Identity = identity.ToString(), State = now });
                }
            }
        }
        catch (Exception e) when (e is NetworkException or OperationCanceledException or InvalidOperationException or IOException)
        {
            LogPeersFailed(_logger, e);
        }
        finally
        {
            _gate.Release();
        }

        foreach (FriendChange change in changes)
        {
            Changed?.Invoke(this, change);
        }
    }

    private static FriendState StateOf(SelfState state, IdentityKey identity)
    {
        if (state.Friends.TryGetValue(identity, out FriendView? friend) && friend.Status != FriendStatus.None)
        {
            return friend.Status switch
            {
                FriendStatus.Accepted => FriendState.Accepted,
                FriendStatus.Rejected => FriendState.Rejected,
                FriendStatus.Removed => FriendState.Removed,
                _ => FriendState.Blocked,
            };
        }

        return state.PendingIn.ContainsKey(identity) ? FriendState.PendingIn : state.PendingOut.ContainsKey(identity) ? FriendState.PendingOut : FriendState.None;
    }

    /// <summary>Applies the peers again (after a recovery source was added).</summary>
    public Task RefreshPeersAsync()
    {
        return ReapplyNetworkAsync();
    }

    /// <summary>
    /// A paired or revoked own device changes the peers (SPEC §3.5): applied at once, not at the next friend change.
    /// </summary>
    private async Task ReapplyNetworkAsync()
    {
        try
        {
            await _gate.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        try
        {
            if (_running is { } running)
            {
                await ApplyNetworkAsync(running, running.Stop.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is NetworkException or OperationCanceledException or InvalidOperationException)
        {
            LogPeersFailed(_logger, e);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// The network follows the friend state (SPEC §11.1, §10.1): own devices and accepted friends' devices are the
    /// only peers, and the relays are the user's plus friends'.
    /// </summary>
    private async Task ApplyNetworkAsync(Running running, CancellationToken cancellationToken)
    {
        EndpointKey self = running.Network.LocalEndpoint;
        List<Peer> peers = [.. _own.Current.Devices
            .Where(d => !d.IsRevoked && d.Endpoint != self)
            .Select(d => new Peer(d.Endpoint, d.Role is DeviceRole.Full or DeviceRole.Node ? PeerKind.OwnDevice : PeerKind.Peer))];
        List<Uri> relays = [];
        foreach (FriendView friend in running.Log.State.Friends.Values.Where(f => f.Status == FriendStatus.Accepted))
        {
            Contact? contact = _contacts.Get(friend.Identity);
            if (contact is not null)
            {
                peers.AddRange(contact.Endpoints.Select(e => new Peer(e, PeerKind.Peer)));
                foreach (EndpointKey endpoint in contact.Endpoints)
                {
                    await running.Network.AddAddressHintsAsync(endpoint, new AddressHints(contact.Addresses, contact.Relay), cancellationToken).ConfigureAwait(false);
                }
            }

            Uri? relay = contact?.Relay ?? (friend.Relay is string r && AddressRules.CheckRelay(r) is null ? new Uri(r) : null);
            if (relay is not null && !relays.Contains(relay))
            {
                relays.Add(relay);
            }
        }

        // Friends met again after a recovery (SPEC §3.6), reached through their invite until their contact exists; never
        // one this user has since removed or blocked.
        foreach (Devices.RecoverySource source in _sources.List())
        {
            if (!running.Log.State.Friends.TryGetValue(source.Identity, out FriendView? decided) || decided.Status == FriendStatus.Accepted)
            {
                peers.AddRange(source.Endpoints.Select(e => new Peer(e, PeerKind.Peer)));
                foreach (EndpointKey endpoint in source.Endpoints)
                {
                    await running.Network.AddAddressHintsAsync(endpoint, source.Hints, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        await running.Network.SetPeersAsync([.. peers.DistinctBy(p => p.Endpoint)], cancellationToken).ConfigureAwait(false);
        await _relays.SetAsync("friends", relays, cancellationToken).ConfigureAwait(false);
    }

    private Introduction OwnIntroduction(Running running)
    {
        string path = running.Layout.FileInFeed(running.Identity, FeedName.Main, "profile.md");
        if (!File.Exists(path) || !RecordReader.TryRead(File.ReadAllBytes(path), out CoreRecord? record, out _) || record is not ProfileRecord profile)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Set your name first (SetProfile): friends see it with your request.");
        }

        return new Introduction(_own.Current, profile);
    }

    private static Uri? OwnRelay(Running running, NetworkAddresses addresses)
    {
        return addresses.Relay ?? (running.OwnRelays.Count > 0 ? running.OwnRelays[0] : null);
    }

    private static FriendRequest? ReadStoredRequest(SelfEvent received)
    {
        return received.Data.TryGet("request", out JsonValue? value) && value is JsonObject message && FriendRequest.TryRead(message, out FriendRequest? request, out _)
            ? request
            : null;
    }

    private static FriendStatus StatusOf(Running running, IdentityKey identity)
    {
        return running.Log.State.Friends.GetValueOrDefault(identity)?.Status ?? FriendStatus.None;
    }

    /// <summary>The accepted friend one of whose devices is <paramref name="endpoint"/>, if any.</summary>
    private IdentityKey? FriendOwning(Running running, EndpointKey endpoint)
    {
        foreach (FriendView friend in running.Log.State.Friends.Values.Where(f => f.Status == FriendStatus.Accepted))
        {
            if (_contacts.Get(friend.Identity)?.Endpoints.Contains(endpoint) == true)
            {
                return friend.Identity;
            }
        }

        return null;
    }

    private Running RequireRunning()
    {
        return _running ?? throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "{Identity}'s devices are now at version {Seq}.")]
    private static partial void LogDevicesUpdated(ILogger logger, IdentityKey identity, long seq);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Updating the peers after an own device change failed.")]
    private static partial void LogPeersFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Self feed: {Path} was refused: {Reason}")]
    private static partial void LogSelfProblem(ILogger logger, string path, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Friend request from {Identity}.")]
    private static partial void LogRequestReceived(ILogger logger, IdentityKey identity);

    [LoggerMessage(Level = LogLevel.Information, Message = "Now friends with {Identity}.")]
    private static partial void LogBecameFriends(ILogger logger, IdentityKey identity);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Identity} refused a friend reply: {Code} {Text}")]
    private static partial void LogDeliveryRefused(ILogger logger, IdentityKey identity, string code, string text);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Endpoint} unreachable: {Reason}")]
    private static partial void LogUnreachable(ILogger logger, EndpointKey endpoint, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Handling {Type} failed.")]
    private static partial void LogHandlerFailed(ILogger logger, string type, Exception exception);

    /// <summary>Everything that exists only while the device is unlocked.</summary>
    [LoggerMessage(Level = LogLevel.Information, Message = "Rebuilt the friend list from main's audience: {Count} friends.")]
    private static partial void LogSelfRebuilt(ILogger logger, int count);

    /// <summary>
    /// The self feed's upkeep (SPEC §7.5, TODO 4.10a): this device's progress document, and on the primary
    /// <c>state.json</c> and pruning. Runs at unlock, after other own devices' events, and every
    /// <see cref="DaemonTimings.SelfMaintenanceInterval"/>.
    /// </summary>
    internal async Task MaintainSelfFeedAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_running is { } running)
            {
                await MaintainSelfFeedLockedAsync(running, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task MaintainSelfFeedLockedAsync(Running running, CancellationToken cancellationToken)
    {
        DeviceList devices = _own.Current;
        EndpointKey self = running.Network.LocalEndpoint;
        if (devices.FindByEndpoint(self) is not { IsRevoked: false, Role: DeviceRole.Full or DeviceRole.Node })
        {
            return;
        }

        try
        {
            (bool compacted, int pruned) = await running.Log.CompactAsync(devices, self, running.Signer, _timings.SelfCompactionThreshold, cancellationToken).ConfigureAwait(false);
            await running.Log.WriteProgressAsync(self, running.Signer, cancellationToken).ConfigureAwait(false);
            if (compacted || pruned > 0)
            {
                LogCompacted(_logger, compacted, pruned);
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            LogMaintenanceFailed(_logger, e);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Self feed compacted: new state.json {Compacted}, {Pruned} events pruned (SPEC §7.5).")]
    private static partial void LogCompacted(ILogger logger, bool compacted, int pruned);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The self feed's upkeep failed.")]
    private static partial void LogMaintenanceFailed(ILogger logger, Exception exception);

    private sealed record Running(
        INetworkTransport Network, IdentityKey Identity, FolderLayout Layout, Ed25519KeyPair Signer, SelfFeedLog Log,
        IReadOnlyList<Uri> OwnRelays, CancellationTokenSource Stop)
    {
        public Task? Retries { get; set; }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Identity}'s new device list wasn't taken: {Reason}")]
    private static partial void LogKeyClash(ILogger logger, IdentityKey identity, string reason);
}
