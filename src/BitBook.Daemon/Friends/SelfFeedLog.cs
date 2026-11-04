// SPDX-License-Identifier: GPL-3.0-or-later
using System.Security.Cryptography;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.SelfFeed;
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
                _events.Add(selfEvent);
            }
        }

        await RefoldAsync(cancellationToken).ConfigureAwait(false);
        return problems;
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

        await writer.PublishAsync(owner, FeedName.Self, signer, [new FileWrite(PathOf(id), "event", bytes)], cancellationToken).ConfigureAwait(false);
        _events.Add(selfEvent);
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
        File.Move(temporary, path, overwrite: true);
        Folded?.Invoke(this, State);
    }
}
