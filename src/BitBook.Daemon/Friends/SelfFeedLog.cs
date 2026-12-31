// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.SelfFeed;
using BitBook.Core.State;
using BitBook.Daemon.Publishing;

namespace BitBook.Daemon.Friends;

/// <summary>
/// The self feed's event log (SPEC §7.5): the source of truth for friends, requests and blocks. It's loaded from the
/// folder with every chain and signature verified again, appended to through the <see cref="FeedWriter"/>, and folded
/// into <see cref="State"/>, which is mirrored to <c>.local/friends.json</c> after every change (SPEC §4.3). Not
/// thread-safe: the caller serializes.
/// </summary>
/// <param name="folder">The BitBook folder.</param>
/// <param name="owner">The identity.</param>
/// <param name="writer">The folder's writer.</param>
/// <param name="clock">The clock.</param>
public sealed class SelfFeedLog(string folder, IdentityKey owner, FeedWriter writer, TimeProvider clock)
{
    private readonly FolderLayout _layout = new(folder, owner);
    private readonly List<SelfEvent> _events = [];

    /// <summary>Where each held event was first added (SPEC §7.5 <c>origin</c>), and its file if it has one still.</summary>
    private readonly Dictionary<SelfEvent, (Origin Origin, string? Path)> _origins = [];

    /// <summary>The latest progress document of each own device (SPEC §7.5).</summary>
    private readonly Dictionary<EndpointKey, ProgressDocument> _progress = [];

    /// <summary>The current <c>state.json</c>, if any.</summary>
    private SelfStateDocument? _state;

    /// <summary>The folded state.</summary>
    public SelfState State { get; private set; } = SelfFold.Fold([], DateTimeOffset.MinValue);

    /// <summary>Raised after every fold (a load or a new event), with the new <see cref="State"/>.</summary>
    public event EventHandler<SelfState>? Folded;

    /// <summary>Loads every verified event of the self feed and folds them.</summary>
    /// <returns>The problems found (files that failed verification), for the caller to report.</returns>
    public async Task<IReadOnlyList<LoadProblem>> LoadAsync(DeviceList ownDevices, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ownDevices);
        LoadedFeed feed = await FeedLoader.LoadAsync(_layout, owner, FeedName.Self, ownDevices, null, cancellationToken).ConfigureAwait(false);
        List<LoadProblem> problems = [.. feed.Problems];
        _events.Clear();
        _origins.Clear();
        _progress.Clear();
        _state = null;
        LoadCompacted(feed, ownDevices, problems);
        foreach (FeedFile file in feed.Files.Where(f => f.Path.StartsWith("progress/", StringComparison.Ordinal)))
        {
            if (ProgressDocument.TryParse(await File.ReadAllBytesAsync(_layout.FileInFeed(owner, FeedName.Self, file.Path), cancellationToken).ConfigureAwait(false), out ProgressDocument? progress, out _)
                && progress.CheckBinding(ownDevices, file.Path) is null)
            {
                _progress[progress.Endpoint] = progress;
            }
        }

        foreach (FeedFile file in feed.Files.Where(f => f.Path.StartsWith("events/", StringComparison.Ordinal)))
        {
            byte[] bytes = await File.ReadAllBytesAsync(_layout.FileInFeed(owner, FeedName.Self, file.Path), cancellationToken).ConfigureAwait(false);
            if (!SelfEvent.TryParse(bytes, out SelfEvent? selfEvent, out string? error))
            {
                problems.Add(new LoadProblem(file.Path, error));
            }
            else if (FeedLoader.CheckSigner(selfEvent.Signer, () => true, ownDevices, feed.Merge.Files[file.Path].Origins) is string signerError)
            {
                // Signed by a full own device (SPEC §3.2 roles), and a revoked one's only from its own chain.
                problems.Add(new LoadProblem(file.Path, $"{signerError} (SPEC §7.5)"));
            }
            else if (file.Path != PathOf(selfEvent.Id))
            {
                problems.Add(new LoadProblem(file.Path, "the event's path doesn't match its ULID (SPEC §4.1)"));
            }
            else
            {
                Add(selfEvent, feed.Merge.Files[file.Path].Origin, file.Path);
            }
        }

