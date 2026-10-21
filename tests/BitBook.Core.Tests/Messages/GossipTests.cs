// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;

namespace BitBook.Core.Tests.Messages;

/// <summary>Gossip topics and <c>HEAD_ANNOUNCE</c> (SPEC §9.4).</summary>
public sealed class GossipTests
{
    [Fact]
    public void TopicIdsMatchTheVectors()
    {
        foreach (JsonElement c in TestVectors.Json("derive.json").GetProperty("topic_ids").EnumerateArray())
        {
            byte[] input = c.Hex("input_hex");
            Key32 feed = new(input.AsSpan(0, 32));
            Key32 topicKey = new(Base64Url.Decode(c.Str("topic_key_b64u")));
            Assert.Equal(c.Str("output_hex"), GossipTopic.Id(feed, topicKey).ToHex());
        }
    }

    [Fact]
    public void AnAnnouncedHeadRoundTripsVerified()
    {
        Assert.True(Head.TryParse(TestVectors.Bytes("files/a-main-laptop-head.json"), out Head? head, out string? error), error);
        byte[] bytes = new HeadAnnounce(head).ToBytes();
        Assert.True(bytes.Length <= Limits.GossipMessageBytes);
        Assert.True(HeadAnnounce.TryParse(bytes, out HeadAnnounce? announce, out error), error);
        Assert.Equal(head.StoredBytes, announce.Head.StoredBytes);
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("wrong type")]
    [InlineData("no head")]
    [InlineData("too large")]
    [InlineData("not json")]
    public void BadAnnouncementsAreRefused(string what)
    {
        Assert.True(Head.TryParse(TestVectors.Bytes("files/a-main-laptop-head.json"), out Head? head, out _));
        JsonObject good = (JsonObject)StrictJson.Parse(new HeadAnnounce(head).ToBytes());
        JsonObject headObject = (JsonObject)good.Members.Single(m => m.Key == "head").Value;
        byte[] bytes = what switch
        {
            "tampered" => Jcs.SerializeUtf8(good.With("head", headObject.With("seq", new JsonInt(99)))),
            "wrong type" => Jcs.SerializeUtf8(good.With("type", new JsonString("HEADS"))),
            "no head" => Jcs.SerializeUtf8(good.Without("head")),
            "too large" => Jcs.SerializeUtf8(good.With("pad", new JsonString(new string('x', Limits.GossipMessageBytes)))),
            "not json" => Encoding.UTF8.GetBytes("{"),
            _ => throw new ArgumentOutOfRangeException(nameof(what)),
        };
        Assert.False(HeadAnnounce.TryParse(bytes, out _, out string? error));
        Assert.NotNull(error);
    }
}
