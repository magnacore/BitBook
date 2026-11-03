// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Friends;
using BitBook.Net;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Downloads in progress (TODO 3.7): every file <see cref="FeedSync"/> fetches as a blob of its own (media, hash
/// sequences, <c>FetchMedia</c>) is a <see cref="Transfer"/>. It's reported through <see cref="Changed"/> when it starts,
/// at most every <see cref="ReportEvery"/> while it runs, whenever its provider changes, and when it ends, each time with
/// the totals of its record and of its feed's owner. Whose device the provider is comes from this user's own device list
/// and the contacts; how it's reached, from the network's connection events (<see cref="Observe"/>). Thread-safe.
/// </summary>
/// <param name="contacts">Friends' device lists, to name a provider's owner.</param>
/// <param name="own">This user's device list.</param>
/// <param name="clock">The clock, for throttling.</param>
public sealed class Transfers(ContactStore contacts, OwnDevices own, TimeProvider clock)
{
    /// <summary>The least time between two progress reports of one transfer.</summary>
    public static readonly TimeSpan ReportEvery = TimeSpan.FromMilliseconds(250);

    private readonly Lock _lock = new();
    private readonly HashSet<Transfer> _active = [];
    private readonly Dictionary<EndpointKey, ConnectionType> _connections = [];

    /// <summary>A transfer started, moved on, changed provider or ended.</summary>
    public event EventHandler<TransferProgress>? Changed;

    /// <summary>Starts tracking the download of <paramref name="path"/> in <paramref name="owner"/>'s <paramref name="feed"/>.</summary>
    public Transfer Start(IdentityKey owner, FeedName feed, string path, long size)
    {
        ArgumentNullException.ThrowIfNull(feed);
        ArgumentNullException.ThrowIfNull(path);
        Transfer transfer = new(this, owner, feed, path, RecordOf(path), size, clock.GetUtcNow());
        lock (_lock)
        {
            _active.Add(transfer);
        }

        Raise(transfer, force: true);
        return transfer;
    }

    /// <summary>Follows the network's connection events, so each provider's connection kind is known.</summary>
    public void Observe(NetworkEvent item)
    {
        lock (_lock)
        {
            switch (item)
            {
                case PeerConnected connected:
                    _connections[connected.Endpoint] = connected.Type;
                    break;
                case ConnectionTypeChanged changed:
                    _connections[changed.Endpoint] = changed.Type;
                    break;
                case PeerDisconnected disconnected:
                    _connections.Remove(disconnected.Endpoint);
                    break;
                case NetworkRestarted:
                    _connections.Clear();
                    break;
            }
        }
    }

    /// <summary>The transfers running now, oldest first.</summary>
    public IReadOnlyList<TransferProgress> List()
    {
        lock (_lock)
        {
            return [.. _active.OrderBy(t => t.Started).Select(ToProgress)];
        }
    }

    internal void Raise(Transfer transfer, bool force)
    {
        TransferProgress progress;
        lock (_lock)
        {
            DateTimeOffset now = clock.GetUtcNow();
            if (!force && now - transfer.LastReport < ReportEvery)
            {
                return;
            }

            transfer.LastReport = now;
            if (transfer.State != TransferState.Active)
            {
                _active.Remove(transfer);
            }

            progress = ToProgress(transfer);
        }

        Changed?.Invoke(this, progress);
    }

    /// <summary>Whose device <paramref name="provider"/> is: this user's, or a contact's (the feed's owner or a mutual friend).</summary>
    internal IdentityKey? OwnerOf(EndpointKey provider)
    {
        try
        {
            DeviceList mine = own.Current;
            if (mine.FindByEndpoint(provider) is not null)
            {
                return mine.Identity;
            }
        }
        catch (InvalidOperationException)
        {
            // Not running: no own list to look in.
        }

        return contacts.List().FirstOrDefault(c => c.Devices.FindByEndpoint(provider) is not null)?.Identity;
    }

    /// <summary>The record a feed path belongs to: <c>media/YYYY/MM/&lt;ULID&gt;/…</c> or <c>&lt;kind&gt;/YYYY/MM/&lt;ULID&gt;.md</c>.</summary>
    internal static string RecordOf(string path)
    {
        string[] parts = path.Split('/');
        if (parts.Length < 4)
        {
            return string.Empty;
        }

        string ulid = parts[0] == "media" ? parts[3] : Path.GetFileNameWithoutExtension(parts[3]);
        return Ulid.TryParse(ulid, out _) ? ulid : string.Empty;
    }

    private TransferProgress ToProgress(Transfer transfer)
    {
        // Totals over what's running, plus this transfer if it just ended (so its last report still counts it).
        List<Transfer> sameOwner = [.. _active.Where(t => t.Owner == transfer.Owner)];
        if (!_active.Contains(transfer))
        {
            sameOwner.Add(transfer);
        }

        List<Transfer> sameRecord = [.. sameOwner.Where(t => transfer.Record.Length > 0 && t.Record == transfer.Record)];
        ConnectionKind connection = transfer.Provider is EndpointKey provider && _connections.TryGetValue(provider, out ConnectionType type)
            ? type switch { ConnectionType.Direct => ConnectionKind.Direct, ConnectionType.Relay => ConnectionKind.Relay, _ => ConnectionKind.Unspecified }
            : ConnectionKind.Unspecified;
        return new TransferProgress
        {
            FeedOwner = transfer.Owner.ToString(),
            Feed = transfer.Feed.Name,
            Path = transfer.Path,
            RecordId = transfer.Record,
            State = transfer.State,
            BytesDone = (ulong)transfer.Done,
            BytesTotal = (ulong)transfer.Total,
            Provider = transfer.Provider?.ToString() ?? string.Empty,
            ProviderIdentity = transfer.ProviderOwner?.ToString() ?? string.Empty,
            Connection = connection,
            Error = transfer.Error ?? string.Empty,
            RecordTotals = Totals(sameRecord),
            OwnerTotals = Totals(sameOwner),
        };
    }

    private static TransferTotals Totals(List<Transfer> transfers)
    {
        return new TransferTotals
        {
            BytesDone = (ulong)transfers.Sum(t => t.Done),
            BytesTotal = (ulong)transfers.Sum(t => t.Total),
            Active = (uint)transfers.Count(t => t.State == TransferState.Active),
        };
    }
}

/// <summary>
/// One download (<see cref="Transfers.Start"/>): pass it as the fetch's progress, then <see cref="Complete"/> once the
/// file is verified. Disposed without that, it ends as failed.
/// </summary>
public sealed class Transfer : IProgress<FetchProgress>, IDisposable
{
    private readonly Transfers _transfers;

    internal Transfer(Transfers transfers, IdentityKey owner, FeedName feed, string path, string record, long size, DateTimeOffset started)
    {
        _transfers = transfers;
        Owner = owner;
        Feed = feed;
        Path = path;
        Record = record;
        Total = size;
        Started = started;
    }

    internal IdentityKey Owner { get; }

    internal FeedName Feed { get; }

    internal string Path { get; }

    internal string Record { get; }

    internal DateTimeOffset Started { get; }

    internal long Done { get; private set; }

    internal long Total { get; private set; }

    internal EndpointKey? Provider { get; private set; }

    internal IdentityKey? ProviderOwner { get; private set; }

    internal TransferState State { get; private set; } = TransferState.Active;

    internal string? Error { get; private set; }

    internal DateTimeOffset LastReport { get; set; }

    /// <inheritdoc />
    public void Report(FetchProgress value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (State != TransferState.Active)
        {
            return;
        }

        bool moved = value.Provider is EndpointKey provider && provider != Provider;
        if (moved)
        {
            Provider = value.Provider;
            ProviderOwner = _transfers.OwnerOf(value.Provider!.Value);
        }

        Done = value.BytesDone;
        Total = Math.Max(Total, value.BytesTotal);
        _transfers.Raise(this, force: moved);
    }

    /// <summary>The file is verified and in the folder.</summary>
    public void Complete()
    {
        End(TransferState.Done, null);
    }

    /// <summary>The download stopped, and why.</summary>
    public void Fail(string reason)
    {
        End(TransferState.Failed, reason);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        End(TransferState.Failed, "stopped before the file was verified");
    }

    private void End(TransferState state, string? error)
    {
        if (State != TransferState.Active)
        {
            return;
        }

        State = state;
        Error = error;
        if (state == TransferState.Done)
        {
            Done = Total;
        }

        _transfers.Raise(this, force: true);
    }
}
