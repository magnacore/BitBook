// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;

namespace BitBook.Core.Manifests;

/// <summary>A verified head (SPEC §8.2): a signed pointer to a chain's latest batch.</summary>
/// <param name="Feed">The feed ID.</param>
/// <param name="Owner">The feed owner.</param>
/// <param name="Signer">The chain.</param>
/// <param name="Seq">The latest batch's <c>seq</c>.</param>
/// <param name="BatchHash">The latest batch's hash.</param>
/// <param name="LastSnapshot">The latest snapshot batch's <c>seq</c>, if any.</param>
/// <param name="Audience">The current <c>audience.json</c> hash, if the chain has one.</param>
/// <param name="Time">The claimed time.</param>
/// <param name="StoredBytes">The canonical stored bytes.</param>
public sealed record Head(Key32 Feed, IdentityKey Owner, SigningKey Signer, long Seq, HashValue BatchHash, long? LastSnapshot, HashValue? Audience, DateTimeOffset Time, byte[] StoredBytes)
{
    /// <summary>Parses and verifies a head.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out Head? head, [NotNullWhen(false)] out string? error)
    {
        head = null;
        if (!StrictJson.TryParse(stored, out JsonValue? value, out error) || value is not JsonObject d || !SigningKey.TryParse(d.GetString("signer"), out SigningKey signer))
        {
            error ??= "missing or malformed signer";
            return false;
        }

        if (!SignedJson.TryVerify(stored, DomainTags.Head, signer.Key, out _, out error))
        {
            return false;
        }

        if (d.GetInt("format") != ProtocolConstants.FormatVersion || d.GetString("type") != "head" || !BatchParsing.TryHex32(d.GetString("feed"), out Key32 feed)
            || !IdentityKey.TryParse(d.GetString("owner"), out IdentityKey owner) || d.GetInt("seq") is not long seq || seq < 1
            || !HashValue.TryParse(d.GetString("batch"), out HashValue batch) || !Rfc3339.TryParse(d.GetString("time"), out DateTimeOffset time)
            || !d.TryGet("last_snapshot", out JsonValue? last) || last is not (JsonInt or JsonNull)
            || !d.TryGet("audience", out JsonValue? audience) || !(audience is JsonNull || (audience is JsonString a && HashValue.TryParse(a.Value, out _))))
        {
            error = "missing or malformed head fields";
            return false;
        }

        long? lastSnapshot = (last as JsonInt)?.Value;
        if (lastSnapshot is long ls && (ls < 1 || ls > seq))
        {
            error = "last_snapshot must be within the chain";
            return false;
        }

        head = new Head(feed, owner, signer, seq, batch, lastSnapshot, audience is JsonString s ? HashValue.Parse(s.Value) : null, time, stored.ToArray());
        return true;
    }

    /// <summary>Signs a head for a chain's latest batch.</summary>
    public static Head Create(Batch latest, long? lastSnapshot, HashValue? audience, DateTimeOffset time, Ed25519KeyPair signer)
    {
        ArgumentNullException.ThrowIfNull(latest);
        ArgumentNullException.ThrowIfNull(signer);
        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("head")),
            new("feed", new JsonString(latest.Feed.ToHex())),
            new("owner", new JsonString(latest.Owner.ToString())),
            new("signer", new JsonString(latest.Signer.ToString())),
            new("seq", new JsonInt(latest.Seq)),
            new("batch", new JsonString(latest.Hash.ToString())),
            new("last_snapshot", lastSnapshot is long l ? new JsonInt(l) : JsonNull.Instance),
            new("audience", audience is HashValue a ? new JsonString(a.ToString()) : JsonNull.Instance),
            new("time", new JsonString(Rfc3339.Format(time))),
        ]);
        byte[] stored = SignedJson.Sign(doc, DomainTags.Head, signer);
        return TryParse(stored, out Head? head, out string? error) ? head : throw new ArgumentException($"Invalid head: {error}.");
    }
}

/// <summary>A removal recorded in a snapshot manifest: a content path, or a state document up to a <c>seq</c>.</summary>
/// <param name="Path">The path.</param>
/// <param name="Seq">For state documents, the highest removed <c>seq</c>.</param>
public sealed record Removal(string Path, long? Seq = null);

/// <summary>A snapshot manifest (SPEC §8.1): the complete file set and every explicit removal.</summary>
/// <param name="Files">The files, sorted by path, each with its origin.</param>
/// <param name="Removed">The removals, sorted by path.</param>
/// <param name="StoredBytes">The canonical bytes (the manifest blob).</param>
public sealed record SnapshotManifest(IReadOnlyList<AddOp> Files, IReadOnlyList<Removal> Removed, byte[] StoredBytes)
{
    /// <summary>The manifest blob's hash (the snapshot batch's <c>manifest</c>).</summary>
    public HashValue Hash => Hashing.Blake3(StoredBytes);

