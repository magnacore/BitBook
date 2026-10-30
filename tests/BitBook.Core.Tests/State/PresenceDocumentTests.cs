// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Formats;
using BitBook.Core.State;

namespace BitBook.Core.Tests.State;

/// <summary>Presence documents written by this implementation (SPEC §10.3).</summary>
public sealed class PresenceDocumentTests
{
    [Fact]
    public void ACreatedPresenceVerifiesAndBindsToItsDevice()
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes("files/a-devices-1.json"), out DeviceList? devices, out _));
        Assert.True(PresenceDocument.TryParse(TestVectors.Bytes("files/a-presence-laptop-1.json"), out PresenceDocument? vector, out string? error), error);
        using Ed25519KeyPair signer = Ed25519KeyPair.FromSeed(TestVectors.Json("keys.json").GetProperty("users")[0].GetProperty("devices")[0].GetProperty("signing").Hex("seed_hex"));
        byte[] instance = [.. Enumerable.Range(0, 16).Select(i => (byte)i)];

        PresenceDocument presence = PresenceDocument.Create(
            vector.Owner, vector.Endpoint, vector.State.Seq + 1, vector.Time.AddMinutes(5), ["198.51.100.4:41641", "[2001:db8::4]:41641"], null, instance, signer);
        Assert.Equal((vector.State.Seq + 1, (string?)null), (presence.State.Seq, presence.Relay));
        Assert.Equal(instance, presence.Instance);
        Assert.Null(presence.CheckBinding(devices, $"presence/{vector.Endpoint}.json"));
        Assert.NotNull(presence.CheckBinding(devices, "presence/elsewhere.json"));

        // Another device's key can't sign for this endpoint.
        using Ed25519KeyPair other = Ed25519KeyPair.Generate();
        PresenceDocument forged = PresenceDocument.Create(vector.Owner, vector.Endpoint, 9, vector.Time, [], null, instance, other);
        Assert.NotNull(forged.CheckBinding(devices, $"presence/{vector.Endpoint}.json"));
        JsonObject tampered = ((JsonObject)StrictJson.Parse(presence.State.StoredBytes)).With("addrs", new JsonArray([new JsonString("203.0.113.66:1")]));
        Assert.False(PresenceDocument.TryParse(Jcs.SerializeUtf8(tampered), out _, out _));
    }

    [Fact]
    public void TheDhtAddressesAreReadAndWrittenAndOnlyWhenThere()
    {
        // E10: the vector with a DHT node, and the one without.
        Assert.True(PresenceDocument.TryParse(TestVectors.Bytes("files/a-presence-laptop-2.json"), out PresenceDocument? withDht, out string? error), error);
        Assert.Equal(["203.0.113.7:41700", "[2001:db8::7]:41700"], withDht.DhtAddresses);
        Assert.True(PresenceDocument.TryParse(TestVectors.Bytes("files/a-presence-laptop-1.json"), out PresenceDocument? without, out error), error);
        Assert.Empty(without.DhtAddresses);

        using Ed25519KeyPair signer = Ed25519KeyPair.Generate();
        byte[] instance = new byte[16];
        PresenceDocument created = PresenceDocument.Create(withDht.Owner, withDht.Endpoint, 3, withDht.Time, [], null, instance, signer, ["198.51.100.4:6881"]);
        Assert.Equal(["198.51.100.4:6881"], created.DhtAddresses);
        Assert.DoesNotContain("\"dht\"", System.Text.Encoding.UTF8.GetString(PresenceDocument.Create(withDht.Owner, withDht.Endpoint, 3, withDht.Time, [], null, instance, signer, []).State.StoredBytes), StringComparison.Ordinal);

        // Strict: only ip:port, at most 16, in a list (signed again so only the field is wrong).
        foreach (JsonValue bad in new JsonValue[] { new JsonString("198.51.100.4:6881"), new JsonArray([new JsonString("dht.example.org:6881")]), new JsonArray([.. Enumerable.Repeat<JsonValue>(new JsonString("198.51.100.4:6881"), 17)]) })
        {
            JsonObject doc = ((JsonObject)StrictJson.Parse(created.State.StoredBytes)).Without("sig").With("dht", bad);
            Assert.False(PresenceDocument.TryParse(SignedJson.Sign(doc, DomainTags.Presence, signer), out _, out _));
        }
    }
}
