// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Messages;

namespace BitBook.Core.Tests.Messages;

/// <summary>The pairing messages of SPEC §3.5 and §9.3, with fresh keys.</summary>
public sealed class PairingMessageTests : IDisposable
{
    private static readonly byte[] Token = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];
    private readonly byte[] _seed = Enumerable.Range(40, 32).Select(i => (byte)i).ToArray();
    private readonly Ed25519KeyPair _identity;
    private readonly Ed25519KeyPair _endpoint = Ed25519KeyPair.Generate();
    private readonly Ed25519KeyPair _signing = Ed25519KeyPair.Generate();
    private readonly KemKey _kem = new(X25519.PublicKeyFromSecret(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));

    public PairingMessageTests()
    {
        _identity = Ed25519KeyPair.FromSeed(_seed);
    }

    private IdentityKey Identity => new(_identity.PublicKey);

    public void Dispose()
    {
        _identity.Dispose();
        _endpoint.Dispose();
        _signing.Dispose();
    }

    [Fact]
    public void AClaimRequestRoundTrips()
    {
        byte[] bytes = new DeviceClaimRequest(Token, Identity).ToBytes();
        Assert.True(Message.TryParse(bytes, out JsonObject? message, out string? type, out string? error), error);
        Assert.Equal(MessageTypes.DeviceClaimRequest, type);
        Assert.True(DeviceClaimRequest.TryRead(message, out DeviceClaimRequest? read, out error), error);
        Assert.Equal(Token, read.Token.ToArray());
        Assert.Equal(Identity, read.Identity);

        Assert.False(DeviceClaimRequest.TryRead(message.With("token", new JsonString("AAAA")), out _, out _));
        Assert.False(DeviceClaimRequest.TryRead(message.Without("identity"), out _, out _));
        Assert.False(DeviceClaimRequest.TryRead(message.With("identity", new JsonString(new SigningKey(_signing.PublicKey).ToString())), out _, out _));
    }

    [Fact]
    public void AClaimRoundTripsAndVerifiesOnlyForItsIdentityAndKeys()
    {
        DeviceClaim claim = DeviceClaim.Create(Identity, _endpoint, _signing, _kem);
        Assert.True(Message.TryParse(new DeviceClaimReply(claim).ToBytes(), out JsonObject? message, out string? type, out string? error), error);
        Assert.Equal(MessageTypes.DeviceClaim, type);
        Assert.True(DeviceClaimReply.TryRead(message, out DeviceClaimReply? read, out error), error);
        Assert.True(read.Claim.Verify(Identity, new EndpointKey(_endpoint.PublicKey), new SigningKey(_signing.PublicKey), _kem));

        using Ed25519KeyPair other = Ed25519KeyPair.Generate();
        Assert.False(read.Claim.Verify(new IdentityKey(other.PublicKey), new EndpointKey(_endpoint.PublicKey), new SigningKey(_signing.PublicKey), _kem));
        Assert.False(DeviceClaimReply.TryRead(message.Without("claim"), out _, out _));
        Assert.False(DeviceClaimReply.TryRead(message.With("claim", new JsonString("x")), out _, out _));
    }

    [Fact]
    public void APairRoundTripsWithAndWithoutTheIdentityKey()
    {
        DeviceList devices = List();
        DevicePair without = new(Token, Identity, devices, DeviceRole.Node, null);
        Assert.True(Message.TryParse(without.ToBytes(), out JsonObject? message, out string? type, out string? error), error);
        Assert.Equal(MessageTypes.DevicePair, type);
        Assert.False(message.TryGet("identity_key", out _));
        Assert.True(DevicePair.TryRead(message, out DevicePair? read, out error), error);
        Assert.Equal(DeviceRole.Node, read.Role);
        Assert.Null(read.IdentitySeed);
        Assert.Equal(devices.StoredBytes.ToArray(), read.Devices.StoredBytes.ToArray());
        Assert.Equal(without.ToBytes(), read.ToBytes());

        DevicePair with = without with { Role = DeviceRole.Full, IdentitySeed = _seed };
        Assert.True(Message.TryParse(with.ToBytes(), out message, out _, out error), error);
        Assert.True(DevicePair.TryRead(message, out read, out error), error);
        Assert.Equal(_seed, read.IdentitySeed);
    }

    [Fact]
    public void ABadPairIsRefused()
    {
        Assert.True(Message.TryParse(new DevicePair(Token, Identity, List(), DeviceRole.Full, null).ToBytes(), out JsonObject? message, out _, out _));
        using Ed25519KeyPair other = Ed25519KeyPair.Generate();
        byte[] otherSeed = new byte[32];
        Dictionary<string, JsonObject> bad = new()
        {
            ["role unknown"] = message.With("role", new JsonString("admin")),
            ["no role"] = message.Without("role"),
            ["devices of another identity"] = message.With("identity", new JsonString(new IdentityKey(other.PublicKey).ToString())),
            ["devices not an object"] = message.With("devices", new JsonString("{}")),
            ["another identity's seed"] = message.With("identity_key", new JsonString(Base64Url.Encode(otherSeed))),
            ["a short seed"] = message.With("identity_key", new JsonString(Base64Url.Encode(_seed.AsSpan(0, 31)))),
            ["a seed not a string"] = message.With("identity_key", new JsonInt(1)),
            ["a short token"] = message.With("token", new JsonString("AAAA")),
        };
        foreach ((string why, JsonObject m) in bad)
        {
            Assert.False(DevicePair.TryRead(m, out _, out _), why);
        }
    }

    private DeviceList List()
    {
        EndpointKey endpoint = new(_endpoint.PublicKey);
        DeviceEntry entry = new("Laptop", endpoint, new SigningKey(_signing.PublicKey), _kem, DeviceRole.Full, DateTimeOffset.UnixEpoch, DeviceClaim.Create(Identity, _endpoint, _signing, _kem), null);
        return DeviceList.Create(_identity, 1, endpoint, [], [entry]);
    }
}
