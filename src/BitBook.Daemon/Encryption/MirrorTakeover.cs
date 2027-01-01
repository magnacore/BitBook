// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using BitBook.Core;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;
using BitBook.Core.Mirrors;
using BitBook.Core.State;
using BitBook.Daemon.Devices;
using BitBook.Daemon.Sync;
using BitBook.Net;

namespace BitBook.Daemon.Encryption;

/// <summary>
/// Lets a new primary go on from the mirrors its predecessor left (SPEC §12.4, TODO 5.41), instead of encrypting every post
/// and photo again beside them. Own devices don't sync mirrors with each other, but a storage device holds them: it's asked
/// for the earlier epochs' (those whose key this device holds), first for their lists of what's mirrored, and
/// <see cref="Mirrors"/> waits with a new epoch's first pass until they're here; then, in the background and as far as the
/// disk allows, for the encrypted copies, so that this device can serve another storage device as its predecessor did.
/// </summary>
/// <remarks>
/// Everything is checked like any feed: a storage device can hold something back, which costs an upload, but can't make
/// anything up.
/// </remarks>
/// <param name="options">The folder.</param>
/// <param name="own">The own device list.</param>
/// <param name="epochKeys">Epoch keys.</param>
/// <param name="sync">The sync engine.</param>
/// <param name="logger">The log.</param>
/// <param name="disk">The free space on the folder's disk.</param>
public sealed partial class MirrorTakeover(DaemonOptions options, OwnDevices own, EpochKeys epochKeys, FeedSync sync, ILogger<MirrorTakeover> logger, Media.IDiskSpace? disk = null) : IDisposable
{
    /// <summary>The most mirrors asked for in one question, which also asks for <c>main</c> (SPEC §16: 1024 feeds).</summary>
    private const int MirrorsPerQuery = Limits.FeedsPerOwner - 1;

    /// <summary>How often a list that a storage device names but doesn't deliver is asked for, before going on without it.</summary>
    private const int Tries = 3;

    /// <summary>The lists only, whatever room there is: they say what needn't be encrypted again.</summary>
    private static readonly MediaPolicy ListsOnly = new(0, 0, _ => false) { TakesCopy = _ => false };

    private readonly SemaphoreSlim _lists = new(1, 1);

    /// <summary>The mirrors whose list is here, or that no storage device has, as far as they said in this run.</summary>
    private readonly ConcurrentDictionary<string, bool> _settled = new(StringComparer.Ordinal);

    /// <summary>The mirrors found complete here in this run.</summary>
    private readonly ConcurrentDictionary<string, bool> _whole = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _failed = new(StringComparer.Ordinal);
    private int _awaited;

    /// <summary>Something <see cref="Mirrors"/> waited for, or can tidy up, is here.</summary>
    public event EventHandler? Arrived;

    /// <summary>Whether <see cref="Mirrors"/> waits for a storage device's answer.</summary>
    public bool IsAwaited => Volatile.Read(ref _awaited) != 0;

    /// <inheritdoc />
    public void Dispose()
    {
        _lists.Dispose();
    }

    /// <summary>Forgets what was said in an earlier run.</summary>
    public void Start()
    {
        _settled.Clear();
        _whole.Clear();
        _failed.Clear();
        Volatile.Write(ref _awaited, 0);
    }

    /// <summary>
    /// Whether a new epoch's first pass has to wait because nobody said yet what <paramref name="mirror"/>, an earlier
    /// epoch's, holds. Nothing is lost by waiting: until a storage device answers, nobody would fetch the copies.
    /// </summary>
    public bool Awaits(FeedName mirror)
    {
        ArgumentNullException.ThrowIfNull(mirror);
        if (_settled.ContainsKey(mirror.Name))
        {
            return false;
        }

        Volatile.Write(ref _awaited, 1);
        return true;
    }

    /// <summary>
    /// The earlier epochs' mirrors that aren't complete here, if this device is the primary and has a storage device: newest
    /// epochs first, and only those whose key this device holds (it couldn't read the others' lists).
    /// </summary>
    public IReadOnlyList<FeedName> Wanted(FolderLayout layout, EndpointKey here)
    {
        ArgumentNullException.ThrowIfNull(layout);
        DeviceList devices = own.Current;
        if (!Mirrors.HasStorage(devices) || devices.FindByEndpoint(here) is not { } me || !StateRules.IsCurrentPrimary(me.Signing, devices))
        {
            return [];
        }

        List<(long Epoch, FeedName Mirror)> wanted = [];
        foreach (FeedName feed in FolderFeeds.Own(layout).Where(f => f.Kind is FeedKind.Main or FeedKind.Audience))
        {
            string path = layout.FileInFeed(layout.Owner, feed, "audience.json");
            if (!File.Exists(path) || !AudienceDocument.TryParse(File.ReadAllBytes(path), out AudienceDocument? audience, out _))
            {
                continue;
            }

            for (long epoch = audience.Epoch - 1; epoch >= 1; epoch--)
            {
                FeedName mirror = Mirrors.MirrorOf(feed, epoch);
                if (_whole.ContainsKey(mirror.Name) || !epochKeys.TryGet(layout, layout.Owner, feed, epoch, out Key32 key))
                {
                    continue;
                }

                if (Mirrors.LatestIndex(layout, layout.Owner, feed, epoch, key) is { } index && IsWhole(layout, mirror, index))
                {
                    _whole[mirror.Name] = true;
                    continue;
                }

                wanted.Add((epoch, mirror));
            }
        }

        return [.. wanted.OrderByDescending(w => w.Epoch).Take(MirrorsPerQuery).Select(w => w.Mirror)];
    }

