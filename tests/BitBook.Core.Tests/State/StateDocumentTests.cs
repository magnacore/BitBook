// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.State;

namespace BitBook.Core.Tests.State;

/// <summary>State documents (SPEC §7, §10.3, §12.4) against the vectors, and their resolution rules.</summary>
public sealed class StateDocumentTests
{
    private static readonly JsonElement Documents = TestVectors.Json("documents.json");
    private static readonly DeviceList AliceDevices = LoadDevices("files/a-devices-2.json");

    [Theory]
    [InlineData("files/a-audience-main-1.json", "main", 1, true, 1)]
    [InlineData("files/a-audience-self-1.json", "self", 0, false, 0)]
    [InlineData("files/a-audience-chat-b-1.json", "chat-", 1, false, 0)]
    public void AudienceVectorsParse(string file, string feedPrefix, int members, bool mesh, long epoch)
    {
        Assert.True(AudienceDocument.TryParse(TestVectors.Bytes(file), out AudienceDocument? audience, out string? error), error);
        Assert.StartsWith(feedPrefix, audience.Feed, StringComparison.Ordinal);
        Assert.Equal(members, audience.Members.Count);
        Assert.Equal(mesh, audience.Mesh);
        Assert.Equal(epoch, audience.Epoch);
        Assert.True(StateRules.IsCurrentPrimary(audience.State.Signer, AliceDevices));
    }

    [Fact]
    public void TopicKeysMatchTheDerivedTopicVectors()
    {
        Assert.True(AudienceDocument.TryParse(TestVectors.Bytes("files/a-audience-main-1.json"), out AudienceDocument? audience, out _));
        JsonElement topic = TestVectors.Json("derive.json").GetProperty("topic_ids")[0];
        Assert.Equal(topic.Str("topic_key_b64u"), Base64Url.Encode(audience.TopicKey.Span));
    }

    [Fact]
    public void PresenceAndProgressBindToTheirDevice()
    {
        Assert.True(PresenceDocument.TryParse(TestVectors.Bytes("files/a-presence-laptop-1.json"), out PresenceDocument? presence, out string? error), error);
        Assert.Null(presence.CheckBinding(AliceDevices, FeedPath("files/a-presence-laptop-1.json")));
        Assert.Equal(2, presence.Addresses.Count);
        Assert.NotNull(presence.CheckBinding(AliceDevices, "presence/elsewhere.json"));

        Assert.True(ProgressDocument.TryParse(TestVectors.Bytes("files/a-progress-laptop-1.json"), out ProgressDocument? progress, out error), error);
        Assert.Null(progress.CheckBinding(AliceDevices, FeedPath("files/a-progress-laptop-1.json")));
        Assert.Equal(1, progress.Held[AliceDevices.Devices[0].Signing]);
    }

    [Fact]
    public void PresenceSignedByAnotherDeviceIsRejectedByTheBinding()
    {
        Assert.True(PresenceDocument.TryParse(TestVectors.Bytes("files/invalid/presence-signed-by-other-device.json"), out PresenceDocument? forged, out string? error), error);
        string? why = forged.CheckBinding(AliceDevices, FeedPath("files/a-presence-laptop-1.json"));
        Assert.Contains("same device entry", why, StringComparison.Ordinal);
    }

    [Fact]
    public void SelfStateCarriesItsEventsWithOrigins()
    {
        Assert.True(SelfStateDocument.TryParse(TestVectors.Bytes("files/a-self-state-1.json"), out SelfStateDocument? state, out string? error), error);
        CompactedEvent e = Assert.Single(state.Events);
        Assert.Equal(1, e.OriginSeq);
        Assert.Equal(Jcs.SerializeUtf8(e.Event), TestVectors.Bytes("files/a-self-event-1.json"));
    }

    [Fact]
    public void AudienceFromANonPrimaryIsIgnored()
    {
        Assert.True(AudienceDocument.TryParse(TestVectors.Bytes("files/invalid/audience-signed-by-non-primary.json"), out AudienceDocument? byPi, out string? error), error);
        Assert.True(AudienceDocument.TryParse(TestVectors.Bytes("files/a-audience-main-1.json"), out AudienceDocument? byLaptop, out _));
        Assert.False(StateRules.IsCurrentPrimary(byPi.State.Signer, AliceDevices));
        Assert.Same(byLaptop.State, StateRules.SelectShared([byPi.State, byLaptop.State], AliceDevices));
        Assert.Null(StateRules.SelectShared([byPi.State], AliceDevices));
    }

