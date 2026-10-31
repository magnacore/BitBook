// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Messages;
using BitBook.Core.State;
using BitBook.Daemon.Networking;
using BitBook.Daemon.Publishing;
using BitBook.Daemon.Sync;
using BitBook.Net;

namespace BitBook.Daemon.Presence;

/// <summary>
/// Presence (SPEC §10.3, TODO 2.11): where this device can be reached, published in the own main feed, so only friends
/// see its direct addresses (invariant 8); and where friends' devices can be reached, from their presence documents.
/// <list type="bullet">
/// <item>Published at every start (with a new random <c>instance</c>, SPEC §3.7) and when the addresses change, at most
/// once per 5 minutes.</item>
/// <item>Consumed whenever a friend's main feed is indexed: each document is checked against the friend's device list
/// (binding: endpoint and signer of one non-revoked device), then becomes address hints and relays for the network.</item>
/// </list>
/// </summary>
public sealed partial class PresenceService : IAsyncDisposable
{
    private readonly DaemonOptions _options;
    private readonly FeedWriter _writer;
    private readonly RelayRegistry _relays;
    private readonly DaemonTimings _timings;
    private readonly TimeProvider _clock;
    private readonly ILogger<PresenceService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Running? _running;

    /// <summary>Creates the service; friends' main feeds are read after each indexing.</summary>
    public PresenceService(DaemonOptions options, FeedWriter writer, FeedIndexer indexer, RelayRegistry relays, DaemonTimings timings, TimeProvider clock, ILogger<PresenceService> logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
        _relays = relays ?? throw new ArgumentNullException(nameof(relays));
        _timings = timings ?? throw new ArgumentNullException(nameof(timings));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        (indexer ?? throw new ArgumentNullException(nameof(indexer))).Updated += (_, updated) =>
        {
            if (updated.Feed == FeedName.Main.Name && _running is { } running && IdentityKey.TryParse(updated.Owner, out IdentityKey owner))
            {
                _ = Task.Run(() => ConsumeAsync(running, owner, running.Stop.Token), CancellationToken.None);
            }
        };
    }