        await RefoldAsync(cancellationToken).ConfigureAwait(false);
        return problems;
    }

    /// <summary>
    /// The events <c>state.json</c> carries (SPEC §7.5), each verified as if it had arrived on its own: its signature,
    /// and its signer against its origin (a revoked device's only from within its <c>last_seq</c>, SPEC §3.2).
    /// </summary>
    private void LoadCompacted(LoadedFeed feed, DeviceList ownDevices, List<LoadProblem> problems)
    {
        if (feed.Files.All(f => f.Path != "state.json"))
        {
            return;
        }

        if (!SelfStateDocument.TryParse(File.ReadAllBytes(_layout.FileInFeed(owner, FeedName.Self, "state.json")), out SelfStateDocument? state, out string? error))
        {
            problems.Add(new LoadProblem("state.json", error));
            return;
        }

        _state = state;
        foreach (CompactedEvent compacted in state.Events)
        {
            Origin origin = new(compacted.OriginSigner, compacted.OriginSeq);
            if (!SelfEvent.TryFromDocument(compacted.Event, out SelfEvent? selfEvent, out error) || !selfEvent.VerifyEmbedded())
            {
                problems.Add(new LoadProblem("state.json", $"an embedded event doesn't verify: {error ?? "bad signature"} (SPEC §7.5)"));
            }
            else if (FeedLoader.CheckSigner(selfEvent.Signer, () => true, ownDevices, [origin]) is string signerError)
            {
                problems.Add(new LoadProblem("state.json", $"{signerError} (SPEC §7.5)"));
            }
            else
            {
                Add(selfEvent, origin, path: null);
            }
        }
    }

    private void Add(SelfEvent selfEvent, Origin origin, string? path)
    {
        // An event both in state.json and still in its file is one event.
        if (_events.FirstOrDefault(e => e.Id == selfEvent.Id && e.Signer == selfEvent.Signer) is { } known)
        {
            _origins[known] = (_origins[known].Origin, path ?? _origins[known].Path);
            return;
        }

        _events.Add(selfEvent);
        _origins[selfEvent] = (origin, path);
    }

    /// <summary>
    /// Per own chain of the self feed (its signer), the batch <c>seq</c> this device holds (SPEC §7.5 <c>held</c>): its
    /// verified head. Chains arrive whole up to their head, so it's gap-free.
    /// </summary>
    public Dictionary<SigningKey, long> Held()
    {
        Dictionary<SigningKey, long> held = [];
        string manifests = Path.Combine(_layout.FeedDirectory(owner, FeedName.Self), ".manifest");
        foreach (string chain in Directory.Exists(manifests) ? Directory.EnumerateDirectories(manifests) : [])
        {
            string head = Path.Combine(chain, "head.json");
            if (File.Exists(head) && Head.TryParse(File.ReadAllBytes(head), out Head? parsed, out _) && parsed.Owner == owner)
            {
                held[parsed.Signer] = parsed.Seq;
            }
        }

        return held;
    }

    /// <summary>
    /// Writes this device's progress document (SPEC §7.5) if what it holds changed since the last one. Every own
    /// <c>full</c> and <c>node</c> device keeps one; pruning waits for all of them. Returns whether one was written.
    /// </summary>
    public async Task<bool> WriteProgressAsync(EndpointKey self, Ed25519KeyPair signer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signer);
        Dictionary<SigningKey, long> held = Held();
        ProgressDocument? last = _progress.GetValueOrDefault(self);
        if (held.Count == 0 || (last is not null && last.Held.Count == held.Count && held.All(h => last.Held.TryGetValue(h.Key, out long s) && OnlyProgressSince(h.Key, s, h.Value))))
        {
            return false;
        }

        // The document travels in this device's next batch, which it then holds too: counting it keeps the next check from
        // seeing a change that's only the document itself (and writing again, forever). The caller serializes publishes.
        SigningKey mine = new(signer.PublicKey);
        held[mine] = held.GetValueOrDefault(mine) + 1;

        ProgressDocument progress = ProgressDocument.Create(self, (last?.State.Seq ?? 0) + 1, clock.GetUtcNow(), held, signer);
        await writer.PublishAsync(owner, FeedName.Self, signer, [new FileWrite($"progress/{self}.json", "state", progress.State.StoredBytes)], cancellationToken).ConfigureAwait(false);
        _progress[self] = progress;
        return true;
    }

    /// <summary>
    /// Whether <paramref name="signer"/>'s chain moved from <paramref name="from"/> to <paramref name="to"/> only by
    /// batches carrying progress documents. Those hold no events, which is all pruning counts (SPEC §7.5): writing a new
    /// document for one would answer the other device's, and it this one's, for ever (TODO 5.2). Anything else, a batch
    /// that isn't held as a file (a snapshot start) or a chain that went back, counts as a change.
    /// </summary>
    private bool OnlyProgressSince(SigningKey signer, long from, long to)
    {
        if (to == from)
        {
            return true;
        }

        if (to < from)
        {
            return false;
        }

        string batches = Path.Combine(_layout.ManifestDirectory(owner, FeedName.Self, signer), "batches");
        for (long seq = from + 1; seq <= to; seq++)
        {
            string path = Path.Combine(batches, seq.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".json");
            if (!File.Exists(path) || !Batch.TryParse(File.ReadAllBytes(path), out Batch? batch, out _)
                || batch.Snapshot is not null || batch.Ops.Count == 0 || batch.Ops.Any(op => !op.Path.StartsWith("progress/", StringComparison.Ordinal)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The primary's compaction (SPEC §7.5, TODO 4.10a). A new <c>state.json</c>, folding everything held, is written
    /// once at least <paramref name="threshold"/> events lie beyond the current one, or when events can be pruned: those
    /// every own device's progress document and the new <c>state.json</c> hold, at least 30 days old. The new
    /// <c>state.json</c> and the <c>remove</c> ops travel in <b>one batch</b>, so no device ever holds the removals without
    /// the document that carries what they decided. Removed files go to <c>.local/trash/</c>. Only a <c>full</c> device's
    /// batch may remove (SPEC §3.2), so a node primary only writes <c>state.json</c>. Returns what it did.
    /// </summary>
    public async Task<(bool Compacted, int Pruned)> CompactAsync(DeviceList devices, EndpointKey self, Ed25519KeyPair signer, int threshold, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(devices);
        ArgumentNullException.ThrowIfNull(signer);
        if (devices.Primary != self || devices.FindByEndpoint(self) is not { IsRevoked: false } me)
        {
            return (false, 0);
        }

        DateTimeOffset now = clock.GetUtcNow();
        Dictionary<SigningKey, long> held = Held();
        IReadOnlyDictionary<SigningKey, long> covered = _state?.Held ?? new Dictionary<SigningKey, long>();

        // A new state.json's held never goes back for any chain (SPEC §7.5).
        if (!covered.All(c => held.TryGetValue(c.Key, out long holds) && holds >= c.Value))
        {
            return (false, 0);
        }

        int beyond = _origins.Values.Count(o => !covered.TryGetValue(o.Origin.Signer, out long s) || o.Origin.Seq > s);
        List<string> prune = me.Role != DeviceRole.Full ? [] : [.. _origins
            .Where(o => o.Value.Path is not null && SelfCompaction.MayPrune(o.Key, o.Value.Origin, now, held, devices, _progress))
            .Select(o => o.Value.Path!)
            .Order(StringComparer.Ordinal)];
        if (beyond < threshold && prune.Count == 0)
        {
            return (false, 0);
        }

        IReadOnlyList<CompactedEvent> events = SelfCompaction.ForState(_origins.Select(o => (o.Key, o.Value.Origin)), held, now);
        SelfStateDocument state = SelfStateDocument.Create((_state?.State.Seq ?? 0) + 1, held, events, signer);
        await writer.PublishAsync(owner, FeedName.Self, signer, [new FileWrite("state.json", "state", state.State.StoredBytes)], cancellationToken, removals: prune).ConfigureAwait(false);
        _state = state;
        foreach (SelfEvent pruned in _origins.Where(o => o.Value.Path is not null && prune.Contains(o.Value.Path)).Select(o => o.Key).ToList())
        {
            // Still folded: state.json carries what it decides (the losers it drops change nothing).
            _origins[pruned] = (_origins[pruned].Origin, null);
        }

        return (true, prune.Count);
    }

    /// <summary>
    /// Writes a new event, signed by <paramref name="signer"/>, with a ULID above that of every held event with the same
    /// merge key (SPEC §7.5, monotonic ULIDs; pending future ones included), and folds it in.
    /// </summary>
    public async Task<SelfEvent> AppendAsync(string name, JsonObject data, Ed25519KeyPair signer, CancellationToken cancellationToken)
    {
        DateTimeOffset now = clock.GetUtcNow();
        Ulid id = Ulid.New(now);
        Ulid highest = _events.Where(e => SelfFold.SharesMergeKey(e, name, data)).Select(e => e.Id).DefaultIfEmpty(Ulid.Zero).Max();
        if (id <= highest)
        {
            // A clock behind the newest event: step just past it, so the new event still wins its merge key.
            id = Ulid.FromParts(highest.UnixTimeMilliseconds + 1, RandomNumberGenerator.GetBytes(10));
        }

        byte[] bytes = SelfEvent.Create(id, now, name, data, signer);
        if (!SelfEvent.TryParse(bytes, out SelfEvent? selfEvent, out string? error))
        {
            throw new InvalidOperationException($"A self event didn't read back: {error}");
        }

        PublishedBatch batch = await writer.PublishAsync(owner, FeedName.Self, signer, [new FileWrite(PathOf(id), "event", bytes)], cancellationToken).ConfigureAwait(false);
        Add(selfEvent, new Origin(new SigningKey(signer.PublicKey), batch.Batch.Seq), PathOf(id));
        await RefoldAsync(cancellationToken).ConfigureAwait(false);
        return selfEvent;
    }

    private static string PathOf(Ulid id)
    {
        return $"events/{FeedPaths.YearMonth(id)}/{id}.json";
    }

    private async Task RefoldAsync(CancellationToken cancellationToken)
    {
        State = SelfFold.Fold(_events, clock.GetUtcNow());
        string path = _layout.FriendsFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + ".new";
        await File.WriteAllBytesAsync(temporary, FriendsView.ToBytes(State), cancellationToken).ConfigureAwait(false);
        PatientFile.Move(temporary, path, overwrite: true);
        Folded?.Invoke(this, State);
    }
}
