// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Manifests;
using BitBook.Core.SelfFeed;
using BitBook.Core.State;

namespace BitBook.Core.Tests.SelfFeed;

/// <summary>Self-feed compaction (SPEC §7.5, TODO 4.10a): what <c>state.json</c> keeps, and when an event may be pruned.</summary>
public sealed class SelfCompactionTests : IDisposable
{
    private static readonly DateTimeOffset Now = Rfc3339.Parse("2026-11-05T12:00:00Z");
    private readonly Ed25519KeyPair _identity = Ed25519KeyPair.Generate();
    private readonly List<(Ed25519KeyPair Endpoint, Ed25519KeyPair Signing)> _keys = [];

    public void Dispose()
    {
        _identity.Dispose();
        foreach ((Ed25519KeyPair endpoint, Ed25519KeyPair signing) in _keys)
        {
            endpoint.Dispose();
            signing.Dispose();
        }
    }

    [Fact]
    public void ProgressAndStateDocumentsRoundTrip()
    {
        DeviceList devices = Devices(DeviceRole.Full, DeviceRole.Node);
        (Ed25519KeyPair endpoint, Ed25519KeyPair signing) = _keys[0];
        Dictionary<SigningKey, long> held = new() { [Signing(0)] = 7, [Signing(1)] = 2 };
        ProgressDocument progress = ProgressDocument.Create(new EndpointKey(endpoint.PublicKey), 3, Now, held, signing);
        Assert.True(ProgressDocument.TryParse(progress.State.StoredBytes, out ProgressDocument? read, out string? error), error);
        Assert.Equal(held, read.Held);
        Assert.Equal(3, read.State.Seq);
        Assert.Null(read.CheckBinding(devices, $"progress/{new EndpointKey(endpoint.PublicKey)}.json"));
        Assert.NotNull(read.CheckBinding(devices, $"progress/{new EndpointKey(_keys[1].Endpoint.PublicKey)}.json"));

        SelfEvent accepted = Event(signing, Now.AddDays(-40), SelfEventNames.Blocked, ("identity", Person(1)));
        SelfStateDocument state = SelfStateDocument.Create(1, held, [new CompactedEvent(Signing(0), 5, accepted.Document)], signing);
        Assert.True(SelfStateDocument.TryParse(state.State.StoredBytes, out SelfStateDocument? parsed, out error), error);
        CompactedEvent embedded = Assert.Single(parsed.Events);
        Assert.Equal((Signing(0), 5L), (embedded.OriginSigner, embedded.OriginSeq));
        Assert.True(SelfEvent.TryFromDocument(embedded.Event, out SelfEvent? again, out error), error);
        Assert.True(again.VerifyEmbedded());
    }

    [Fact]
    public void StateKeepsTheWinnersOfWhatHeldCoversAndNothingPending()
    {
        Ed25519KeyPair a = Key(0);
        SelfEvent oldBlock = Event(a, Now.AddDays(-60), SelfEventNames.Blocked, ("identity", Person(1)));
        SelfEvent unblock = Event(a, Now.AddDays(-50), SelfEventNames.Unblocked, ("identity", Person(1)));
        SelfEvent marker = Event(a, Now.AddDays(-45), SelfEventNames.Blocked, ("identity", Person(4)));
        SelfEvent beyond = Event(a, Now.AddDays(-1), SelfEventNames.Blocked, ("identity", Person(2)));
        SelfEvent future = Event(a, Now.AddDays(3), SelfEventNames.Blocked, ("identity", Person(3)));
        (SelfEvent, Origin)[] all = [(oldBlock, Origin(0, 1)), (unblock, Origin(0, 2)), (marker, Origin(0, 3)), (future, Origin(0, 4)), (beyond, Origin(0, 5))];

        IReadOnlyList<CompactedEvent> kept = SelfCompaction.ForState(all, new Dictionary<SigningKey, long> { [Signing(0)] = 4 }, Now);

        // The unblock wins the friend status, and the block stays as the latest global removal (E16: a late-arriving earlier
        // membership event still loses to it); another person's block wins its own; the future event is pending; seq 5 is
        // beyond held.
        Assert.Equal([1L, 2L, 3L], kept.Select(k => k.OriginSeq));
        Assert.All(kept, k => Assert.Equal(Signing(0), k.OriginSigner));

        // Folding state.json's events plus everything beyond held gives the same state as folding all of them.
        List<SelfEvent> fromState = [.. kept.Select(k => SelfEvent.TryFromDocument(k.Event, out SelfEvent? e, out _) ? e : throw new InvalidOperationException()), future, beyond];
        Assert.Equal(Describe(SelfFold.Fold(all.Select(x => x.Item1), Now)), Describe(SelfFold.Fold(fromState, Now)));
        Assert.Empty(SelfCompaction.ForState(all, new Dictionary<SigningKey, long>(), Now));
    }

