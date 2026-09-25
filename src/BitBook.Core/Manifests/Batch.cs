// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;

namespace BitBook.Core.Manifests;

/// <summary>Where a file version first came from: a chain and batch, and the feed if it was copied (SPEC §3.2, §6.4, §8.1).</summary>
/// <param name="Signer">The chain (its signer).</param>
/// <param name="Seq">The batch <c>seq</c> in that chain.</param>
/// <param name="Feed">The feed ID of that chain, when it isn't this feed (a friend's outbox for copied comments).</param>
public sealed record Origin(SigningKey Signer, long Seq, Key32? Feed = null)
{
    internal JsonObject ToJson()
    {
        List<KeyValuePair<string, JsonValue>> m = [];
        if (Feed is Key32 f)
        {
            m.Add(new("feed", new JsonString(f.ToHex())));
        }

        m.Add(new("signer", new JsonString(Signer.ToString())));
        m.Add(new("seq", new JsonInt(Seq)));
        return new JsonObject(m);
    }

    internal static bool TryParse(JsonValue? value, [NotNullWhen(true)] out Origin? origin)
    {
        origin = null;
        if (value is not JsonObject o || !SigningKey.TryParse(o.GetString("signer"), out SigningKey signer) || o.GetInt("seq") is not long seq || seq < 1)
        {
            return false;
        }

        Key32? feed = null;
        if (o.TryGet("feed", out _))
        {
            if (!BatchParsing.TryHex32(o.GetString("feed"), out Key32 f))
            {
                return false;
            }

            feed = f;
        }

        origin = new Origin(signer, seq, feed);
        return true;
    }
}

/// <summary>One op of a batch (SPEC §8.1).</summary>
public abstract record BatchOp(string Path)
{
    internal abstract JsonObject ToJson();
}

/// <summary>An <c>add</c> op.</summary>
/// <param name="Path">The path.</param>
/// <param name="Hash">The blob hash.</param>
/// <param name="Size">The file size.</param>
/// <param name="Kind">The kind (must match the path, SPEC §4.1).</param>
/// <param name="PartSize">For hash sequences: the part size (the op then carries <c>blob: hashseq</c>).</param>
/// <param name="Origin">For records copied from a friend's outbox, and in snapshot manifests: where it came from.</param>
public sealed record AddOp(string Path, HashValue Hash, long Size, string Kind, long? PartSize = null, Origin? Origin = null) : BatchOp(Path)
{
    internal override JsonObject ToJson()
    {
        List<KeyValuePair<string, JsonValue>> m =
        [
            new("op", new JsonString("add")),
            new("path", new JsonString(Path)),
            new("hash", new JsonString(Hash.ToString())),
            new("size", new JsonInt(Size)),
            new("kind", new JsonString(Kind)),
        ];
        if (PartSize is long part)
        {
            m.Add(new("blob", new JsonString("hashseq")));
            m.Add(new("part_size", new JsonInt(part)));
        }

        if (Origin is not null)
        {
            m.Add(new("origin", Origin.ToJson()));
        }

        return new JsonObject(m);
    }
}

/// <summary>A <c>remove</c> op. <see cref="Seq"/> is set for state documents (removes versions ≤ it).</summary>
/// <param name="Path">The path.</param>
/// <param name="Seq">For state documents: the highest <c>seq</c> removed.</param>
public sealed record RemoveOp(string Path, long? Seq = null) : BatchOp(Path)
{
    internal override JsonObject ToJson()
    {
        List<KeyValuePair<string, JsonValue>> m = [new("op", new JsonString("remove")), new("path", new JsonString(Path))];
        if (Seq is long s)
        {
            m.Add(new("seq", new JsonInt(s)));
        }

        return new JsonObject(m);
    }
}

/// <summary>A snapshot batch's reference to its manifest (SPEC §8.1).</summary>
/// <param name="Manifest">The manifest blob's hash.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="Count">The number of <c>files</c> entries.</param>
public sealed record SnapshotRef(HashValue Manifest, long Size, long Count);

/// <summary>A verified batch (SPEC §8.1).</summary>
public sealed class Batch
{
    private Batch(Key32 feed, IdentityKey owner, SigningKey signer, long seq, HashValue? prev, DateTimeOffset time, SnapshotRef? snapshot, IReadOnlyList<BatchOp> ops, byte[] stored, byte[] payload)
    {
        Feed = feed;
        Owner = owner;
        Signer = signer;
        Seq = seq;
        Prev = prev;
        Time = time;
        Snapshot = snapshot;
        Ops = ops;
        StoredBytes = stored;
        Hash = Hashing.Blake3(stored);
        PayloadHash = Hashing.Blake3(payload);
    }

    /// <summary>The feed ID.</summary>
    public Key32 Feed { get; }

    /// <summary>The feed owner.</summary>
    public IdentityKey Owner { get; }

    /// <summary>The signing device (the chain).</summary>
    public SigningKey Signer { get; }

    /// <summary>The position in the chain, from 1.</summary>
    public long Seq { get; }

