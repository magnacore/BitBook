// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Globalization;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Keys;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Mirrors;
using BitBook.Core.State;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Friends;
using BitBook.Daemon.Publishing;

namespace BitBook.Daemon.Encryption;

/// <summary>
/// Mirror feeds (SPEC §12.4, TODO 5.1c): what the owner's <c>storage</c> devices hold. While the owner has a storage
/// device, the primary keeps, for each audience feed's current epoch, <c>mirror-&lt;feed&gt;-&lt;epoch&gt;</c>: every file of
/// the feed (records, media, state documents, batches and heads; never <c>keys/</c>) encrypted once with its blob key
/// (<c>c/&lt;hex&gt;</c>), an encrypted index of them (<c>index/&lt;seq&gt;</c>), the endpoints that may fetch it
/// (<c>readers.json</c>) and a copy of the owner's <c>devices.json</c>. A file already in an earlier epoch's mirror isn't
/// mirrored again: removed members had it anyway (§12.1). What the feed has deleted leaves its mirrors too, in every
/// epoch, and what it has replaced leaves the current one (<see cref="MirrorContent"/>, TODO 5.32). Without a storage device nothing is mirrored, so no disk is spent on it.
/// Work runs in the background, one pass at a time, whenever something asks.
/// </summary>
/// <param name="options">The folder.</param>
/// <param name="writer">The single writer.</param>
/// <param name="epochKeys">Epoch keys.</param>
/// <param name="contacts">Members' device lists.</param>
/// <param name="own">The own device list.</param>
/// <param name="logger">The log.</param>
/// <param name="takeover">What an earlier primary mirrored already (TODO 5.41).</param>
public sealed partial class Mirrors(
    DaemonOptions options, FeedWriter writer, EpochKeys epochKeys, ContactStore contacts, OwnDevices own, ILogger<Mirrors> logger, MirrorTakeover? takeover = null) : IDisposable
{
    /// <summary>The most ciphertext files one mirror batch adds.</summary>
    public const int FilesPerBatch = 64;

    /// <summary>The most files one mirror batch removes: about 200 KB of a batch's 1 MiB (SPEC §16).</summary>
    private const int RemovalsPerBatch = 2000;

    /// <summary>The largest file tried as a replaced head (a head is a few hundred bytes).</summary>
    private const long MaxHeadBytes = 4096;

    /// <summary>
    /// How far this device's first index in a mirror another primary wrote skips ahead: the other one may still write an
    /// index until it hears that it isn't the primary any more, and two indexes of the same number would both be lost (SPEC §8.3).
    /// </summary>
    private const long TakeoverGap = 1_000_000;

    /// <summary>What a mirror's ciphertexts and indexes are in.</summary>
    private static readonly string[] MirrorFolders = ["c", "index"];

    private readonly SemaphoreSlim _pass = new(1, 1);
    private readonly Lock _gate = new();
    private (IdentityKey Identity, Ed25519KeyPair Signer, CancellationTokenSource Stop, Task Worker)? _running;
    private TaskCompletionSource _wanted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _subscribed;

    /// <summary>A pass finished (tests wait for it).</summary>
    public event EventHandler<IReadOnlyList<string>>? Mirrored;

    /// <summary>Whether <paramref name="devices"/> include a storage device to mirror for.</summary>
    public static bool HasStorage(DeviceList devices) => devices?.Devices.Any(d => !d.IsRevoked && d.Role == DeviceRole.Storage) == true;

    /// <summary>The mirror feed of <paramref name="feed"/> at <paramref name="epoch"/>.</summary>
    public static FeedName MirrorOf(FeedName feed, long epoch) =>
        FeedName.TryParse($"mirror-{feed?.Name}-{epoch.ToString(CultureInfo.InvariantCulture)}", out FeedName? mirror) ? mirror : throw new ArgumentException("Only audience feeds are mirrored.", nameof(feed));

    /// <summary>Starts with an unlocked device: a first pass, then one after every change asked for.</summary>
    public void Start(DeviceSecrets secrets, IdentityKey identity)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        lock (_gate)
        {
            if (!_subscribed)
            {
                _subscribed = true;
                writer.Subscribe((published, _) =>
                {
                    if (published.Feed.Kind is FeedKind.Main or FeedKind.Audience)
                    {
                        Request();
                    }

                    return Task.CompletedTask;
                });
                own.Changed += (_, _) => Request();
                if (takeover is not null)
                {
                    takeover.Arrived += (_, _) => Request();
                }
            }

            takeover?.Start();
            CancellationTokenSource stop = new();
            Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(secrets.SigningSeed);
            _running = (identity, signer, stop, Task.Run(() => WorkAsync(identity, signer, stop.Token), CancellationToken.None));
        }

        Request();
    }

    /// <summary>Stops after the pass in progress, if any.</summary>
    public async Task StopAsync()
    {
        (IdentityKey Identity, Ed25519KeyPair Signer, CancellationTokenSource Stop, Task Worker)? running;
        lock (_gate)
        {
            running = _running;
            _running = null;
        }

        if (running is { } r)
        {
            await r.Stop.CancelAsync().ConfigureAwait(false);
            Request();
            await r.Worker.ConfigureAwait(false);
            r.Stop.Dispose();
            r.Signer.Dispose();
        }
    }

    /// <summary>Asks for a pass (coalesced: several asks before it starts make one).</summary>
    public void Request()
    {
        lock (_gate)
        {
            _wanted.TrySetResult();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _running?.Stop.Cancel();
        _running?.Signer.Dispose();
        _pass.Dispose();
    }

    /// <summary>
    /// One pass over every open audience feed, if this device is the primary and the owner has a storage device.
    /// Returns the mirror feeds written to.
    /// </summary>
    public async Task<IReadOnlyList<string>> MaintainAllAsync(IdentityKey identity, Ed25519KeyPair signer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(signer);
        DeviceList devices = own.Current;
        if (!HasStorage(devices) || !StateRules.IsCurrentPrimary(new SigningKey(signer.PublicKey), devices))
        {
            return [];
        }

        await _pass.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            FolderLayout layout = new(options.Folder, identity);
            List<string> written = [];
            foreach (FeedName feed in FolderFeeds.Own(layout).Where(f => f.Kind is FeedKind.Main or FeedKind.Audience))
            {
                if (await MaintainAsync(layout, identity, devices, feed, signer, cancellationToken).ConfigureAwait(false) is string mirror)
                {
                    written.Add(mirror);
                }
            }

            return written;
        }
        finally
        {
            _pass.Release();
        }
    }

    /// <summary>Brings one feed's current-epoch mirror up to date; the mirror's name if anything was written.</summary>
    internal async Task<string?> MaintainAsync(FolderLayout layout, IdentityKey owner, DeviceList devices, FeedName feed, Ed25519KeyPair signer, CancellationToken cancellationToken)
    {
        string audiencePath = layout.FileInFeed(owner, feed, "audience.json");
        if (!File.Exists(audiencePath) || !AudienceDocument.TryParse(await File.ReadAllBytesAsync(audiencePath, cancellationToken).ConfigureAwait(false), out AudienceDocument? audience, out _)
            || audience.Epoch < 1 || !epochKeys.TryGet(layout, owner, feed, audience.Epoch, out Key32 epochKey))
        {
            return null;
        }

        // A device that just became the primary starts an epoch of its own first: the one before is its predecessor's.
        if (audience.State.Signer != new SigningKey(signer.PublicKey))
        {
            return null;
        }

        FeedName mirror = MirrorOf(feed, audience.Epoch);
        MirrorIndex? current = LatestIndex(layout, owner, feed, audience.Epoch, epochKey);
        HashSet<HashValue> mirrored = [.. current?.Entries.Select(e => e.Plain) ?? []];
        List<(MirrorIndex Index, Key32 Key)> before = [];
        for (long earlier = 1; earlier < audience.Epoch; earlier++)
        {
            if (!epochKeys.TryGet(layout, owner, feed, earlier, out Key32 earlierKey))
            {
                continue;
            }

            if (LatestIndex(layout, owner, feed, earlier, earlierKey) is { } old)
            {
                mirrored.UnionWith(old.Entries.Select(e => e.Plain));
                before.Add((old, earlierKey));
            }
            else if (current is null && takeover?.Awaits(MirrorOf(feed, earlier)) == true)
            {
                // Another device may have mirrored most of this feed: first its list, from a storage device (TODO 5.41).
                return null;
            }
        }

        List<FileWrite> state = [];
        string devicesPath = layout.FileInFeed(owner, FeedName.Main, "devices.json");
        byte[] devicesBytes = await File.ReadAllBytesAsync(devicesPath, cancellationToken).ConfigureAwait(false);
        string mirroredDevices = layout.FileInFeed(owner, mirror, "devices.json");
        if (!File.Exists(mirroredDevices) || !(await File.ReadAllBytesAsync(mirroredDevices, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(devicesBytes))
        {
            state.Add(new FileWrite("devices.json", "state", devicesBytes));
        }

        IReadOnlyList<EndpointKey> readers = Readers(devices, audience.Members);
        string readersPath = layout.FileInFeed(owner, mirror, "readers.json");
        ReadersDocument? heldReaders = File.Exists(readersPath) && ReadersDocument.TryParse(await File.ReadAllBytesAsync(readersPath, cancellationToken).ConfigureAwait(false), out ReadersDocument? r, out _) ? r : null;
        if (heldReaders is null || !heldReaders.Endpoints.SequenceEqual(readers))
        {
            state.Add(new FileWrite("readers.json", "state", ReadersDocument.Create(mirror.Name, (heldReaders?.State.Seq ?? 0) + 1, readers, signer).State.StoredBytes));
        }

        // Every file of the feed not mirrored yet, each encrypted once under its own blob key.
        List<(MirrorEntry Entry, StagedFile Staged)> added = [];
        MirrorContent content;
        try
        {
            // One consistent snapshot of the feed: no publish may land while its files are read, or the mirror could hold a
            // new head with an old version of a replaced file (gone from disk, so never mirrored). The writer's version is
            // odd while it writes; if it moved, the pass starts again (FeedIndexer reads own feeds the same way).
            for (int attempt = 1; ; attempt++)
            {
                long version = writer.Version;
                while (version % 2 != 0)
                {
                    await Task.Delay(20, cancellationToken).ConfigureAwait(false);
                    version = writer.Version;
                }

                content = MirrorContent.Read(layout, feed);
                foreach ((HashValue plain, string path) in content.Files.Where(f => !mirrored.Contains(f.Key)).OrderBy(f => f.Value, StringComparer.Ordinal))
                {
                    // Keyed by the hash the feed's batch records, which a reader asks for: BLAKE3, or the hash sequence's past
                    // 256 MiB. A file changed by hand since isn't that file: the watcher settles it, and asks for another pass.
                    if ((await BlobHasher.HashFileAsync(path, cancellationToken).ConfigureAwait(false)).Hash != plain)
                    {
                        continue;
                    }

                    string temporary = writer.NewTemporaryPath();
                    long size;
                    await using (FileStream input = File.OpenRead(path))
                    await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write))
                    {
                        size = input.Length;
                        EncryptedBlob.Encrypt(input, output, EncryptedBlob.BlobKey(epochKey, plain), audience.Epoch);
                    }

                    BlobHashes hashes = await BlobHasher.HashFileAsync(temporary, cancellationToken).ConfigureAwait(false);

                    // The hash the batch records names the ciphertext: its BLAKE3, or its hash sequence's past 256 MiB (SPEC §6.8).
                    added.Add((new MirrorEntry(plain, hashes.Hash, size), new StagedFile(MirrorIndex.CipherPath(hashes.Hash), "cipher", temporary, hashes)));
                }

                if (writer.Version == version)
                {
                    break;
                }

                foreach ((_, StagedFile abandoned) in added)
                {
                    PatientFile.Delete(abandoned.Source);
                }

                added.Clear();
                if (attempt >= 5)
                {
                    // The feed keeps changing: the next pass (asked for by those publishes) catches it still.
                    Request();
                    return null;
                }
            }

            foreach ((MirrorIndex old, Key32 oldKey) in before)
            {
                await WriteAsync(layout, owner, feed, old.Epoch, false, oldKey, old, content, [], [], signer, cancellationToken).ConfigureAwait(false);
            }

            if (!await WriteAsync(layout, owner, feed, audience.Epoch, true, epochKey, current, content, state, added, signer, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            LogMirrored(logger, mirror.Name, added.Count);
            return mirror.Name;
        }
        finally
        {
            foreach ((_, StagedFile file) in added.Where(a => File.Exists(a.Staged.Source)))
            {
                PatientFile.Delete(file.Source);
            }
        }
    }

    /// <summary>
    /// Brings one epoch's mirror up to date: new ciphertexts in batches, then a new index without what has left (<see cref="HasLeft"/>),
    /// with the removal of everything the new index doesn't name (those ciphertexts, and the indexes before it). A reader
    /// that was using an earlier index finds a file gone at worst, and reads the new one in its next round. Whether anything
    /// was written.
    /// </summary>
    private async Task<bool> WriteAsync(
        FolderLayout layout, IdentityKey owner, FeedName feed, long epoch, bool current, Key32 epochKey, MirrorIndex? held, MirrorContent content,
        List<FileWrite> state, List<(MirrorEntry Entry, StagedFile Staged)> added, Ed25519KeyPair signer, CancellationToken cancellationToken)
    {
        FeedName mirror = MirrorOf(feed, epoch);
        string directory = layout.FeedDirectory(owner, mirror);
        List<MirrorEntry> left = [.. (held?.Entries ?? []).Where(e => !HasLeft(e, content, directory, current, epochKey, feed.FeedId(owner)))];
        MirrorIndex? index = added.Count > 0 || left.Count < (held?.Entries.Count ?? 0)
            ? MirrorIndex.Create(feed.FeedId(owner), epoch, NextSeq(held, owner, mirror, directory, signer), [.. left, .. added.Select(a => a.Entry)])
            : held;

        // Only what an index that opened doesn't name: without one, nothing says what these files are. What left the index
        // goes whether its copy is here or not: a predecessor's copies may still be on their way (TODO 5.41).
        List<string> removals = held is null || index is null ? [] : [.. Unnamed(directory, index)
            .Union(held.Entries.Except(left).Select(e => MirrorIndex.CipherPath(e.Cipher)), StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        List<StagedFile> staged = [.. added.Select(a => a.Staged).DistinctBy(s => s.Path)];
        if (state.Count == 0 && staged.Count == 0 && removals.Count == 0)
        {
            return false;
        }

        // The new index goes with the last ciphertexts, and the removals with it and after it.
        int indexed = Math.Max(0, (staged.Count - 1) / FilesPerBatch);
        int last = indexed + Math.Max(0, (removals.Count - 1) / RemovalsPerBatch);
        for (int batch = 0; batch <= last; batch++)
        {
            List<FileWrite> files = batch == 0 ? [.. state] : [];
            if (batch == indexed && index is not null && index != held)
            {
                files.Add(new FileWrite(index.Path, "cipher", index.Encrypt(epochKey)));
            }

            await writer.PublishAsync(
                owner, mirror, signer, files, cancellationToken,
                [.. staged.Skip(batch * FilesPerBatch).Take(FilesPerBatch)],
                batch < indexed ? [] : [.. removals.Skip((batch - indexed) * RemovalsPerBatch).Take(RemovalsPerBatch)]).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>The number of the index after <paramref name="held"/>, well past it if another device wrote that one (<see cref="TakeoverGap"/>).</summary>
    private static long NextSeq(MirrorIndex? held, IdentityKey owner, FeedName mirror, string directory, Ed25519KeyPair signer)
    {
        return held is null ? 1
            : FeedChains.Merge(owner, mirror, FeedChains.ReadHeld(directory)).Files.TryGetValue(held.Path, out MergedFile? file) && file.Origin.Signer != new SigningKey(signer.PublicKey) ? held.Seq + TakeoverGap
            : held.Seq + 1;
    }

    /// <summary>
    /// Whether an entry's file may leave its mirror: a deleted file leaves every epoch's, a replaced version only the
    /// <paramref name="current"/> one's, because an earlier epoch's mirror never gets the newer version and can't be read
    /// without its own last head. (Heads aren't in any batch, so the small unknown ones are opened to see.)
    /// </summary>
    private static bool HasLeft(MirrorEntry entry, MirrorContent content, string mirrorDirectory, bool current, Key32 epochKey, Key32 feedId)
    {
        if (content.Deleted.Contains(entry.Plain) || !current)
        {
            return content.Deleted.Contains(entry.Plain);
        }

        if (content.Superseded.Contains(entry.Plain))
        {
            return true;
        }

        string path = Path.Combine(mirrorDirectory, MirrorIndex.CipherPath(entry.Cipher).Replace('/', Path.DirectorySeparatorChar));
        return !content.Files.ContainsKey(entry.Plain) && entry.Size <= MaxHeadBytes && File.Exists(path)
            && EncryptedBlob.TryDecrypt(File.ReadAllBytes(path), EncryptedBlob.BlobKey(epochKey, entry.Plain), entry.Plain, out byte[]? plain, out _, out _)
            && Head.TryParse(plain, out Head? head, out _) && head.Feed == feedId && content.Replaced(head);
    }

    /// <summary>The ciphertexts and indexes in a mirror's folder that <paramref name="index"/> doesn't name, as feed paths.</summary>
    private static List<string> Unnamed(string mirrorDirectory, MirrorIndex index)
    {
        HashSet<string> named = [index.Path, .. index.Entries.Select(e => MirrorIndex.CipherPath(e.Cipher))];
        return [.. MirrorFolders
            .Where(kind => Directory.Exists(Path.Combine(mirrorDirectory, kind)))
            .SelectMany(kind => Directory.EnumerateFiles(Path.Combine(mirrorDirectory, kind)).Select(f => $"{kind}/{Path.GetFileName(f)}"))
            .Where(p => !named.Contains(p))
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Who may fetch a mirror (SPEC §12.4 <c>readers.json</c>): the non-revoked <c>full</c> and <c>node</c> devices of the
    /// audience's members and of the owner, sorted. Storage devices hold mirrors; they don't read them.
    /// </summary>
    internal IReadOnlyList<EndpointKey> Readers(DeviceList devices, IEnumerable<IdentityKey> members)
    {
        IEnumerable<DeviceEntry> all = devices.Devices;
        foreach (IdentityKey member in members)
        {
            if (contacts.Get(member) is { } contact)
            {
                all = all.Concat(contact.Devices.Devices);
            }
        }

        return [.. all.Where(d => !d.IsRevoked && d.Role is DeviceRole.Full or DeviceRole.Node).Select(d => d.Endpoint).Distinct().OrderBy(e => e.ToString(), StringComparer.Ordinal)];
    }

    /// <summary>The newest index of a feed's mirror at <paramref name="epoch"/>, if it's held and opens.</summary>
    internal static MirrorIndex? LatestIndex(FolderLayout layout, IdentityKey owner, FeedName feed, long epoch, Key32 epochKey)
    {
        string directory = Path.Combine(layout.FeedDirectory(owner, MirrorOf(feed, epoch)), "index");
        if (!Directory.Exists(directory))
        {
            return null;
        }

        string? newest = Directory.EnumerateFiles(directory)
            .Select(Path.GetFileName)
            .Where(n => long.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out _))
            .MaxBy(n => long.Parse(n!, CultureInfo.InvariantCulture));
        return newest is not null && MirrorIndex.TryDecrypt(File.ReadAllBytes(Path.Combine(directory, newest)), epochKey, out MirrorIndex? index, out _) ? index : null;
    }

    private async Task WorkAsync(IdentityKey identity, Ed25519KeyPair signer, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            Task wanted;
            lock (_gate)
            {
                wanted = _wanted.Task;
            }

            await wanted.ConfigureAwait(false);
            lock (_gate)
            {
                _wanted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            // After a failure the next change asks again; nothing half-written stays (the writer's batches are whole).
            await LongRunning.TryAsync("mirrors", async () =>
            {
                IReadOnlyList<string> written = await MaintainAllAsync(identity, signer, cancellationToken).ConfigureAwait(false);
                Mirrored?.Invoke(this, written);
            }, logger, cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Mirrored {Count} files into {Mirror}.")]
    private static partial void LogMirrored(ILogger logger, string mirror, int count);
}
