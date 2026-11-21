// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Keys;
using BitBook.Core.Messages;
using BitBook.Daemon.Devices;
using BitBook.Net;

namespace BitBook.Daemon.Tests;

/// <summary>
/// The new device's side of pairing (SPEC §3.5, §9.3): the token, one identity per token, the user's confirmation
/// before the claim, and every check on <c>DEVICE_PAIR</c> before anything is stored.
/// </summary>
public sealed class JoinSessionTests : IDisposable
{
    private readonly ManualClock _clock = new(Rfc3339.Parse("2026-10-21T08:00:00Z"));
    private readonly DeviceSecrets _secrets = DeviceSecrets.Generate();
    private readonly Ed25519KeyPair _identity = Ed25519KeyPair.Generate();
    private readonly Ed25519KeyPair _otherIdentity = Ed25519KeyPair.Generate();

    // The existing device E, already in the account.
    private readonly DeviceSecrets _existing = DeviceSecrets.Generate();
    private readonly List<DevicePair> _completed = [];
    private readonly PairOffer _offer;
    private readonly JoinSession _session;

    public JoinSessionTests()
    {
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(_secrets.EndpointSeed);
        using Ed25519KeyPair signing = Ed25519KeyPair.FromSeed(_secrets.SigningSeed);
        _offer = PairOffer.Create("Laptop", new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), new KemKey(X25519.PublicKeyFromSecret(_secrets.KemSecret)), [], _clock.Now);
        _session = new JoinSession(_offer, _secrets, _clock, (pair, _) =>
        {
            _completed.Add(pair);
            return Task.FromResult<string?>(null);
        }, TimeSpan.FromMilliseconds(100));
    }

    private IdentityKey Identity => new(_identity.PublicKey);

    private EndpointKey ExistingEndpoint => Entry(_existing, Identity, DeviceRole.Full).Endpoint;

    public void Dispose()
    {
        _secrets.Dispose();
        _identity.Dispose();
        _otherIdentity.Dispose();
        _existing.Dispose();
    }

    [Fact]
    public async Task TheClaimComesOnlyAfterTheUserConfirmedAndThenThePairIsTaken()
    {
        IdentityKey? claimed = null;
        _session.Claimed += (_, identity) => claimed = identity;
        Assert.False(_session.Decide(true)); // nothing scanned yet

        JsonObject waiting = await SendAsync(new DeviceClaimRequest(_offer.Token, Identity).ToBytes());
        Assert.Equal((ErrorCodes.NotAllowed, Identity), (Message.ReadError(waiting).Code, claimed));
        Assert.Equal(_offer.ConfirmationCodeFor(Identity), _session.Code);

        // DEVICE_PAIR before the confirmation is refused.
        Assert.Equal(ErrorCodes.NotAllowed, Message.ReadError(await SendAsync(Pair(DeviceRole.Full).ToBytes())).Code);

        Assert.True(_session.Decide(true));
        Assert.False(_session.Decide(true)); // once
        JsonObject reply = await SendAsync(new DeviceClaimRequest(_offer.Token, Identity).ToBytes());
        Assert.True(DeviceClaimReply.TryRead(reply, out DeviceClaimReply? claim, out string? error), error);
        Assert.True(claim.Claim.Verify(Identity, _offer.Endpoint, _offer.Signing, _offer.Kem));

        JsonObject ack = await SendAsync(Pair(DeviceRole.Node).ToBytes());
        Assert.Equal(MessageTypes.PairAck, ack.GetString("type"));
        Assert.Equal(DeviceRole.Node, Assert.Single(_completed).Role);

        // The token is spent.
        Assert.Equal(ErrorCodes.InvalidToken, Message.ReadError(await SendAsync(Pair(DeviceRole.Node).ToBytes())).Code);
        Assert.Single(_completed);
    }

    [Fact]
    public async Task OneIdentityPerTokenAndARefusalWithdrawsIt()
    {
        await SendAsync(new DeviceClaimRequest(_offer.Token, new IdentityKey(_otherIdentity.PublicKey)).ToBytes());
        JsonObject second = await SendAsync(new DeviceClaimRequest(_offer.Token, Identity).ToBytes());
        Assert.Equal(ErrorCodes.InvalidToken, Message.ReadError(second).Code);
        Assert.Equal(new IdentityKey(_otherIdentity.PublicKey), _session.ClaimedBy);

        Assert.True(_session.Decide(false));
        JsonObject refused = await SendAsync(new DeviceClaimRequest(_offer.Token, new IdentityKey(_otherIdentity.PublicKey)).ToBytes());
        Assert.Equal(ErrorCodes.InvalidToken, Message.ReadError(refused).Code);
    }

    [Fact]
    public async Task AWrongOrExpiredTokenIsRefused()
    {
        byte[] wrong = new byte[16];
        Assert.Equal(ErrorCodes.InvalidToken, Message.ReadError(await SendAsync(new DeviceClaimRequest(wrong, Identity).ToBytes())).Code);
        Assert.Null(_session.ClaimedBy);

        _clock.Now = _offer.Expires;
        Assert.Equal(ErrorCodes.ExpiredToken, Message.ReadError(await SendAsync(new DeviceClaimRequest(_offer.Token, Identity).ToBytes())).Code);

        _session.Close();
        Assert.Equal(ErrorCodes.InvalidToken, Message.ReadError(await SendAsync(new DeviceClaimRequest(_offer.Token, Identity).ToBytes())).Code);
    }

    public static TheoryData<string> BadPairs() => ["sender not listed", "this device not listed", "other keys for this endpoint", "role differs", "storage", "another identity"];

    [Theory]
    [MemberData(nameof(BadPairs))]
    public async Task ABadPairIsRefusedAndNothingIsStored(string why)
    {
        await ConfirmAsync();
        DeviceEntry existing = Entry(_existing, Identity, DeviceRole.Full);
        EndpointKey from = existing.Endpoint;
        byte[] message;
        using DeviceSecrets stranger = DeviceSecrets.Generate();
        switch (why)
        {
            case "sender not listed":
                from = Entry(stranger, Identity, DeviceRole.Full).Endpoint;
                message = Pair(DeviceRole.Full).ToBytes();
                break;
            case "this device not listed":
                message = new DevicePair(_offer.Token, Identity, List(_identity, existing), DeviceRole.Full, null).ToBytes();
                break;
            case "other keys for this endpoint":
                // This device's endpoint, but another signing and KEM key (a list made from another offer's keys).
                DeviceEntry impostor = Entry(_secrets, Identity, DeviceRole.Full, stranger);
                message = new DevicePair(_offer.Token, Identity, List(_identity, existing, impostor), DeviceRole.Full, null).ToBytes();
                break;
            case "role differs":
                message = (Pair(DeviceRole.Node) with { Role = DeviceRole.Full }).ToBytes();
                break;
            case "storage":
                // A storage device may join, but never with the identity key (SPEC §12, THREAT_MODEL A8).
                message = (Pair(DeviceRole.Storage) with { IdentitySeed = new byte[32] }).ToBytes();
                break;
            default:
                IdentityKey other = new(_otherIdentity.PublicKey);
                message = new DevicePair(_offer.Token, other, List(_otherIdentity, Entry(_existing, other, DeviceRole.Full), Entry(_secrets, other, DeviceRole.Full)), DeviceRole.Full, null).ToBytes();
                break;
        }

        JsonObject reply = await SendAsync(message, from);
        Assert.Equal(MessageTypes.Error, reply.GetString("type"));
        Assert.Empty(_completed);
    }

    [Fact]
    public async Task OtherMessagesAndGarbageGetNoAnswer()
    {
        Assert.Null(await _session.HandleAsync(new IncomingRequest(ExistingEndpoint, true, Message.Write(MessageTypes.HeadsQuery)), TestContext.Current.CancellationToken));
        Assert.Null(await _session.HandleAsync(new IncomingRequest(ExistingEndpoint, true, "not json"u8.ToArray()), TestContext.Current.CancellationToken));
    }

    private async Task ConfirmAsync()
    {
        await SendAsync(new DeviceClaimRequest(_offer.Token, Identity).ToBytes());
        Assert.True(_session.Decide(true));
    }

    private async Task<JsonObject> SendAsync(byte[] message, EndpointKey? from = null)
    {
        byte[]? reply = await _session.HandleAsync(new IncomingRequest(from ?? ExistingEndpoint, true, message), TestContext.Current.CancellationToken);
        Assert.NotNull(reply);
        Assert.True(Message.TryParse(reply, out JsonObject? parsed, out _, out string? error), error);
        return parsed;
    }

    private DevicePair Pair(DeviceRole role)
    {
        return new DevicePair(_offer.Token, Identity, List(_identity, Entry(_existing, Identity, DeviceRole.Full), Entry(_secrets, Identity, role)), role, null);
    }

    private static DeviceList List(Ed25519KeyPair identity, params DeviceEntry[] devices)
    {
        return DeviceList.Create(identity, 2, devices[0].Endpoint, [], devices);
    }

    private static DeviceEntry Entry(DeviceSecrets device, IdentityKey identity, DeviceRole role, DeviceSecrets? otherKeys = null)
    {
        using Ed25519KeyPair endpoint = Ed25519KeyPair.FromSeed(device.EndpointSeed);
        using Ed25519KeyPair signing = Ed25519KeyPair.FromSeed((otherKeys ?? device).SigningSeed);
        KemKey kem = new(X25519.PublicKeyFromSecret((otherKeys ?? device).KemSecret));
        return new DeviceEntry("device", new EndpointKey(endpoint.PublicKey), new SigningKey(signing.PublicKey), kem, role, DateTimeOffset.UnixEpoch, DeviceClaim.Create(identity, endpoint, signing, kem), null);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