    /// <summary>The hash of the previous batch's bytes, or <see langword="null"/> for seq 1.</summary>
    public HashValue? Prev { get; }

    /// <summary>The time the signer claims.</summary>
    public DateTimeOffset Time { get; }

    /// <summary>The manifest reference, for snapshot batches.</summary>
    public SnapshotRef? Snapshot { get; }

    /// <summary>The ops, applied in order.</summary>
    public IReadOnlyList<BatchOp> Ops { get; }

    /// <summary>The canonical stored bytes (also the blob).</summary>
    public ReadOnlyMemory<byte> StoredBytes { get; }

    /// <summary>The BLAKE3 hash of the stored bytes: the next batch's <c>prev</c> and the head's <c>batch</c>.</summary>
    public HashValue Hash { get; }

    /// <summary>The BLAKE3 hash of the signed payload (SPEC §2.4): equal payloads are the same batch, even with other bytes.</summary>
    public HashValue PayloadHash { get; }

    /// <summary>Parses and verifies a batch: canonical storage, the signer's signature, structure and limits.</summary>
    public static bool TryParse(ReadOnlySpan<byte> stored, [NotNullWhen(true)] out Batch? batch, [NotNullWhen(false)] out string? error)
    {
        batch = null;
        if (stored.Length > Limits.BatchBytes)
        {
            error = $"batch larger than {Limits.BatchBytes} bytes (SPEC §16)";
            return false;
        }

        if (!StrictJson.TryParse(stored, out JsonValue? value, out error) || value is not JsonObject doc)
        {
            error ??= "not a JSON object";
            return false;
        }

        if (!SigningKey.TryParse(doc.GetString("signer"), out SigningKey signer))
        {
            error = "missing or malformed signer";
            return false;
        }

        if (!SignedJson.TryVerify(stored, DomainTags.Batch, signer.Key, out JsonObject? verified, out error))
        {
            return false;
        }

        return TryBuild(verified, signer, stored.ToArray(), out batch, out error);
    }

    /// <summary>Signs a new batch.</summary>
    /// <exception cref="ArgumentException">The content isn't a valid batch.</exception>
    public static Batch Create(Key32 feed, IdentityKey owner, Ed25519KeyPair signer, long seq, HashValue? prev, DateTimeOffset time, SnapshotRef? snapshot, IEnumerable<BatchOp> ops)
    {
        ArgumentNullException.ThrowIfNull(signer);
        ArgumentNullException.ThrowIfNull(ops);
        JsonObject doc = new([
            new("format", new JsonInt(ProtocolConstants.FormatVersion)),
            new("type", new JsonString("batch")),
            new("feed", new JsonString(feed.ToHex())),
            new("owner", new JsonString(owner.ToString())),
            new("signer", new JsonString(new SigningKey(signer.PublicKey).ToString())),
            new("seq", new JsonInt(seq)),
            new("prev", prev is HashValue p ? new JsonString(p.ToString()) : JsonNull.Instance),
            new("time", new JsonString(Rfc3339.Format(time))),
            new("snapshot", snapshot is null ? JsonNull.Instance : new JsonObject([
                new("manifest", new JsonString(snapshot.Manifest.ToString())),
                new("size", new JsonInt(snapshot.Size)),
                new("count", new JsonInt(snapshot.Count)),
            ])),
            new("ops", new JsonArray(ops.Select(o => o.ToJson()))),
        ]);
        byte[] stored = SignedJson.Sign(doc, DomainTags.Batch, signer);
        return TryParse(stored, out Batch? batch, out string? error) ? batch : throw new ArgumentException($"Invalid batch: {error}.");
    }

    /// <summary>
    /// The feed binding and op rules for the feed being synced (SPEC §8.4 step 1, §4.1): <c>feed</c> and
    /// <c>owner</c> must be this feed's, and every op's kind must match its path in this feed.
    /// </summary>
    public string? CheckFeed(IdentityKey owner, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (Owner != owner || Feed != feed.FeedId(owner))
        {
            return "the batch belongs to another feed or owner (SPEC §8.4)";
        }

        foreach (BatchOp op in Ops)
        {
            string? error = op switch
            {
                AddOp add => FeedPaths.CheckKind(add.Kind, add.Path, feed),
                RemoveOp remove => BatchParsing.CheckRemoval(remove.Path, remove.Seq, feed),
                _ => "unknown op",
            };
            if (error is not null)
            {
                return error;
            }
        }

        return null;
    }

