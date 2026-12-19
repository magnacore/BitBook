// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Messages;

namespace BitBook.Core.Tests.Messages;

/// <summary><c>INTRODUCE</c>, <c>INTRODUCED</c> and <c>INTRODUCTION</c> (SPEC 1.3 §9.5): strict, and only real addresses.</summary>
public sealed class IntroductionMessageTests
{
    private static readonly IdentityKey Alice = new(new Key32(Key()));
    private static readonly EndpointKey AliceLaptop = new(new Key32(Key()));

    [Fact]
    public void TheyRoundTrip()
    {
        Assert.Equal(new IntroduceRequest(Alice), Read<IntroduceRequest>(new IntroduceRequest(Alice).ToBytes(), IntroduceRequest.Type, IntroduceRequest.TryRead));
        IntroducedReply introduced = Read<IntroducedReply>(new IntroducedReply(["203.0.113.7:41641", "[2001:db8::7]:41641"]).ToBytes(), IntroducedReply.Type, IntroducedReply.TryRead);
        Assert.Equal(["203.0.113.7:41641", "[2001:db8::7]:41641"], introduced.Addresses);
        Assert.Empty(Read<IntroducedReply>(new IntroducedReply([]).ToBytes(), IntroducedReply.Type, IntroducedReply.TryRead).Addresses);
        Assert.Equal(new IntroductionNotice(Alice, AliceLaptop, "198.51.100.2:5000"), Read<IntroductionNotice>(new IntroductionNotice(Alice, AliceLaptop, "198.51.100.2:5000").ToBytes(), IntroductionNotice.Type, IntroductionNotice.TryRead));
    }

    [Theory]
    [InlineData("{\"type\":\"INTRODUCE\"}")]
    [InlineData("{\"type\":\"INTRODUCE\",\"identity\":\"bb1nope\"}")]
    public void BadIntroducesAreRefused(string text) => Assert.False(IntroduceRequest.TryRead(Parse(text), out _, out _));

    [Theory]
    [InlineData("{\"type\":\"INTRODUCED\"}")]
    [InlineData("{\"type\":\"INTRODUCED\",\"addrs\":\"1.2.3.4:5\"}")]
    [InlineData("{\"type\":\"INTRODUCED\",\"addrs\":[\"example.org:80\"]}")]
    [InlineData("{\"type\":\"INTRODUCED\",\"addrs\":[\"1.2.3.4\"]}")]
    [InlineData("{\"type\":\"INTRODUCED\",\"addrs\":[\"1.2.3.4:0\"]}")]
    [InlineData("{\"type\":\"INTRODUCED\",\"addrs\":[5]}")]
    public void BadIntroducedAreRefused(string text) => Assert.False(IntroducedReply.TryRead(Parse(text), out _, out _));

    [Fact]
    public void AnIntroducedListsAtMostSixteenAddresses()
    {
        string many = string.Join(",", Enumerable.Range(1, 17).Select(i => $"\"10.0.0.{i}:4000\""));
        Assert.False(IntroducedReply.TryRead(Parse($"{{\"type\":\"INTRODUCED\",\"addrs\":[{many}]}}"), out _, out _));
    }

    [Theory]
    [InlineData("{\"type\":\"INTRODUCTION\",\"endpoint\":\"ENDPOINT\",\"addr\":\"1.2.3.4:5\"}")]
    [InlineData("{\"type\":\"INTRODUCTION\",\"identity\":\"IDENTITY\",\"addr\":\"1.2.3.4:5\"}")]
    [InlineData("{\"type\":\"INTRODUCTION\",\"identity\":\"IDENTITY\",\"endpoint\":\"ENDPOINT\"}")]
    [InlineData("{\"type\":\"INTRODUCTION\",\"identity\":\"IDENTITY\",\"endpoint\":\"ENDPOINT\",\"addr\":\"somewhere\"}")]
    [InlineData("{\"type\":\"INTRODUCTION\",\"identity\":\"ENDPOINT\",\"endpoint\":\"IDENTITY\",\"addr\":\"1.2.3.4:5\"}")]
    public void BadIntroductionsAreRefused(string text) => Assert.False(IntroductionNotice.TryRead(Parse(text), out _, out _));

    private delegate bool Reader<T>(JsonObject message, out T? value, out string? error);

    private static T Read<T>(byte[] bytes, string type, Reader<T> read)
    {
        Assert.True(Message.TryParse(bytes, out JsonObject? message, out string? actual, out _));
        Assert.Equal(type, actual);
        Assert.True(read(message, out T? value, out string? error), error);
        return value!;
    }

    private static byte[] Key()
    {
        using Ed25519KeyPair key = Ed25519KeyPair.Generate();
        return key.PublicKey.ToArray();
    }

    private static JsonObject Parse(string text) => (JsonObject)StrictJson.Parse(Encoding.UTF8.GetBytes(
        text.Replace("IDENTITY", Alice.ToString(), StringComparison.Ordinal).Replace("ENDPOINT", AliceLaptop.ToString(), StringComparison.Ordinal)));
}
