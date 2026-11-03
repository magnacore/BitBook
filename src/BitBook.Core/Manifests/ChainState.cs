// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;

namespace BitBook.Core.Manifests;

/// <summary>What happened when a batch was offered to a chain.</summary>
public enum ChainOutcome
{
    /// <summary>The batch links into the chain and was added.</summary>
    Appended,

    /// <summary>The chain already holds this batch (the same payload, SPEC §2.4). Nothing changed.</summary>
    Duplicate,

    /// <summary>
    /// The chain holds a different payload at this <c>seq</c>, or a neighbouring batch that doesn't link to this one:
    /// the device forked its chain. Quarantine the batch and flag the device (SPEC §8.4).
    /// </summary>
    Fork,

    /// <summary>The batch's neighbours aren't held yet: fetch the missing batches first (nothing is wrong yet).</summary>
    Gap,

    /// <summary>The batch belongs to another feed, owner or signer. Reject it (SPEC §8.4).</summary>
    WrongChain,
}

/// <summary>The result of offering a batch or head to a chain, with a reason for the quarantine log.</summary>
/// <param name="Outcome">The outcome.</param>
/// <param name="Reason">Why, when it isn't <see cref="ChainOutcome.Appended"/>.</param>
public sealed record ChainResult(ChainOutcome Outcome, string? Reason = null)
{
    internal static ChainResult Appended { get; } = new(ChainOutcome.Appended);
}

/// <summary>What a head says about a chain the receiver holds.</summary>
public enum HeadOutcome
{
    /// <summary>The head points at a batch the chain holds (possibly older than the tip, which is harmless).</summary>
    Current,

    /// <summary>The head points at a batch the receiver doesn't hold yet: fetch up to it.</summary>
    Behind,

    /// <summary>The head points at a different batch than the one held at its <c>seq</c>: a fork (SPEC §8.4).</summary>
    Fork,

    /// <summary>The head belongs to another chain, or contradicts the held snapshots.</summary>
    Invalid,
}

/// <summary>
/// One chain of one feed, (feed, signer), as far as the receiver holds it (SPEC §8.1, §8.4). It checks that every
/// batch links to its neighbours by <c>prev</c> and detects forks. Batches may arrive in any order, and a chain may
/// start at a snapshot batch when earlier batches were pruned by the author (SPEC §8.4 step 2).
/// </summary>
/// <remarks>Not thread-safe: the daemon's single writer queue owns each instance.</remarks>
/// <param name="feed">The feed ID.</param>
/// <param name="owner">The feed owner.</param>
/// <param name="signer">The chain's device.</param>
public sealed class ChainState(Key32 feed, IdentityKey owner, SigningKey signer)
{
    private readonly SortedDictionary<long, Held> _held = [];

    /// <summary>The feed ID.</summary>
    public Key32 Feed { get; } = feed;

    /// <summary>The feed owner.</summary>
    public IdentityKey Owner { get; } = owner;

    /// <summary>The chain's device.</summary>
    public SigningKey Signer { get; } = signer;

    /// <summary>The highest held <c>seq</c>, or 0 if the chain is empty.</summary>
    public long Tip => _held.Count == 0 ? 0 : _held.Keys.Max();

    /// <summary>The lowest held <c>seq</c>, or 0 if the chain is empty.</summary>
    public long Base => _held.Count == 0 ? 0 : _held.Keys.Min();

    /// <summary>Whether every <c>seq</c> from <see cref="Base"/> to <see cref="Tip"/> is held.</summary>
    public bool IsContiguous => _held.Count == 0 || Tip - Base + 1 == _held.Count;

    /// <summary>The highest held snapshot batch's <c>seq</c>, if any.</summary>
    public long? LastSnapshot => _held.Where(h => h.Value.Batch.Snapshot is not null).Select(h => (long?)h.Key).LastOrDefault();

    /// <summary>The first-seen batch at a <c>seq</c>, if held.</summary>
    public Batch? At(long seq)
    {
        return _held.TryGetValue(seq, out Held? held) ? held.Batch : null;
    }

    /// <summary>
    /// Offers a verified batch. It's added when <c>seq</c> is 1, when it links to the held batch before or after it,
    /// or when it's a snapshot batch and the chain is empty or holds only batches below it (older ones pruned).
    /// </summary>
    public ChainResult Offer(Batch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.Feed != Feed || batch.Owner != Owner || batch.Signer != Signer)
        {
            return new ChainResult(ChainOutcome.WrongChain, "the batch belongs to another feed, owner or signer (SPEC §8.4)");
        }

        if (_held.TryGetValue(batch.Seq, out Held? existing))
        {
            if (existing.Batch.PayloadHash != batch.PayloadHash)
            {
                return new ChainResult(ChainOutcome.Fork, $"a different batch {batch.Seq} is already held (SPEC §8.4)");
            }

            // The same payload with other bytes (another valid signature) isn't a fork: keep the first seen, but
            // accept the next batch linking to either (SPEC §7.1).
            existing.Hashes.Add(batch.Hash);
            return new ChainResult(ChainOutcome.Duplicate, "already held");
        }

        _held.TryGetValue(batch.Seq - 1, out Held? before);
        _held.TryGetValue(batch.Seq + 1, out Held? after);
        if (before is not null && (batch.Prev is not HashValue prev || !before.Hashes.Contains(prev)))
        {
            return new ChainResult(ChainOutcome.Fork, $"prev doesn't match the held batch {batch.Seq - 1} (SPEC §8.1)");
        }

        if (after is not null && after.Batch.Prev != batch.Hash)
        {
            return new ChainResult(ChainOutcome.Fork, $"the held batch {batch.Seq + 1} doesn't link to this batch (SPEC §8.1)");
        }

        // A snapshot batch also starts (or restarts) the chain above everything held: the batches between were pruned by
        // the author, and the snapshot carries the feed's whole state (SPEC §8.1, §8.4 step 2).
        bool startsChain = batch.Seq == 1 || (batch.Snapshot is not null && (_held.Count == 0 || batch.Seq > Tip + 1));
        if (before is null && after is null && !startsChain)
        {
            return new ChainResult(ChainOutcome.Gap, $"batch {batch.Seq} doesn't link to any held batch yet");
        }

        _held[batch.Seq] = new Held(batch, [batch.Hash]);
        return ChainResult.Appended;
    }

    /// <summary>Checks a verified head against the chain (SPEC §8.2, §8.4).</summary>
    public HeadOutcome Check(Head head, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(head);
        reason = null;
        if (head.Feed != Feed || head.Owner != Owner || head.Signer != Signer)
        {
            reason = "the head belongs to another feed, owner or signer (SPEC §8.4)";
            return HeadOutcome.Invalid;
        }

        if (head.LastSnapshot is long snapshotSeq && _held.TryGetValue(snapshotSeq, out Held? snapshot) && snapshot.Batch.Snapshot is null)
        {
            reason = $"last_snapshot {snapshotSeq} isn't a snapshot batch";
            return HeadOutcome.Invalid;
        }

        if (_held.TryGetValue(head.Seq, out Held? held))
        {
            if (!held.Hashes.Contains(head.BatchHash))
            {
                reason = $"the head points at a different batch {head.Seq} than the one held (SPEC §8.4)";
                return HeadOutcome.Fork;
            }

            return HeadOutcome.Current;
        }

        return HeadOutcome.Behind;
    }

    private sealed record Held(Batch Batch, HashSet<HashValue> Hashes);
}
