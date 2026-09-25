// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;

namespace BitBook.Core.Tests.Manifests;

/// <summary>
/// Property tests on chains (TODO 1.13): random chains arriving in any order, pruned chains starting at a snapshot,
/// injected forks and garbage. After every offer, every held batch links to its held neighbours.
/// </summary>
public sealed class ChainPropertyTests
{
    private static readonly JsonElement Users = TestVectors.Json("keys.json").GetProperty("users");
    private static readonly IdentityKey Alice = IdentityKey.Parse(Users[0].GetProperty("identity").Str("bech32m"));
    private static readonly Key32 MainId = FeedName.Main.FeedId(Alice);
    private static readonly DateTimeOffset Time = Rfc3339.Parse("2026-09-25T12:00:00Z");

    [Fact]
    public void ChainsLinkCompletelyWhateverTheArrivalOrder()
    {
        Random random = new(1313);
        using Ed25519KeyPair key = Signing(0);
        for (int round = 0; round < 150; round++)
        {
            List<Batch> chain = RandomChain(key, random.Next(1, 14), random);
            ChainState state = New(key);
            Deliver(state, chain.OrderBy(_ => random.Next()), random, out List<ChainResult> results);

            Assert.DoesNotContain(results, r => r.Outcome is ChainOutcome.Fork or ChainOutcome.WrongChain);
            Assert.Equal(chain.Count, state.Tip);
            Assert.True(state.IsContiguous);
            Assert.Equal(chain[^1].Seq, state.Tip);
            AssertLinked(state);
        }
    }

    [Fact]
    public void APrunedChainStartsAtItsSnapshotAndBackfillsLater()
    {
        Random random = new(1314);
        using Ed25519KeyPair key = Signing(0);
        for (int round = 0; round < 100; round++)
        {
            List<Batch> chain = RandomChain(key, random.Next(3, 14), random);
            int snapshotAt = random.Next(1, chain.Count);
            chain[snapshotAt] = Rechain(key, chain, snapshotAt, new SnapshotRef(Hashing.Blake3([(byte)round]), 10, 0), []);

            // The author pruned everything before the snapshot.
            ChainState state = New(key);
            Deliver(state, chain.Skip(snapshotAt).OrderBy(_ => random.Next()), random, out _);
            Assert.Equal(snapshotAt + 1, state.Base);
            Assert.Equal(chain.Count, state.Tip);
            Assert.True(state.IsContiguous);
            Assert.Equal(chain[snapshotAt].Seq, state.LastSnapshot);

            // A forged batch just before the snapshot doesn't link to it, so it's a fork, not a backfill.
            Batch before = chain[snapshotAt - 1];
            Batch forged = Batch.Create(MainId, Alice, key, before.Seq, before.Prev, before.Time.AddSeconds(1), null, [new RemoveOp("posts/2026/09/01M3C0D070GDC03V0XYDPW9HEA.md")]);
            Assert.Equal(ChainOutcome.Fork, state.Offer(forged).Outcome);
            AssertLinked(state);

            // Someone else still has the old batches: they link backwards into the pruned chain.
            Deliver(state, chain.Take(snapshotAt).OrderBy(_ => random.Next()), random, out List<ChainResult> late);
            Assert.DoesNotContain(late, r => r.Outcome == ChainOutcome.Fork);
            Assert.Equal(1, state.Base);
            AssertLinked(state);
        }
    }

    [Fact]
    public void AForkedBatchIsNeverHeldBesideTheOriginalAndIsAlwaysReported()
    {
        Random random = new(1315);
        using Ed25519KeyPair key = Signing(0);
        for (int round = 0; round < 200; round++)
        {
            List<Batch> chain = RandomChain(key, random.Next(2, 10), random);
            int forkAt = random.Next(chain.Count);
            Batch fork = Rechain(key, chain, forkAt, null, [new RemoveOp($"posts/2026/09/{Ulid.FromParts(round, new byte[10])}.md")]);

            ChainState state = New(key);
            Deliver(state, chain.Append(fork).OrderBy(_ => random.Next()), random, out List<ChainResult> results);

            Assert.Contains(results, r => r.Outcome == ChainOutcome.Fork);
            Batch? held = state.At(fork.Seq);
            Assert.True(held is null || held.PayloadHash == fork.PayloadHash || held.PayloadHash == chain[forkAt].PayloadHash);
            AssertLinked(state);
            if (held?.PayloadHash == fork.PayloadHash)
            {
                // The fork won the race: the original's successors can't link to it and stop there.
                Assert.Equal(fork.Seq, state.Tip);
            }
        }
    }

