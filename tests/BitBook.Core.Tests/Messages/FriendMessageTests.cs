// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Messages;
using BitBook.Core.Records;
using Record = BitBook.Core.Records.Record;

namespace BitBook.Core.Tests.Messages;

/// <summary>The friend messages of SPEC §9.3, built from the vector files (Alice's devices and profile).</summary>
public sealed class FriendMessageTests
{
    private static readonly DeviceList AliceDevices = Devices("files/a-devices-2.json");
    private static readonly DeviceList BobDevices = Devices("files/b-devices-1.json");
    private static readonly ProfileRecord AliceProfile = Profile();
    private static readonly Introduction Alice = new(AliceDevices, AliceProfile);
    private static readonly byte[] Token = [.. Enumerable.Range(1, 16).Select(i => (byte)i)];

    [Fact]
    public void ARequestRoundTripsAndBindsOnlyItsOwnDevices()
    {
        FriendRequest request = new(Token, Alice, new Uri("https://relay.example.org"), ["192.168.1.20:41641", "[2001:db8::7]:41641"]);
        byte[] bytes = request.ToBytes();
        Assert.True(Message.TryParse(bytes, out JsonObject? message, out string? type, out string? error), error);
        Assert.Equal(MessageTypes.FriendRequest, type);
        Assert.True(FriendRequest.TryRead(message, out FriendRequest? read, out error), error);

        Assert.Equal(Token, read.Token.ToArray());
        Assert.Equal(AliceDevices.StoredBytes.ToArray(), read.From.Devices.StoredBytes.ToArray());
        Assert.Equal(AliceProfile.Name, read.From.Profile.Name);
        Assert.Equal(request.Relay, read.Relay);
        Assert.Equal(request.Addresses, read.Addresses);
        Assert.Equal(bytes, read.ToBytes());
        Assert.Equal(bytes, Jcs.SerializeUtf8(request.ToJson()));

        Assert.True(read.From.IsSentBy(AliceDevices.Devices[0].Endpoint));
        Assert.False(read.From.IsSentBy(BobDevices.Devices[0].Endpoint));
    }

    [Fact]
    public void RelayAndAddressesAreOptionalAndUnknownFieldsIgnored()
    {
        JsonObject message = new FriendRequest(Token, Alice, null, []).ToJson().Without("addrs").Without("relay").With("future", new JsonString("ignored"));
        Assert.True(FriendRequest.TryRead(message, out FriendRequest? read, out string? error), error);
        Assert.Null(read.Relay);
        Assert.Empty(read.Addresses);
    }

    [Fact]
    public void AcceptAckAndRejectRoundTrip()
    {
        FriendAccept accept = new(Alice, ["main", "aud-close"], null);
        Assert.True(Message.TryParse(accept.ToBytes(), out JsonObject? message, out string? type, out string? error), error);
        Assert.Equal(MessageTypes.FriendAccept, type);
        Assert.True(FriendAccept.TryRead(message, out FriendAccept? readAccept, out error), error);
        Assert.Equal(accept.Audiences, readAccept.Audiences);
        Assert.Equal(accept.ToBytes(), readAccept.ToBytes());

        FriendAcceptAck ack = new(["main"], new Uri("https://relay.example.org"));
        Assert.True(Message.TryParse(ack.ToBytes(), out message, out _, out error), error);
        Assert.True(FriendAcceptAck.TryRead(message, out FriendAcceptAck? readAck, out error), error);
        Assert.Equal((ack.Audiences.Single(), ack.Relay), (readAck.Audiences.Single(), readAck.Relay));

        FriendReject reject = new(AliceDevices);
        Assert.True(Message.TryParse(reject.ToBytes(), out message, out _, out error), error);
        Assert.True(FriendReject.TryRead(message, out FriendReject? readReject, out error), error);
        Assert.True(readReject.IsSentBy(AliceDevices.Devices[0].Endpoint));
        Assert.False(readReject.IsSentBy(BobDevices.Devices[0].Endpoint));
    }

    [Fact]
    public void AnAnnouncementAndTheCurrentListRoundTripAndAreVerified()
    {
        Assert.True(Message.TryParse(new DeviceAnnounce(AliceDevices).ToBytes(), out JsonObject? message, out string? type, out string? error), error);
        Assert.Equal(MessageTypes.DeviceAnnounce, type);
        Assert.True(DeviceAnnounce.TryRead(message, out DeviceAnnounce? announce, out error), error);
        Assert.Equal(AliceDevices.StoredBytes.ToArray(), announce.Devices.StoredBytes.ToArray());

        Assert.True(Message.TryParse(new DevicesCurrent(BobDevices).ToBytes(), out message, out type, out error), error);
        Assert.Equal(MessageTypes.DevicesCurrent, type);
        Assert.True(DevicesCurrent.TryRead(message, out DevicesCurrent? current, out error), error);
        Assert.Equal(BobDevices.Seq, current.Devices.Seq);

        // A list whose signature fails is refused (the seq changed after signing).
        JsonObject devices = (JsonObject)StrictJson.Parse(AliceDevices.StoredBytes.Span);
        Assert.False(DeviceAnnounce.TryRead(new JsonObject([new("devices", devices.With("seq", new JsonInt(99)))]), out _, out _));
        Assert.False(DevicesCurrent.TryRead(new JsonObject([]), out _, out _));
    }

