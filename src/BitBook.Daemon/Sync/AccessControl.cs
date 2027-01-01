// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.State;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Publishing;
using BitBook.Net;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Who may download each own feed's blobs (SPEC §11.2, TODO 2.10): exactly the devices of the identities in the
/// feed's current <c>audience.json</c> (never <c>storage</c> devices, which only get mirror feeds), and for the self
/// feed only own <c>full</c> and <c>node</c> devices (SPEC §11.4). Granted at unlock and again whenever an
/// <c>audience.json</c> is published, so a removed friend loses access with the new audience.
/// </summary>
public sealed partial class AccessControl : IDisposable
{
    /// <summary>
    /// Who may read a feed is worked out and handed to the network one at a time: otherwise a grant worked out just before
    /// someone left an audience could arrive after the one without them, and stand.
    /// </summary>
    private readonly SemaphoreSlim _granting = new(1, 1);

    private readonly DaemonOptions _options;
    private readonly ContactStore _contacts;
    private readonly FriendService _friends;
    private readonly ILogger<AccessControl> _logger;
    private (INetworkTransport Network, IdentityKey Identity)? _running;

    /// <summary>Creates the access control; published audiences re-grant their feed.</summary>
    public AccessControl(DaemonOptions options, ContactStore contacts, FriendService friends, FeedWriter writer, ILogger<AccessControl> logger)
    {
        _friends = friends ?? throw new ArgumentNullException(nameof(friends));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _contacts = contacts ?? throw new ArgumentNullException(nameof(contacts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        (writer ?? throw new ArgumentNullException(nameof(writer))).Subscribe(async (published, ct) =>
        {
            if (_running is { } running && published.Owner == running.Identity && published.Files.Any(f => f.Path is "audience.json" or "devices.json"))
            {
                await GrantAsync(running.Network, running.Identity, published.Feed.Kind == FeedKind.Main ? null : published.Feed, ct).ConfigureAwait(false);
            }
        });
    }

    /// <summary>Grants every own feed.</summary>
    public async Task StartAsync(INetworkTransport network, IdentityKey identity, CancellationToken cancellationToken)
    {
        _running = (network, identity);
        await GrantAsync(network, identity, null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Stops granting (the network's grants end with it).</summary>
    public void Stop()
    {
        _running = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _granting.Dispose();
    }

    /// <summary>Grants one feed, or every own feed when <paramref name="only"/> is <see langword="null"/>.</summary>
    public async Task GrantAsync(INetworkTransport network, IdentityKey identity, FeedName? only, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        await _granting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await GrantOwnAsync(network, identity, only, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _granting.Release();
        }
    }

    private async Task GrantOwnAsync(INetworkTransport network, IdentityKey identity, FeedName? only, CancellationToken cancellationToken)
    {
        FolderLayout layout = new(_options.Folder, identity);
        if (!FeedLoader.TryLoadDevices(layout, identity, out DeviceList? own, out _))
        {
            return;
        }

        EndpointKey self = network.LocalEndpoint;
        List<EndpointKey> ownReaders = [.. own.Devices.Where(d => !d.IsRevoked && d.Endpoint != self && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint)];
        foreach (FeedName feed in only is null ? FolderFeeds.Own(layout).Concat(FolderFeeds.Mirrors(layout)) : [only])
        {
            List<EndpointKey> readers = [.. ownReaders];
            if (feed.Kind == FeedKind.Mirror)
            {
                // A mirror goes to the owner's storage devices, and to the readers its readers.json names (SPEC §12.4).
                readers.AddRange(own.Devices.Where(d => !d.IsRevoked && d.Role == DeviceRole.Storage).Select(d => d.Endpoint));
                string readersPath = layout.FileInFeed(identity, feed, "readers.json");
                if (File.Exists(readersPath) && ReadersDocument.TryParse(await File.ReadAllBytesAsync(readersPath, cancellationToken).ConfigureAwait(false), out ReadersDocument? mirrorReaders, out _))
                {
                    readers.AddRange(mirrorReaders.Endpoints);
                }
            }
            else if (feed.Kind != FeedKind.Self)
            {
                string path = layout.FileInFeed(identity, feed, "audience.json");
                if (!File.Exists(path) || !AudienceDocument.TryParse(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), out AudienceDocument? audience, out _))
                {
                    continue;
                }

                foreach (IdentityKey member in audience.Members)
                {
                    readers.AddRange(_contacts.Get(member)?.Devices.Devices.Where(d => !d.IsRevoked && d.Role != DeviceRole.Storage).Select(d => d.Endpoint) ?? []);
                }
            }

            try
            {
                await network.SetFeedAccessAsync(feed.FeedId(identity), [.. readers.Distinct()], cancellationToken).ConfigureAwait(false);
            }
            catch (NetworkException e)
            {
                LogGrantFailed(_logger, feed.Name, e);
            }
        }
    }

    /// <summary>
    /// Grants a held friend's feed for mesh serving (SPEC §11.3): to own <c>full</c>/<c>node</c> devices, to the
    /// devices of its audience's members who are this user's friends, only while that audience allows mesh, and to the
    /// owner's own devices (they fetch it back after a recovery, SPEC §3.6).
    /// </summary>
    public async Task GrantReceivedAsync(INetworkTransport network, IdentityKey self, IdentityKey owner, FeedName feed, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(feed);
        await _granting.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await GrantHeldAsync(network, self, owner, feed, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _granting.Release();
        }
    }

    private async Task GrantHeldAsync(INetworkTransport network, IdentityKey self, IdentityKey owner, FeedName feed, CancellationToken cancellationToken)
    {
        FolderLayout layout = new(_options.Folder, self);
        if (!FeedLoader.TryLoadDevices(layout, self, out DeviceList? own, out _))
        {
            return;
        }

        EndpointKey here = network.LocalEndpoint;
        List<EndpointKey> readers = [.. own.Devices.Where(d => !d.IsRevoked && d.Endpoint != here && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint)];
        IReadOnlyList<IdentityKey> friends = _friends.AcceptedFriends();
        AudienceDocument? audience = MeshRules.HeldAudience(layout, owner, feed);
        foreach (IdentityKey member in friends.Where(f => MeshRules.MayServe(audience, feed, f, requesterIsFriend: true)))
        {
            readers.AddRange(_contacts.Get(member)?.Devices.Devices.Where(d => !d.IsRevoked && d.Role != DeviceRole.Storage).Select(d => d.Endpoint) ?? []);
        }

        // The owner's own devices may always fetch their feed back from here (recovery, SPEC §3.6 step 4).
        if (friends.Contains(owner))
        {
            readers.AddRange(_contacts.Get(owner)?.Devices.Devices.Where(d => !d.IsRevoked && d.Role != DeviceRole.Storage).Select(d => d.Endpoint) ?? []);
        }

        try
        {
            await network.SetFeedAccessAsync(feed.FeedId(owner), [.. readers.Distinct()], cancellationToken).ConfigureAwait(false);
        }
        catch (NetworkException e)
        {
            LogGrantFailed(_logger, $"{owner}/{feed.Name}", e);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Granting {Feed} failed.")]
    private static partial void LogGrantFailed(ILogger logger, string feed, Exception exception);
}