    [Fact]
    public void GarbageNeverBreaksTheChain()
    {
        Random random = new(1316);
        using Ed25519KeyPair key = Signing(0);
        using Ed25519KeyPair other = Signing(1);
        for (int round = 0; round < 100; round++)
        {
            List<Batch> chain = RandomChain(key, random.Next(1, 10), random);
            List<Batch> garbage =
            [
                Batch.Create(MainId, Alice, other, 1, null, Time, null, []), // another signer
                Batch.Create(FeedName.Self.FeedId(Alice), Alice, key, 1, null, Time, null, []), // another feed
                Batch.Create(MainId, Alice, key, random.Next(2, 20), Hashing.Blake3([(byte)random.Next(256)]), Time, null, []), // a random prev
            ];
            ChainState state = New(key);
            Deliver(state, chain.Concat(garbage).OrderBy(_ => random.Next()), random, out List<ChainResult> results);
            Assert.Equal(2, results.Count(r => r.Outcome == ChainOutcome.WrongChain));
            Assert.True(state.Tip >= chain.Count);
            Assert.True(state.At(chain.Count)?.PayloadHash == chain[^1].PayloadHash);
            AssertLinked(state);
        }
    }

    /// <summary>
    /// Offers batches like a sync loop would: in the given order, retrying those that reported a gap until a pass makes
    /// no progress. Every result is collected, and the linking invariant is checked after every offer.
    /// </summary>
    private static void Deliver(ChainState state, IEnumerable<Batch> batches, Random random, out List<ChainResult> results)
    {
        results = [];
        List<Batch> pending = [.. batches];
        bool progress = true;
        while (pending.Count != 0 && progress)
        {
            progress = false;
            List<Batch> retry = [];
            foreach (Batch batch in pending)
            {
                ChainResult result = state.Offer(batch);
                AssertLinked(state);
                if (result.Outcome == ChainOutcome.Gap)
                {
                    retry.Add(batch);
                    continue;
                }

                results.Add(result);
                progress = true;
            }

            pending = [.. retry.OrderBy(_ => random.Next())];
        }
    }

    private static void AssertLinked(ChainState state)
    {
        for (long seq = state.Base; seq <= state.Tip && seq > 0; seq++)
        {
            Batch? batch = state.At(seq);
            Batch? before = state.At(seq - 1);
            if (batch is not null && before is not null)
            {
                Assert.Equal(before.Hash, batch.Prev);
            }
        }
    }

    private static List<Batch> RandomChain(Ed25519KeyPair key, int length, Random random)
    {
        List<Batch> chain = [];
        for (int seq = 1; seq <= length; seq++)
        {
            BatchOp[] ops = [.. Enumerable.Range(0, random.Next(0, 4)).Select(i => (BatchOp)new AddOp($"posts/2026/09/{Ulid.FromParts(seq * 10 + i, new byte[10])}.md", Hashing.Blake3([(byte)random.Next(256)]), 100, "post"))];
            chain.Add(Batch.Create(MainId, Alice, key, seq, chain.Count == 0 ? null : chain[^1].Hash, Time.AddMinutes(seq), null, ops));
        }

        return chain;
    }

    /// <summary>A replacement for batch <paramref name="index"/> that links to the same predecessor.</summary>
    private static Batch Rechain(Ed25519KeyPair key, List<Batch> chain, int index, SnapshotRef? snapshot, BatchOp[] ops)
    {
        Batch original = chain[index];
        Batch replacement = Batch.Create(MainId, Alice, key, original.Seq, original.Prev, original.Time.AddSeconds(1), snapshot, ops);
        if (snapshot is not null)
        {
            // The successors of a replaced batch must link to the replacement.
            for (int i = index + 1; i < chain.Count; i++)
            {
                chain[i] = Batch.Create(MainId, Alice, key, chain[i].Seq, (i == index + 1 ? replacement : chain[i - 1]).Hash, chain[i].Time, null, chain[i].Ops);
            }
        }

        return replacement;
    }

    private static ChainState New(Ed25519KeyPair key)
    {
        return new ChainState(MainId, Alice, new SigningKey(key.PublicKey));
    }

    private static Ed25519KeyPair Signing(int device)
    {
        return Ed25519KeyPair.FromSeed(Users[0].GetProperty("devices")[device].GetProperty("signing").Hex("seed_hex"));
    }
}