    [Fact]
    public void AnEventIsPrunedOnlyWhenEveryDeviceAndStateHoldItAndItIsOldEnough()
    {
        DeviceList devices = Devices(DeviceRole.Full, DeviceRole.Node, DeviceRole.Storage);
        SelfEvent old = Event(Key(0), Now.AddDays(-31), SelfEventNames.Blocked, ("identity", Person(1)));
        Origin origin = Origin(0, 4);
        Dictionary<SigningKey, long> state = new() { [Signing(0)] = 4 };
        Dictionary<EndpointKey, ProgressDocument> progress = new()
        {
            [Endpoint(0)] = Progress(0, 4),
            [Endpoint(1)] = Progress(1, 9),
        };

        Assert.True(SelfCompaction.MayPrune(old, origin, Now, state, devices, progress));

        // Each condition alone blocks it: the storage device takes no part (it never holds the self feed).
        Assert.False(SelfCompaction.MayPrune(old, origin, Now, null, devices, progress));
        Assert.False(SelfCompaction.MayPrune(old, origin, Now, new Dictionary<SigningKey, long> { [Signing(0)] = 3 }, devices, progress));
        Assert.False(SelfCompaction.MayPrune(old, origin, Now, new Dictionary<SigningKey, long> { [Signing(1)] = 9 }, devices, progress));
        Assert.False(SelfCompaction.MayPrune(old, origin, Now, state, devices, new Dictionary<EndpointKey, ProgressDocument> { [Endpoint(0)] = Progress(0, 4) }));
        Assert.False(SelfCompaction.MayPrune(old, origin, Now, state, devices, new Dictionary<EndpointKey, ProgressDocument> { [Endpoint(0)] = Progress(0, 4), [Endpoint(1)] = Progress(1, 3) }));
        Assert.False(SelfCompaction.MayPrune(Event(Key(0), Now.AddDays(-29), SelfEventNames.Blocked, ("identity", Person(1))), origin, Now, state, devices, progress));
    }

    private ProgressDocument Progress(int device, long seq)
    {
        return ProgressDocument.Create(Endpoint(device), 1, Now, new Dictionary<SigningKey, long> { [Signing(0)] = seq }, _keys[device].Signing);
    }

    private DeviceList Devices(params DeviceRole[] roles)
    {
        IdentityKey identity = new(_identity.PublicKey);
        List<DeviceEntry> entries = [];
        for (int i = 0; i < roles.Length; i++)
        {
            (Ed25519KeyPair endpoint, Ed25519KeyPair signing) = Pair(i);
            KemKey kem = new(X25519.PublicKeyFromSecret(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
            entries.Add(new DeviceEntry($"Device {i}", new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, roles[i], DateTimeOffset.UnixEpoch, DeviceClaim.Create(identity, endpoint, signing, kem), null));
        }

        return DeviceList.Create(_identity, 1, entries[0].Endpoint, [], entries);
    }

    private (Ed25519KeyPair Endpoint, Ed25519KeyPair Signing) Pair(int i)
    {
        while (_keys.Count <= i)
        {
            _keys.Add((Ed25519KeyPair.Generate(), Ed25519KeyPair.Generate()));
        }

        return _keys[i];
    }

    private Ed25519KeyPair Key(int i) => Pair(i).Signing;

    private SigningKey Signing(int i) => new(Pair(i).Signing.PublicKey);

    private EndpointKey Endpoint(int i) => new(Pair(i).Endpoint.PublicKey);

    private Origin Origin(int chain, long seq) => new(Signing(chain), seq);

    private static string Person(int i) => new IdentityKey(new Key32(Enumerable.Repeat((byte)i, 32).ToArray())).ToString();

    private static SelfEvent Event(Ed25519KeyPair signer, DateTimeOffset at, string name, params (string Key, string Value)[] data)
    {
        byte[] bytes = SelfEvent.Create(Ulid.New(at), at, name, new JsonObject(data.Select(d => new KeyValuePair<string, JsonValue>(d.Key, new JsonString(d.Value)))), signer);
        Assert.True(SelfEvent.TryParse(bytes, out SelfEvent? e, out string? error), error);
        return e;
    }

    private static string Describe(SelfState s)
    {
        return string.Join("|", s.Friends.OrderBy(f => f.Key.ToString(), StringComparer.Ordinal).Select(f => $"{f.Key}:{f.Value.Status}"));
    }
}
