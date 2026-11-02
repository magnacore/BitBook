// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;

namespace BitBook.Core.Tests.Devices;

/// <summary><c>devices.json</c> (SPEC §3.2) against the vectors, plus the rules between versions.</summary>
public sealed class DeviceListTests
{
    private static readonly JsonElement Keys = TestVectors.Json("keys.json");
    private static readonly Key32 MainFeed = new(Convert.FromHexString(TestVectors.Json("derive.json").GetProperty("feed_ids")[0].Str("output_hex")));
    private static readonly Key32 SelfFeed = new(Convert.FromHexString(TestVectors.Json("derive.json").GetProperty("feed_ids")[1].Str("output_hex")));

    [Theory]
    [InlineData("files/a-devices-1.json", 1, 1)]
    [InlineData("files/a-devices-2.json", 2, 3)]
    [InlineData("files/b-devices-1.json", 1, 1)]
    public void VectorListsParseAndVerify(string file, long seq, int count)
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes(file), out DeviceList? list, out string? error), error);
        Assert.Equal(seq, list.Seq);
        Assert.Equal(count, list.Devices.Count);
        Assert.Equal(list.Devices[0].Endpoint, list.Primary);
        Assert.Empty(list.FormerPrimaries);
    }

    [Theory]
    [InlineData("files/invalid/devices-signed-by-device-key.json", "signature")]
    [InlineData("files/invalid/devices-copied-foreign-device.json", "claim")]
    [InlineData("files/invalid/devices-small-order-identity.json", "signature")]
    [InlineData("files/invalid/devices-not-canonical.json", "canonical")]
    public void InvalidListsAreRejected(string file, string why)
    {
        Assert.False(DeviceList.TryParse(TestVectors.Bytes(file), out _, out string? error));
        Assert.Contains(why, error, StringComparison.Ordinal);
    }

    [Fact]
    public void ReKeyedEndpointIsRejectedEvenWithValidClaims()
    {
        // Validly signed and claimed, but it gives the laptop's endpoint the Pi's signing key.
        byte[] bytes = TestVectors.Bytes("files/invalid/devices-endpoint-rekeyed.json");
        DeviceList previous = Load("files/a-devices-2.json");
        bool parsed = DeviceList.TryParse(bytes, out DeviceList? next, out string? error);
        Assert.False(parsed && DeviceListRules.IsValidSuccessor(previous, next!, out error), "must be rejected");
        Assert.NotNull(error);
    }

    [Fact]
    public void SecondVersionIsAValidSuccessorAndRevokesTheOldPhone()
    {
        DeviceList v1 = Load("files/a-devices-1.json");
        DeviceList v2 = Load("files/a-devices-2.json");
        Assert.True(DeviceListRules.IsValidSuccessor(v1, v2, out string? error), error);
        Assert.False(DeviceListRules.IsValidSuccessor(v2, v1, out _));

        DeviceEntry phone = v2.Devices.Single(d => d.Name == "Old phone");
        Assert.True(phone.IsRevoked);
        Assert.True(v2.IsChainSeqValid(phone.Signing, MainFeed, 3));
        Assert.False(v2.IsChainSeqValid(phone.Signing, MainFeed, 4));
        Assert.False(v2.IsChainSeqValid(phone.Signing, SelfFeed, 1)); // not listed: fail closed
        Assert.True(v2.IsChainSeqValid(v2.Devices[0].Signing, SelfFeed, 1_000_000));
    }

    [Fact]
    public void SuccessorRulesRejectLoosening()
    {
        using Fixture f = new();
        DeviceList baseList = f.Sign(2, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone, revoked: Revocation(10, 5))], []);

        Assert.False(DeviceListRules.IsValidSuccessor(baseList, f.Sign(3, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node)], []), out string? e1));
        Assert.Contains("dropped", e1, StringComparison.Ordinal);
        Assert.False(DeviceListRules.IsValidSuccessor(baseList, f.Sign(3, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone)], []), out string? e2));
        Assert.Contains("un-revoked", e2, StringComparison.Ordinal);
        Assert.False(DeviceListRules.IsValidSuccessor(baseList, f.Sign(3, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone, revoked: Revocation(10, 6))], []), out string? e3));
        Assert.Contains("increased", e3, StringComparison.Ordinal);
        Assert.False(DeviceListRules.IsValidSuccessor(baseList, f.Sign(3, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Full), f.Entry(f.Phone, revoked: Revocation(10, 5))], []), out string? e4));
        Assert.Contains("role", e4, StringComparison.Ordinal);
        Assert.False(DeviceListRules.IsValidSuccessor(baseList, f.Sign(3, f.Pi, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone, revoked: Revocation(10, 5))], []), out string? e5));
        Assert.Contains("former_primaries", e5, StringComparison.Ordinal);

        DeviceList promoted = f.Sign(3, f.Pi, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone, revoked: Revocation(9, 4))], [f.Laptop]);
        Assert.True(DeviceListRules.IsValidSuccessor(baseList, promoted, out string? ok), ok);
    }

    [Fact]
    public void PrimaryMustBeAListedLiveFullOrNodeDevice()
    {
        using Fixture f = new();
        Assert.Throws<ArgumentException>(() => f.Sign(1, f.Phone, [f.Entry(f.Laptop), f.Entry(f.Phone, revoked: Revocation(1, 1))], []));
        Assert.Throws<ArgumentException>(() => f.Sign(1, f.Pi, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Storage)], []));
        Assert.Throws<ArgumentException>(() => f.Sign(1, f.Pi, [f.Entry(f.Laptop)], []));
    }

    [Fact]
    public void SameSeqTieBreakIsByPayloadHashAndMergeIsTightest()
    {
        using Fixture f = new();
        DeviceList a = f.Sign(4, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Phone, revoked: RevocationFeeds(20, (MainFeed, 7), (SelfFeed, 3)))], []);
        DeviceList b = f.Sign(4, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone, revoked: RevocationFeeds(15, (MainFeed, 9)))], []);
        DeviceList winner = DeviceListRules.Winner(a, b);
        Assert.Same(winner, DeviceListRules.Winner(b, a));
        Assert.True(winner.PayloadHash.Bytes.Span.SequenceCompareTo((winner == a ? b : a).PayloadHash.Bytes.Span) > 0);

        MergedDeviceList merged = DeviceListRules.Merge([a, b]);
        Assert.Equal(3, merged.Devices.Count);
        DeviceRevocation phone = merged.Devices.Single(d => d.Endpoint == f.Entry(f.Phone).Endpoint).Revoked!;
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(15), phone.At);
        Assert.Equal(7, phone.LastSeq[MainFeed]);
        Assert.False(phone.LastSeq.ContainsKey(SelfFeed)); // listed by only one: dropped, which is tighter

        DeviceList signed = f.Sign(merged.HighestSeq + 1, merged.Primary, merged.Devices, merged.FormerPrimaries);
        Assert.True(DeviceListRules.IsValidSuccessor(a, signed, out string? ea), ea);
        Assert.True(DeviceListRules.IsValidSuccessor(b, signed, out string? eb), eb);
    }

    [Fact]
    public void ConcurrentPrimaryChangesMergeIntoOneValidSuccessorWhateverTheOrder()
    {
        // Two histories each changed the primary (SPEC §3.2): the merge keeps the winner's former_primaries as its start,
        // so the merged version is a valid successor of the winner, and every signer gets the same list (E13).
        using Fixture f = new();
        DeviceList toPi = f.Sign(3, f.Pi, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone)], [f.Laptop]);
        DeviceList toPhone = f.Sign(3, f.Phone, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone)], [f.Laptop]);
        DeviceList back1 = f.Sign(4, f.Laptop, toPi.Devices, [f.Laptop, f.Pi]);
        DeviceList back2 = f.Sign(4, f.Laptop, toPhone.Devices, [f.Laptop, f.Phone]);
        DeviceList winner = DeviceListRules.Winner(back1, back2);

        MergedDeviceList one = DeviceListRules.Merge([back1, back2]);
        MergedDeviceList other = DeviceListRules.Merge([back2, back1]);
        Assert.Equal(one.FormerPrimaries, other.FormerPrimaries);
        Assert.Equal(winner.FormerPrimaries, one.FormerPrimaries.Take(2));
        DeviceList signed = f.Sign(5, one.Primary, one.Devices, one.FormerPrimaries);
        Assert.True(DeviceListRules.IsValidSuccessor(winner, signed, out string? error), error);
    }

    [Fact]
    public void AReceiverReplacesItsListOnlyWithAValidSuccessorOrTheSameSeqWinner()
    {
        using Fixture f = new();
        DeviceList held = f.Sign(2, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Phone, revoked: Revocation(10, 5))], []);
        Assert.True(DeviceListRules.Replaces(held, f.Sign(3, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone, revoked: Revocation(10, 5))], [])));
        Assert.False(DeviceListRules.Replaces(held, f.Sign(3, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Phone)], [])));
        Assert.False(DeviceListRules.Replaces(held, f.Sign(1, f.Laptop, [f.Entry(f.Laptop)], [])));
        Assert.False(DeviceListRules.Replaces(held, held));

        DeviceList rival = f.Sign(2, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Phone, revoked: Revocation(9, 5))], []);
        Assert.Equal(DeviceListRules.Winner(held, rival) == rival, DeviceListRules.Replaces(held, rival));
        Assert.NotEqual(DeviceListRules.Replaces(held, rival), DeviceListRules.Replaces(rival, held));
    }

    [Fact]
    public void ADeviceInTwoIdentitiesListsIsAClash()
    {
        // SPEC §3.2 key uniqueness: Mallory's list claims the laptop's keys (signed for her identity), Alice's lists them too.
        using Fixture alice = new();
        using Fixture mallory = new(identitySeed: 7, deviceSeedBase: 100);
        DeviceList aliceList = alice.Sign(1, alice.Laptop, [alice.Entry(alice.Laptop)], []);
        DeviceList malloryList = mallory.Sign(1, mallory.Laptop, [mallory.Entry(mallory.Laptop)], []);
        Assert.Null(DeviceListRules.KeyClash(aliceList, [malloryList, aliceList]));
        using Fixture shared = new(identitySeed: 7, deviceSeedBase: 0);
        DeviceList sharing = shared.Sign(1, shared.Laptop, [shared.Entry(shared.Laptop)], []);
        Assert.Contains("also in", DeviceListRules.KeyClash(sharing, [aliceList]), StringComparison.Ordinal);
    }

    [Fact]
    public void ListsThatHoldDifferentEntriesOrRevocationsDiverge()
    {
        // SPEC §3.2 convergence: two versions at one seq, each with something the other lacks, must be merged.
        using Fixture f = new();
        DeviceList withPi = f.Sign(2, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node)], []);
        DeviceList withPhone = f.Sign(2, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Phone)], []);
        Assert.True(DeviceListRules.Diverges(withPi, withPhone));
        Assert.True(DeviceListRules.Diverges(withPhone, withPi));

        DeviceList both = f.Sign(3, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone)], []);
        Assert.False(DeviceListRules.Diverges(both, withPi));
        DeviceList tighter = f.Sign(3, f.Laptop, [f.Entry(f.Laptop), f.Entry(f.Pi, DeviceRole.Node), f.Entry(f.Phone, revoked: Revocation(5, 2))], []);
        Assert.True(DeviceListRules.Diverges(both, tighter));
        Assert.False(DeviceListRules.Diverges(tighter, both));
        DeviceList promoted = f.Sign(3, f.Pi, both.Devices, [f.Laptop]);
        Assert.True(DeviceListRules.Diverges(both, promoted));
    }

    [Fact]
    public void AListHoldsAtMost256Devices()
    {
        // SPEC §16 (E15): revoked entries stay forever, and each device has a chain, so a list is capped.
        using Fixture f = new();
        List<DeviceEntry> entries = [f.Entry(f.Laptop)];
        List<Ed25519KeyPair> keys = [];
        try
        {
            while (entries.Count <= Limits.DevicesPerList)
            {
                Ed25519KeyPair e = Ed25519KeyPair.Generate();
                Ed25519KeyPair s = Ed25519KeyPair.Generate();
                keys.AddRange([e, s]);
                KemKey k = new(X25519.PublicKeyFromSecret(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
                entries.Add(new DeviceEntry($"Old {entries.Count}", new EndpointKey(e.PublicKey), new SigningKey(s.PublicKey), k, DeviceRole.Full,
                    DateTimeOffset.FromUnixTimeSeconds(1), DeviceClaim.Create(f.Identity, e, s, k), Revocation(1, 0)));
            }

            Assert.Equal(Limits.DevicesPerList, f.Sign(2, f.Laptop, entries[..Limits.DevicesPerList], []).Devices.Count);
            ArgumentException tooMany = Assert.Throws<ArgumentException>(() => f.Sign(2, f.Laptop, entries, []));
            Assert.Contains("256", tooMany.Message, StringComparison.Ordinal);
        }
        finally
        {
            keys.ForEach(k => k.Dispose());
        }
    }

    [Fact]
    public void CopyingAnotherIdentitysDeviceFailsAtTheClaim()
    {
        using Fixture alice = new();
        using Fixture mallory = new(identitySeed: 7, deviceSeedBase: 100);
        Assert.Throws<ArgumentException>(() => mallory.Sign(1, alice.Laptop, [mallory.EntryOf(alice.Laptop)], []));
    }

    [Fact]
    public void KeysClaimedByTwoIdentitiesAreCaught()
    {
        // The vector identities share no device, and a list never clashes with its own earlier version.
        DeviceList[] vectors = [Load("files/a-devices-2.json"), Load("files/b-devices-1.json")];
        Assert.Null(DeviceListRules.KeyClash(Load("files/a-devices-1.json"), vectors));
        Assert.Null(DeviceListRules.KeyClash(vectors[1], vectors));

        // The same device keys (the fixtures share device seeds) validly claimed by two identities: only the device
        // itself can do this, and receivers quarantine the later list.
        using Fixture first = new();
        using Fixture second = new(identitySeed: 7);
        Assert.Contains("also in", DeviceListRules.KeyClash(second.Sign(1, second.Laptop, [second.Entry(second.Laptop)], []), [first.Sign(1, first.Laptop, [first.Entry(first.Laptop)], [])]), StringComparison.Ordinal);
    }

    private static DeviceList Load(string file)
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes(file), out DeviceList? list, out string? error), error);
        return list;
    }

    private static DeviceRevocation Revocation(long at, long lastSeqInMain)
    {
        return RevocationFeeds(at, (MainFeed, lastSeqInMain));
    }

    private static DeviceRevocation RevocationFeeds(long at, params (Key32 Feed, long Seq)[] feeds)
    {
        return new DeviceRevocation(DateTimeOffset.FromUnixTimeSeconds(at), feeds.ToDictionary(x => x.Feed, x => x.Seq));
    }

    /// <summary>Test devices with real keys, so their claims verify.</summary>
    private sealed class Fixture : IDisposable
    {
        private readonly Ed25519KeyPair _identity;
        private readonly Dictionary<string, (Ed25519KeyPair Endpoint, Ed25519KeyPair Signing, KemKey Kem)> _devices = [];

        public Fixture(byte identitySeed = 1, byte deviceSeedBase = 0)
        {
            _identity = Ed25519KeyPair.FromSeed(Enumerable.Repeat(identitySeed, 32).Select(b => b).ToArray());
            foreach ((string name, byte seed) in new[] { ("Laptop", (byte)10), ("Pi", (byte)20), ("Phone", (byte)30) })
            {
                byte b = (byte)(seed + deviceSeedBase);
                _devices[name] = (Ed25519KeyPair.FromSeed(Seed(b)), Ed25519KeyPair.FromSeed(Seed((byte)(b + 1))), new KemKey(X25519.PublicKeyFromSecret(Seed((byte)(b + 2)))));
            }
        }

        public EndpointKey Laptop => new(_devices["Laptop"].Endpoint.PublicKey);

        public EndpointKey Pi => new(_devices["Pi"].Endpoint.PublicKey);

        public EndpointKey Phone => new(_devices["Phone"].Endpoint.PublicKey);

        public IdentityKey Identity => new(_identity.PublicKey);

        public DeviceEntry Entry(EndpointKey endpoint, DeviceRole role = DeviceRole.Full, DeviceRevocation? revoked = null)
        {
            (string name, (Ed25519KeyPair e, Ed25519KeyPair s, KemKey k)) = _devices.Single(d => d.Value.Endpoint.PublicKey == endpoint.Key);
            DeviceClaim claim = DeviceClaim.Create(Identity, e, s, k);
            return new DeviceEntry(name, endpoint, new SigningKey(s.PublicKey), k, role, DateTimeOffset.FromUnixTimeSeconds(1), claim, revoked);
        }

        /// <summary>An entry whose claim is for <em>this</em> fixture's identity but copies another fixture's public keys.</summary>
        public DeviceEntry EntryOf(EndpointKey foreignEndpoint)
        {
            (Ed25519KeyPair e, Ed25519KeyPair s, KemKey k) = _devices["Laptop"];
            DeviceClaim claim = DeviceClaim.Create(Identity, e, s, k);
            return new DeviceEntry("Laptop", foreignEndpoint, new SigningKey(s.PublicKey), k, DeviceRole.Full, DateTimeOffset.FromUnixTimeSeconds(1), claim, null);
        }

        public DeviceList Sign(long seq, EndpointKey primary, IEnumerable<DeviceEntry> entries, IEnumerable<EndpointKey> former)
        {
            return DeviceList.Create(_identity, seq, primary, former, entries);
        }

        public void Dispose()
        {
            _identity.Dispose();
            foreach ((Ed25519KeyPair e, Ed25519KeyPair s, KemKey _) in _devices.Values)
            {
                e.Dispose();
                s.Dispose();
            }
        }

        private static byte[] Seed(byte b)
        {
            return [.. Enumerable.Repeat(b, 32)];
        }
    }
}
