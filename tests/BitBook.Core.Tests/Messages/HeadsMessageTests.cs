// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.Messages;

namespace BitBook.Core.Tests.Messages;

/// <summary><c>HEADS_QUERY</c> and <c>HEADS</c> (SPEC §9.3), with the vector head of Alice's main feed.</summary>
public sealed class HeadsMessageTests
{
    private static readonly Head AliceMain = LoadHead("files/a-main-laptop-head.json");

    [Fact]
    public void QueriesRoundTripWithAndWithoutFeeds()
    {
        foreach (HeadsQuery query in new[] { new HeadsQuery(AliceMain.Owner, null), new HeadsQuery(AliceMain.Owner, [AliceMain.Feed, FeedName.Self.FeedId(AliceMain.Owner)]) })
        {
            Assert.True(Message.TryParse(query.ToBytes(), out JsonObject? message, out string? type, out _));
            Assert.Equal(HeadsQuery.Type, type);
            Assert.True(HeadsQuery.TryRead(message, out HeadsQuery? read, out string? error), error);
            Assert.Equal(query.Owner, read.Owner);
            Assert.Equal(query.Feeds, read.Feeds);
        }
    }

    /// <summary>SPEC 1.6 §9.3: <c>news</c> is optional, left out when there's none, and anything but <c>true</c> is none.</summary>
    [Theory]
    [InlineData(",\"news\":true", true)]
    [InlineData(",\"news\":false", false)]
    [InlineData(",\"news\":\"true\"", false)]
    [InlineData(",\"news\":1", false)]
    [InlineData("", false)]
    public void AQueryMayCarryNews(string field, bool expected)
    {
        JsonObject message = (JsonObject)StrictJson.Parse(Encoding.UTF8.GetBytes($"{{\"type\":\"HEADS_QUERY\",\"owner\":\"{AliceMain.Owner}\",\"feeds\":[]{field}}}"));
        Assert.True(HeadsQuery.TryRead(message, out HeadsQuery? read, out string? error), error);
        Assert.Equal(expected, read.News);
        Assert.Equal(expected, Encoding.UTF8.GetString(read.ToBytes()).Contains("\"news\":true", StringComparison.Ordinal));
        Assert.DoesNotContain("news", Encoding.UTF8.GetString((read with { News = false }).ToBytes()), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"type\":\"HEADS_QUERY\",\"owner\":\"bb1nope\",\"feeds\":null}")]
    [InlineData("{\"type\":\"HEADS_QUERY\",\"feeds\":null}")]
    [InlineData("{\"type\":\"HEADS_QUERY\",\"owner\":\"OWNER\",\"feeds\":\"all\"}")]
    [InlineData("{\"type\":\"HEADS_QUERY\",\"owner\":\"OWNER\",\"feeds\":[\"ABCD\"]}")]
    public void BadQueriesAreRefused(string text)
    {
        JsonObject message = (JsonObject)StrictJson.Parse(Encoding.UTF8.GetBytes(text.Replace("OWNER", AliceMain.Owner.ToString(), StringComparison.Ordinal)));
        Assert.False(HeadsQuery.TryRead(message, out _, out _));
    }

    [Fact]
    public void AReplyRoundTripsAndBindsHeadsToTheirFeed()
    {
        HeadsReply reply = new([new FeedHeads(FeedName.Main, AliceMain.Feed, [AliceMain])]);
        Assert.True(Message.TryParse(reply.ToBytes(), out JsonObject? message, out string? type, out _));
        Assert.Equal(HeadsReply.Type, type);
        Assert.True(HeadsReply.TryRead(message, AliceMain.Owner, out HeadsReply? read, out string? error), error);
        Assert.Equal(AliceMain.StoredBytes, Assert.Single(Assert.Single(read.Feeds).Heads).StoredBytes);

        // The same head listed under another feed name, or read as someone else's feed, is refused (SPEC §8.4).
        HeadsReply relabelled = new([new FeedHeads(FeedName.Self, FeedName.Self.FeedId(AliceMain.Owner), [AliceMain])]);
        Assert.True(Message.TryParse(relabelled.ToBytes(), out message, out _, out _));
        Assert.False(HeadsReply.TryRead(message, AliceMain.Owner, out _, out _));
        Assert.True(Message.TryParse(reply.ToBytes(), out message, out _, out _));
        IdentityKey bob = IdentityKey.Parse("bb10m3x6walthxjextjdzp6hh98wu0kl7fhrs3jtnw0qzsucrd6024se63uf4");
        Assert.False(HeadsReply.TryRead(message, bob, out _, out _));
    }

    [Fact]
    public void ATamperedHeadIsRefused()
    {
        JsonObject head = ((JsonObject)StrictJson.Parse(AliceMain.StoredBytes)).With("seq", new JsonInt(999));
        JsonObject message = (JsonObject)StrictJson.Parse(new HeadsReply([]).ToBytes());
        message = message.With("feeds", new JsonArray([new JsonObject([
            new("name", new JsonString("main")), new("feed_id", new JsonString(AliceMain.Feed.ToHex())), new("heads", new JsonArray([head])),
        ])]));
        Assert.False(HeadsReply.TryRead(message, AliceMain.Owner, out _, out string? error));
        Assert.NotNull(error);
    }

    private static Head LoadHead(string file)
    {
        Assert.True(Head.TryParse(TestVectors.Bytes(file), out Head? head, out string? error), error);
        return head;
    }
    [Fact]
    public void AReplyMayCarryWhereTheAskerWasSeen()
    {
        HeadsReply reply = new([new FeedHeads(FeedName.Main, AliceMain.Feed, [AliceMain])]) { Seen = "203.0.113.7:41641" };
        Assert.True(Message.TryParse(reply.ToBytes(), out JsonObject? message, out _, out _));
        Assert.True(HeadsReply.TryRead(message, AliceMain.Owner, out HeadsReply? read, out string? error), error);
        Assert.Equal("203.0.113.7:41641", read.Seen);

        // Without it (as before SPEC 1.3), and with one that isn't an address: the reply stands, the address is dropped.
        Assert.True(Message.TryParse(new HeadsReply([]).ToBytes(), out message, out _, out _));
        Assert.True(HeadsReply.TryRead(message, AliceMain.Owner, out read, out _));
        Assert.Null(read.Seen);
        JsonObject bogus = (JsonObject)StrictJson.Parse(Encoding.UTF8.GetBytes("{\"type\":\"HEADS\",\"feeds\":[],\"seen\":\"not an address\"}"));
        Assert.True(HeadsReply.TryRead(bogus, AliceMain.Owner, out read, out _));
        Assert.Null(read.Seen);
    }
}