    private static bool TryBuild(JsonObject d, SigningKey signer, byte[] stored, [NotNullWhen(true)] out Batch? batch, [NotNullWhen(false)] out string? error)
    {
        batch = null;
        error = null;
        if (d.GetInt("format") != ProtocolConstants.FormatVersion || d.GetString("type") != "batch"
            || !BatchParsing.TryHex32(d.GetString("feed"), out Key32 feed) || !IdentityKey.TryParse(d.GetString("owner"), out IdentityKey owner)
            || d.GetInt("seq") is not long seq || seq < 1 || !Rfc3339.TryParse(d.GetString("time"), out DateTimeOffset time)
            || !d.TryGet("prev", out JsonValue? prevValue) || !d.TryGet("snapshot", out JsonValue? snapValue)
            || !d.TryGet("ops", out JsonValue? opsValue) || opsValue is not JsonArray opsArray)
        {
            error = "missing or malformed batch fields";
            return false;
        }

        HashValue? prev = null;
        if (prevValue is JsonString ps && HashValue.TryParse(ps.Value, out HashValue p))
        {
            prev = p;
        }
        else if (prevValue is not JsonNull)
        {
            error = "prev must be a hash or null";
            return false;
        }

        if ((seq == 1) != (prev is null))
        {
            error = "prev is null exactly when seq is 1 (SPEC §8.1)";
            return false;
        }

        SnapshotRef? snapshot = null;
        if (snapValue is JsonObject s)
        {
            if (!HashValue.TryParse(s.GetString("manifest"), out HashValue manifest) || s.GetInt("size") is not long size || size < 0 || size > Limits.SnapshotManifestBytes
                || s.GetInt("count") is not long count || count < 0)
            {
                error = "malformed snapshot reference";
                return false;
            }

            snapshot = new SnapshotRef(manifest, size, count);
        }
        else if (snapValue is not JsonNull)
        {
            error = "snapshot must be an object or null";
            return false;
        }

        if (opsArray.Items.Count > Limits.OpsPerBatch)
        {
            error = $"more than {Limits.OpsPerBatch} ops (SPEC §16)";
            return false;
        }

        if (snapshot is not null && opsArray.Items.Count != 0)
        {
            error = "a snapshot batch has empty ops (SPEC §8.1)";
            return false;
        }

        List<BatchOp> ops = [];
        foreach (JsonValue item in opsArray.Items)
        {
            if (!BatchParsing.TryParseOp(item, allowOrigin: true, out BatchOp? op, out error))
            {
                return false;
            }

            ops.Add(op);
        }

        batch = new Batch(feed, owner, signer, seq, prev, time, snapshot, ops, stored, SignedJson.Payload(d));
        return true;
    }
}

/// <summary>Parsing shared by batches and snapshot manifests.</summary>
internal static class BatchParsing
{
    /// <summary>A removal carries <c>seq</c> exactly when its path is a state document or <c>profile.md</c> (SPEC §8.1).</summary>
    public static string? CheckRemoval(string path, long? seq, FeedName feed)
    {
        string? syntax = FeedPaths.CheckSyntax(path);
        if (syntax is not null)
        {
            return syntax;
        }

        bool replaceable = FeedPaths.IsReplaceable(path, feed);
        return replaceable == seq.HasValue ? null
            : replaceable ? $"removing the state document '{path}' needs a seq (SPEC §8.1)" : $"removing the content path '{path}' takes no seq (SPEC §8.1)";
    }

    public static bool TryHex32(string? text, out Key32 value)
    {
        value = default;
        if (text is not { Length: 64 } || !text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
        {
            return false;
        }

        value = new Key32(Convert.FromHexString(text));
        return true;
    }

    public static bool TryParseOp(JsonValue item, bool allowOrigin, [NotNullWhen(true)] out BatchOp? op, [NotNullWhen(false)] out string? error)
    {
        op = null;
        error = null;
        if (item is not JsonObject o || o.GetString("path") is not string path)
        {
            error = "an op needs a path";
            return false;
        }

        switch (o.GetString("op"))
        {
            case "add":
                if (!HashValue.TryParse(o.GetString("hash"), out HashValue hash) || o.GetInt("size") is not long size || size < 0 || o.GetString("kind") is not string kind)
                {
                    error = "an add op needs hash, size and kind";
                    return false;
                }

                long? partSize = null;
                if (o.TryGet("blob", out _) || o.TryGet("part_size", out _))
                {
                    if (o.GetString("blob") != "hashseq" || o.GetInt("part_size") != Limits.PartSizeBytes || size <= Limits.RawBlobMaxBytes)
                    {
                        error = "only files over 256 MiB carry blob: hashseq with part_size 33554432 (SPEC §6.8, §8.1)";
                        return false;
                    }

                    partSize = Limits.PartSizeBytes;
                }

                Origin? origin = null;
                if (o.TryGet("origin", out JsonValue? originValue))
                {
                    if (!allowOrigin || !Origin.TryParse(originValue, out origin))
                    {
                        error = "malformed origin";
                        return false;
                    }
                }

                op = new AddOp(path, hash, size, kind, partSize, origin);
                return true;
            case "remove":
                long? seq = o.GetInt("seq");
                if (o.TryGet("seq", out _) && seq is not (>= 1))
                {
                    error = "a remove op's seq is ≥ 1";
                    return false;
                }

                op = new RemoveOp(path, seq);
                return true;
            default:
                error = "op is add or remove";
                return false;
        }
    }
}