    /// <summary>The reference a snapshot batch carries.</summary>
    public SnapshotRef Reference => new(Hash, StoredBytes.Length, Files.Count);

    /// <summary>Builds a manifest (sorting it) and its canonical bytes.</summary>
    /// <exception cref="ArgumentException">A file lacks an origin, a path appears twice, or the limits are exceeded.</exception>
    public static SnapshotManifest Create(IEnumerable<AddOp> files, IEnumerable<Removal> removed)
    {
        List<AddOp> sortedFiles = [.. files.OrderBy(f => f.Path, StringComparer.Ordinal)];
        List<Removal> sortedRemoved = [.. removed.OrderBy(r => r.Path, StringComparer.Ordinal)];
        JsonObject doc = new([
            new("files", new JsonArray(sortedFiles.Select(f => f.Origin is null ? throw new ArgumentException("Every manifest file needs an origin.") : f.ToJson()))),
            new("removed", new JsonArray(sortedRemoved.Select(r => r.Seq is long s
                ? (JsonValue)new JsonObject([new("path", new JsonString(r.Path)), new("seq", new JsonInt(s))])
                : new JsonString(r.Path)))),
        ]);
        byte[] stored = Jcs.SerializeUtf8(doc);
        return TryParse(stored, out SnapshotManifest? manifest, out string? error) ? manifest : throw new ArgumentException($"Invalid snapshot manifest: {error}.");
    }

    /// <summary>Parses a manifest strictly: canonical, sorted, no duplicates, no path in both lists, within limits.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out SnapshotManifest? manifest, [NotNullWhen(false)] out string? error)
    {
        manifest = null;
        if (stored.Length > Limits.SnapshotManifestBytes)
        {
            error = "snapshot manifest larger than 256 MiB";
            return false;
        }

        if (!SignedJson.TryParseCanonical(stored, out JsonValue? value, out error))
        {
            return false;
        }

        if (value is not JsonObject d || !d.TryGet("files", out JsonValue? fv) || fv is not JsonArray files || !d.TryGet("removed", out JsonValue? rv) || rv is not JsonArray removed)
        {
            error = "a manifest is { files, removed }";
            return false;
        }

        if (files.Items.Count + removed.Items.Count > Limits.SnapshotManifestEntries)
        {
            error = "more than 1,000,000 manifest entries";
            return false;
        }

        List<AddOp> fileOps = [];
        foreach (JsonValue item in files.Items)
        {
            if (!BatchParsing.TryParseOp(item, allowOrigin: true, out BatchOp? op, out error) || op is not AddOp add || add.Origin is null)
            {
                error ??= "every manifest file is an add op with an origin";
                return false;
            }

            fileOps.Add(add);
        }

        List<Removal> removals = [];
        foreach (JsonValue item in removed.Items)
        {
            switch (item)
            {
                case JsonString s:
                    removals.Add(new Removal(s.Value));
                    break;
                case JsonObject o when o.GetString("path") is string p && o.GetInt("seq") is long seq && seq >= 1:
                    removals.Add(new Removal(p, seq));
                    break;
                default:
                    error = "a removal is a path or { path, seq }";
                    return false;
            }
        }

        if (!StrictlySorted(fileOps.Select(f => f.Path)) || !StrictlySorted(removals.Select(r => r.Path)))
        {
            error = "files and removed must be sorted by path with no duplicates (SPEC §8.1)";
            return false;
        }

        if (fileOps.Select(f => f.Path).Intersect(removals.Select(r => r.Path), StringComparer.Ordinal).Any())
        {
            error = "a path appears in both files and removed (SPEC §8.1)";
            return false;
        }

        manifest = new SnapshotManifest(fileOps, removals, stored.ToArray());
        return true;
    }

    /// <summary>Checks every file's kind and every removal against the feed (SPEC §4.1, §8.1).</summary>
    public string? CheckFeed(FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        foreach (AddOp file in Files)
        {
            string? error = FeedPaths.CheckKind(file.Kind, file.Path, feed);
            if (error is not null)
            {
                return $"snapshot file {file.Path}: {error}";
            }
        }

        foreach (Removal removal in Removed)
        {
            string? error = BatchParsing.CheckRemoval(removal.Path, removal.Seq, feed);
            if (error is not null)
            {
                return $"snapshot removal: {error}";
            }
        }

        return null;
    }

    private static bool StrictlySorted(IEnumerable<string> paths)
    {
        string? previous = null;
        foreach (string p in paths)
        {
            if (previous is not null && string.CompareOrdinal(previous, p) >= 0)
            {
                return false;
            }

            previous = p;
        }

        return true;
    }
}