    /// <summary>Publishes this device's presence and reads every friend's held presence.</summary>
    public async Task StartAsync(INetworkTransport network, DeviceSecrets secrets, IdentityKey identity, IReadOnlyList<Uri> ownRelays, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(secrets);
        Running running = new(network, identity, new FolderLayout(_options.Folder, identity), Ed25519KeyPair.FromSeed(secrets.SigningSeed), [.. ownRelays],
            RandomNumberGenerator.GetBytes(16), new CancellationTokenSource());
        _running = running;
        IAsyncEnumerable<NetworkEvent> events = network.SubscribeAsync(running.Stop.Token);
        running.Events = Task.Run(() => WatchAsync(running, events), CancellationToken.None);
        await PublishAsync(running, cancellationToken).ConfigureAwait(false);
        foreach (IdentityKey owner in HeldOwners(running))
        {
            await ConsumeAsync(running, owner, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Stops publishing and reading.</summary>
    public async Task StopAsync()
    {
        Running? running = Interlocked.Exchange(ref _running, null);
        if (running is null)
        {
            return;
        }

        await running.Stop.CancelAsync().ConfigureAwait(false);
        foreach (Task? task in new[] { running.Events, running.Pending })
        {
            if (task is not null)
            {
                await task.ConfigureAwait(false);
            }
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        _gate.Release();
        running.Stop.Dispose();
        running.Signer.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    /// <summary>
    /// DHT bootstrap nodes from the presence documents held here (SPEC §10.1, E10): every friend's and other own device's
    /// published DHT node, verified, at most 32. They're learned at the next start (the DHT takes them when it's built).
    /// </summary>
    /// <param name="layout">The folder.</param>
    /// <param name="self">This device, whose own node isn't a bootstrap node for itself.</param>
    public static IReadOnlyList<string> HeldDhtNodes(FolderLayout layout, EndpointKey self)
    {
        ArgumentNullException.ThrowIfNull(layout);
        IEnumerable<IdentityKey> owners = FolderFeeds.Received(layout).Select(r => r.Owner).Append(layout.Owner).Distinct();
        List<string> nodes = [];
        foreach (IdentityKey owner in owners)
        {
            string directory = Path.Combine(layout.FeedDirectory(owner, FeedName.Main), "presence");
            if (!Directory.Exists(directory) || !FeedLoader.TryLoadDevices(layout, owner, out DeviceList? devices, out _))
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(directory, "*.json"))
            {
                // Valid only if bound to a current device of its owner (SPEC §10.3), as when presence is used for addresses.
                if (PresenceDocument.TryParse(File.ReadAllBytes(file), out PresenceDocument? presence, out _) && presence.Endpoint != self
                    && presence.CheckBinding(devices, $"presence/{Path.GetFileName(file)}") is null)
                {
                    nodes.AddRange(presence.DhtAddresses);
                }
            }
        }

        return [.. nodes.Distinct(StringComparer.Ordinal).Take(32)];
    }

    /// <summary>
    /// The DHT node's addresses for friends (SPEC §10.3 <c>dht</c>, E10): the device's direct IPv4 addresses with the DHT's
    /// port (the node listens on IPv4), none when no DHT runs.
    /// </summary>
    internal static IReadOnlyList<string> DhtNodes(IReadOnlyList<string> direct, int dhtPort)
    {
        if (dhtPort is <= 0 or > ushort.MaxValue)
        {
            return [];
        }

        return [.. direct.Select(a => IPEndPoint.TryParse(a, out IPEndPoint? ep) && ep.AddressFamily == AddressFamily.InterNetwork ? $"{ep.Address}:{dhtPort}" : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).Take(AddressRules.MaxAddresses)];
    }

    /// <summary>Writes the next presence document with the network's current addresses.</summary>
    private async Task PublishAsync(Running running, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            NetworkAddresses addresses = await running.Network.GetAddressesAsync(cancellationToken).ConfigureAwait(false);
            List<string> direct = [.. addresses.Direct.Where(a => AddressRules.CheckAddress(a) is null).Distinct(StringComparer.Ordinal).Take(AddressRules.MaxAddresses)];
            Uri? relay = addresses.Relay ?? (running.OwnRelays.Count > 0 ? running.OwnRelays[0] : null);
            EndpointKey endpoint = running.Network.LocalEndpoint;
            string path = $"presence/{endpoint}.json";
            string full = running.Layout.FileInFeed(running.Identity, FeedName.Main, path);
            long seq = File.Exists(full) && PresenceDocument.TryParse(await File.ReadAllBytesAsync(full, cancellationToken).ConfigureAwait(false), out PresenceDocument? held, out _)
                ? held.State.Seq + 1
                : 1;
            DateTimeOffset now = _clock.GetUtcNow();
            PresenceDocument presence = PresenceDocument.Create(running.Identity, endpoint, seq, now, direct, relay?.OriginalString, running.Instance, running.Signer, DhtNodes(direct, addresses.DhtPort));
            await _writer.PublishAsync(running.Identity, FeedName.Main, running.Signer, [new FileWrite(path, "state", presence.State.StoredBytes)], cancellationToken).ConfigureAwait(false);
            running.LastPublished = now;
            running.Published = (direct, relay);
            LogPublished(_logger, seq, direct.Count, relay);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Publishes again when the addresses changed: now if 5 minutes passed since the last document, else once at that
    /// moment (later changes before then are folded into it).
    /// </summary>
    private async Task OnAddressesChangedAsync(Running running, NetworkAddresses addresses)
    {
        if (running.Published is { } published && addresses.Direct.Order(StringComparer.Ordinal).SequenceEqual(published.Direct.Order(StringComparer.Ordinal))
            && addresses.Relay == published.Relay)
        {
            return;
        }

        TimeSpan wait = running.LastPublished + _timings.PresenceInterval - _clock.GetUtcNow();
        if (wait <= TimeSpan.Zero)
        {
            await PublishAsync(running, running.Stop.Token).ConfigureAwait(false);
        }
        else if (running.Pending is null || running.Pending.IsCompleted)
        {
            running.Pending = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(wait, _clock, running.Stop.Token).ConfigureAwait(false);
                    await PublishAsync(running, running.Stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Locked meanwhile.
                }
            }, CancellationToken.None);
        }
    }

    /// <summary>
    /// Reads an identity's held presence documents (a friend's, or other own devices'): verified and bound to the
    /// device list, they become address hints and relays.
    /// </summary>
    private async Task ConsumeAsync(Running running, IdentityKey owner, CancellationToken cancellationToken)
    {
        try
        {
            if (!FeedLoader.TryLoadDevices(running.Layout, owner, out DeviceList? devices, out _))
            {
                return;
            }

            string directory = Path.Combine(running.Layout.FeedDirectory(owner, FeedName.Main), "presence");
            List<Uri> relays = [];
            foreach (string file in Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.json") : [])
            {
                string path = $"presence/{Path.GetFileName(file)}";
                if (!PresenceDocument.TryParse(await File.ReadAllBytesAsync(file, cancellationToken).ConfigureAwait(false), out PresenceDocument? presence, out _)
                    || presence.Owner != owner || presence.CheckBinding(devices, path) is not null || presence.Endpoint == running.Network.LocalEndpoint)
                {
                    continue;
                }

                // Only well-formed addresses and https relays reach the network, however the document was written.
                List<string> direct = [.. presence.Addresses.Where(a => AddressRules.CheckAddress(a) is null).Take(AddressRules.MaxAddresses)];
                Uri? relay = presence.Relay is string r && AddressRules.CheckRelay(r) is null ? new Uri(r) : null;
                await running.Network.AddAddressHintsAsync(presence.Endpoint, new AddressHints(direct, relay), cancellationToken).ConfigureAwait(false);
                if (relay is not null)
                {
                    relays.Add(relay);
                }
            }

            await _relays.SetAsync($"presence:{owner}", relays, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or NetworkException or UnauthorizedAccessException)
        {
            LogConsumeFailed(_logger, owner, e);
        }
        catch (OperationCanceledException)
        {
            // Locked meanwhile.
        }
    }

    private async Task WatchAsync(Running running, IAsyncEnumerable<NetworkEvent> events)
    {
        try
        {
            await foreach (NetworkEvent item in events.ConfigureAwait(false))
            {
                if (item is AddressesChanged changed)
                {
                    await OnAddressesChangedAsync(running, changed.Addresses).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping.
        }
        catch (Exception e) when (e is IOException or NetworkException or InvalidOperationException)
        {
            LogPublishFailed(_logger, e);
        }
    }

    /// <summary>This identity and every friend whose main feed is held.</summary>
    private IEnumerable<IdentityKey> HeldOwners(Running running)
    {
        yield return running.Identity;
        string peers = Path.Combine(_options.Folder, "feeds", "peers");
        foreach (string directory in Directory.Exists(peers) ? Directory.EnumerateDirectories(peers) : [])
        {
            if (IdentityKey.TryParse(Path.GetFileName(directory), out IdentityKey friend) && friend != running.Identity)
            {
                yield return friend;
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Presence {Seq} published: {Count} direct addresses, relay {Relay}.")]
    private static partial void LogPublished(ILogger logger, long seq, int count, Uri? relay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Publishing presence failed.")]
    private static partial void LogPublishFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading {Owner}'s presence failed.")]
    private static partial void LogConsumeFailed(ILogger logger, IdentityKey owner, Exception exception);

    private sealed record Running(
        INetworkTransport Network, IdentityKey Identity, FolderLayout Layout, Ed25519KeyPair Signer, IReadOnlyList<Uri> OwnRelays, byte[] Instance, CancellationTokenSource Stop)
    {
        public Task? Events { get; set; }

        public Task? Pending { get; set; }

        public DateTimeOffset LastPublished { get; set; }

        public (IReadOnlyList<string> Direct, Uri? Relay)? Published { get; set; }
    }
}