    [Theory]
    [InlineData("files/invalid/audience-member-added.json")]
    [InlineData("files/invalid/audience-noncanonical-base64url.json")]
    [InlineData("files/invalid/audience-sig-s-not-canonical.json")]
    public void TamperedAudiencesAreRejected(string file)
    {
        Assert.False(AudienceDocument.TryParse(TestVectors.Bytes(file), out _, out _));
    }

    [Fact]
    public void SingleWriterResolutionAndForks()
    {
        using Ed25519KeyPair a = Ed25519KeyPair.FromSeed(new byte[32]);
        using Ed25519KeyPair b = Ed25519KeyPair.FromSeed(Enumerable.Repeat((byte)9, 32).ToArray());
        SignedState a1 = Sign(a, 1, "x");
        SignedState a2 = Sign(a, 2, "x");
        SignedState a2Other = Sign(a, 2, "y");
        SignedState b2 = Sign(b, 2, "x");

        Assert.Equal(StateComparison.SecondWins, StateRules.Compare(a1, a2));
        Assert.Equal(StateComparison.Fork, StateRules.Compare(a2, a2Other));
        Assert.Equal(StateComparison.Same, StateRules.Compare(a2, Sign(a, 2, "x")));
        bool aHigher = string.CompareOrdinal(new SigningKey(a.PublicKey).ToString(), new SigningKey(b.PublicKey).ToString()) > 0;
        Assert.Equal(aHigher ? StateComparison.FirstWins : StateComparison.SecondWins, StateRules.Compare(a2, b2));
    }

    [Fact]
    public void FormerPrimaryIsUsedUntilTheNewPrimaryPublishes()
    {
        // Promote the Pi: a new identity-signed list with the laptop as a former primary (SPEC §3.2.1).
        JsonElement alice = TestVectors.Json("keys.json").GetProperty("users")[0];
        using Ed25519KeyPair identity = Ed25519KeyPair.FromSeed(alice.GetProperty("identity").Hex("seed_hex"));
        DeviceEntry laptop = AliceDevices.Devices[0];
        DeviceEntry pi = AliceDevices.Devices[1];
        DeviceList promoted = DeviceList.Create(identity, 3, pi.Endpoint, [laptop.Endpoint], AliceDevices.Devices);
        Assert.True(DeviceListRules.IsValidSuccessor(AliceDevices, promoted, out string? error), error);

        Assert.True(AudienceDocument.TryParse(TestVectors.Bytes("files/a-audience-main-1.json"), out AudienceDocument? byLaptop, out _));
        Assert.Same(byLaptop.State, StateRules.SelectShared([byLaptop.State], promoted));

        using Ed25519KeyPair piKey = Ed25519KeyPair.FromSeed(alice.GetProperty("devices")[1].GetProperty("signing").Hex("seed_hex"));
        Assert.Equal(pi.Signing.Key, piKey.PublicKey);
        JsonObject newer = byLaptop.State.Document.Without("sig").With("signer", new JsonString(pi.Signing.ToString()));
        Assert.True(AudienceDocument.TryParse(SignedJson.Sign(newer, DomainTags.Audience, piKey), out AudienceDocument? byPi, out error), error);

        // The new primary's version wins as soon as it exists, even at a lower or equal seq.
        Assert.Same(byPi.State, StateRules.SelectShared([byLaptop.State, byPi.State], promoted));
        Assert.Same(byLaptop.State, StateRules.SelectShared([byLaptop.State, byPi.State], AliceDevices));
    }

    private static SignedState Sign(Ed25519KeyPair key, long seq, string value)
    {
        JsonObject doc = new([
            new("format", new JsonInt(1)),
            new("type", new JsonString("test")),
            new("seq", new JsonInt(seq)),
            new("value", new JsonString(value)),
            new("signer", new JsonString(new SigningKey(key.PublicKey).ToString())),
        ]);
        byte[] stored = SignedJson.Sign(doc, DomainTags.Audience, key);
        Assert.True(SignedState.TryParse(stored, "test", DomainTags.Audience, out SignedState? state, out string? error), error);
        return state;
    }

    private static DeviceList LoadDevices(string file)
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes(file), out DeviceList? list, out string? error), error);
        return list;
    }

    private static string FeedPath(string file)
    {
        return Documents.GetProperty("documents").EnumerateArray().Single(d => d.Str("file") == file).Str("feed_path");
    }
}