    public static TheoryData<string> BadRequests() =>
    [
        "short token", "no token", "tampered devices", "devices of another identity", "no profile", "not a profile",
        "http relay", "relay with query", "too many addresses", "an address without port", "addrs not a list",
    ];

    [Theory]
    [MemberData(nameof(BadRequests))]
    public void ABadRequestIsRefused(string what)
    {
        JsonObject good = new FriendRequest(Token, Alice, null, []).ToJson();
        JsonObject devices = (JsonObject)good.Members.Single(m => m.Key == "devices").Value;
        JsonObject bad = what switch
        {
            "short token" => good.With("token", new JsonString(Base64Url.Encode(Token.AsSpan(0, 15)))),
            "no token" => good.Without("token"),
            "tampered devices" => good.With("devices", devices.With("seq", new JsonInt(7))),
            "devices of another identity" => good.With("devices", StrictJson.Parse(BobDevices.StoredBytes.Span)),
            "no profile" => good.Without("profile"),
            "not a profile" => good.With("profile", new JsonString(Encoding.UTF8.GetString(TestVectors.Bytes("files/a-post-1.md")))),
            "http relay" => good.With("relay", new JsonString("http://relay.example.org")),
            "relay with query" => good.With("relay", new JsonString("https://relay.example.org/?x=1")),
            "too many addresses" => good.With("addrs", new JsonArray(Enumerable.Range(1, 17).Select(i => (JsonValue)new JsonString($"10.0.0.{i}:4000")))),
            "an address without port" => good.With("addrs", new JsonArray([new JsonString("10.0.0.1")])),
            "addrs not a list" => good.With("addrs", new JsonString("10.0.0.1:4000")),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
        Assert.False(FriendRequest.TryRead(bad, out _, out string? error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("[\"main\",\"main\"]")]
    [InlineData("[\"self\"]")]
    [InlineData("[\"Main\"]")]
    [InlineData("\"main\"")]
    [InlineData("[1]")]
    public void AudiencesAreDistinctReadableFeeds(string audiences)
    {
        JsonObject message = (JsonObject)StrictJson.Parse(Encoding.UTF8.GetBytes($$"""{"type":"FRIEND_ACCEPT_ACK","audiences":{{audiences}},"relay":null}"""));
        Assert.False(FriendAcceptAck.TryRead(message, out _, out _));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{\"type\":1}")]
    [InlineData("{\"type\":\"\"}")]
    [InlineData("{\"kind\":\"OK\"}")]
    [InlineData("{\"type\":\"OK\",\"type\":\"OK\"}")]
    [InlineData("not json")]
    public void TheEnvelopeIsAnObjectWithAType(string text)
    {
        Assert.False(Message.TryParse(Encoding.UTF8.GetBytes(text), out _, out _, out string? error));
        Assert.NotNull(error);
    }

    [Fact]
    public void MessagesAreAtMostOneMebibyte()
    {
        byte[] huge = Encoding.UTF8.GetBytes($$"""{"type":"OK","pad":"{{new string('x', Limits.MessageBytes)}}"}""");
        Assert.False(Message.TryParse(huge, out _, out _, out _));
        Assert.True(Message.TryParse(Message.Write(MessageTypes.Ok), out _, out string? type, out _));
        Assert.Equal(MessageTypes.Ok, type);
    }

    [Fact]
    public void ErrorsCarryACodeAndAMessage()
    {
        Assert.True(Message.TryParse(Message.Error(ErrorCodes.InvalidToken, "no such invite"), out JsonObject? message, out string? type, out _));
        Assert.Equal(MessageTypes.Error, type);
        Assert.Equal((ErrorCodes.InvalidToken, "no such invite"), Message.ReadError(message));
        Assert.Equal((string.Empty, string.Empty), Message.ReadError(new JsonObject([])));
    }

    [Fact]
    public void StrangersMayOnlyIntroduceThemselvesOrPair()
    {
        Assert.Contains(MessageTypes.FriendRequest, MessageTypes.StrangerAllowed);
        Assert.Contains(MessageTypes.FriendAccept, MessageTypes.StrangerAllowed);
        Assert.DoesNotContain(MessageTypes.Unfriend, MessageTypes.StrangerAllowed);
        Assert.DoesNotContain(MessageTypes.HeadsQuery, MessageTypes.StrangerAllowed);
    }

    [Fact]
    public void MutatedMessagesNeverThrow()
    {
        Random random = new(26);
        byte[] seed = new FriendAccept(Alice, ["main"], null).ToBytes();
        for (int i = 0; i < 2000; i++)
        {
            byte[] mutated = (byte[])seed.Clone();
            for (int j = 0; j < 1 + random.Next(4); j++)
            {
                mutated[random.Next(mutated.Length)] = (byte)random.Next(256);
            }

            if (Message.TryParse(mutated, out JsonObject? message, out _, out _))
            {
                _ = FriendAccept.TryRead(message, out _, out _);
                _ = FriendRequest.TryRead(message, out _, out _);
                _ = FriendReject.TryRead(message, out _, out _);
                _ = FriendAcceptAck.TryRead(message, out _, out _);
            }
        }
    }

    private static DeviceList Devices(string file)
    {
        Assert.True(DeviceList.TryParse(TestVectors.Bytes(file), out DeviceList? list, out string? error), error);
        return list;
    }

    private static ProfileRecord Profile()
    {
        Assert.True(RecordReader.TryRead(TestVectors.Bytes("files/a-profile-1.md"), out Record? record, out string? error), error);
        return (ProfileRecord)record;
    }
}