    /// <summary>
    /// Takes the lists a storage device answered with: each mirror's batches, documents and newest index, not its copies.
    /// </summary>
    /// <param name="network">The network.</param>
    /// <param name="layout">The folder.</param>
    /// <param name="wanted">What <see cref="Wanted"/> said.</param>
    /// <param name="answered">The mirrors in the answer.</param>
    /// <param name="storage">The storage device.</param>
    /// <param name="cancellationToken">Cancels it.</param>
    public async Task TakeListsAsync(INetworkTransport network, FolderLayout layout, IReadOnlyList<FeedName> wanted, IEnumerable<FeedHeads> answered, EndpointKey storage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(answered);
        HashSet<string> names = [.. wanted.Select(w => w.Name)];
        DeviceList devices = own.Current;
        SigningKey? me = devices.FindByEndpoint(network.LocalEndpoint)?.Signing;
        await _lists.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (FeedHeads mirror in answered.Where(f => f.Name.Kind == FeedKind.Mirror && names.Contains(f.Name.Name)))
            {
                // This device's own chain is never taken from anyone (SPEC §3.7).
                List<Head> heads = [.. mirror.Heads.Where(h => h.Signer != me)];
                if (heads.Count > 0)
                {
                    SyncResult result = await sync.SyncAsync(network, layout.Owner, layout.Owner, mirror.Name, devices, heads, ListsOnly, cancellationToken, [storage]).ConfigureAwait(false);
                    if (result.NewBatches > 0)
                    {
                        LogTaken(logger, mirror.Name.Name, result.NewBatches);
                    }
                }
            }
        }
        finally
        {
            _lists.Release();
        }
    }

    /// <summary>
    /// After every storage device was asked and at least one answered: what nobody has needn't be waited for, and neither
    /// is a list that was named several times but never came.
    /// </summary>
    /// <param name="layout">The folder.</param>
    /// <param name="wanted">What was asked for.</param>
    /// <param name="named">The mirrors some storage device said it has.</param>
    public void Answered(FolderLayout layout, IReadOnlyList<FeedName> wanted, IReadOnlySet<string> named)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(wanted);
        ArgumentNullException.ThrowIfNull(named);
        foreach (FeedName mirror in wanted)
        {
            string indexes = Path.Combine(layout.FeedDirectory(layout.Owner, mirror), "index");
            if (!named.Contains(mirror.Name) || (Directory.Exists(indexes) && Directory.EnumerateFiles(indexes).Any())
                || _failed.AddOrUpdate(mirror.Name, 1, (_, tries) => tries + 1) >= Tries)
            {
                _settled[mirror.Name] = true;
            }
        }

        if (Interlocked.Exchange(ref _awaited, 0) != 0)
        {
            Arrived?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Fetches the encrypted copies still missing of the mirrors whose lists are here, leaving the disk's last
    /// <see cref="MediaPolicy.ReserveBytes"/>. It may take hours; what doesn't come now comes in a later round.
    /// </summary>
    /// <param name="network">The network.</param>
    /// <param name="layout">The folder.</param>
    /// <param name="storage">The storage devices that answered.</param>
    /// <param name="cancellationToken">Cancels it.</param>
    public async Task TakeCopiesAsync(INetworkTransport network, FolderLayout layout, IReadOnlyList<EndpointKey> storage, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(layout);
        SpaceBudget budget = new(long.MaxValue, 0, disk is null ? null : () => disk.FreeBytes(options.Folder));
        MediaPolicy copies = new(0, 0, _ => false) { TakesCopy = budget.TryTake };
        int files = 0;
        foreach (FeedName mirror in Wanted(layout, network.LocalEndpoint).Where(m => Directory.Exists(layout.FeedDirectory(layout.Owner, m))))
        {
            files += (await sync.SyncAsync(network, layout.Owner, layout.Owner, mirror, own.Current, [], copies, cancellationToken, storage).ConfigureAwait(false)).Files;
        }

        if (budget.Refused > 0)
        {
            LogFull(logger, budget.Refused);
        }

        if (files > 0)
        {
            Arrived?.Invoke(this, EventArgs.Empty);
        }
    }

    private static bool IsWhole(FolderLayout layout, FeedName mirror, MirrorIndex index)
    {
        string copies = Path.Combine(layout.FeedDirectory(layout.Owner, mirror), "c");
        HashSet<string> here = Directory.Exists(copies) ? [.. Directory.EnumerateFiles(copies).Select(f => $"c/{Path.GetFileName(f)}")] : [];
        return index.Entries.All(e => here.Contains(MirrorIndex.CipherPath(e.Cipher)));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Going on from {Mirror}, which this device's predecessor wrote ({Batches} batches).")]
    private static partial void LogTaken(ILogger logger, string mirror, int batches);

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Count} encrypted copies from before this device was the primary don't fit on the disk: they stay on the storage device.")]
    private static partial void LogFull(ILogger logger, int count);
}
