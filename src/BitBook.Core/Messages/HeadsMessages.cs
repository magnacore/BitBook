// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;

namespace BitBook.Core.Messages;

/// <summary>
/// <c>HEADS_QUERY</c> (SPEC §9.3): the latest heads of an owner's feeds. <see cref="Feeds"/> <see langword="null"/>
/// asks for every feed of the owner the responder may serve to the requester.
/// </summary>
/// <param name="Owner">The feed owner.</param>
/// <param name="Feeds">Feed IDs, or <see langword="null"/> for all.</param>
public sealed record HeadsQuery(IdentityKey Owner, IReadOnlyList<Key32>? Feeds)
{
    /// <summary>The message type.</summary>
    public const string Type = "HEADS_QUERY";

    /// <summary>
    /// The sender has something the receiver can't have heard of by gossip (a feed that's new to it, or one that moved to
    /// another topic), so the receiver asks the sender for its heads now (SPEC 1.6 §9.4). Anything but <c>true</c> is no news.
    /// </summary>
    public bool News { get; init; }

    private const int MaxFeeds = Limits.FeedsPerOwner;

    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        List<KeyValuePair<string, JsonValue>> fields = [
            new("owner", new JsonString(Owner.ToString())),
            new("feeds", Feeds is null ? JsonNull.Instance : new JsonArray(Feeds.Select(f => (JsonValue)new JsonString(f.ToHex())))),
        ];
        if (News)
        {
            fields.Add(new("news", new JsonBool(true)));
        }

        return Message.Write(Type, fields);
    }

    /// <summary>Reads a <c>HEADS_QUERY</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out HeadsQuery? query, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        query = null;
        if (!IdentityKey.TryParse(message.GetString("owner"), out IdentityKey owner))
        {
            error = "owner must be an identity";
            return false;
        }

        bool news = message.TryGet("news", out JsonValue? flag) && flag is JsonBool { Value: true };
        if (!message.TryGet("feeds", out JsonValue? value) || value is JsonNull)
        {
            query = new HeadsQuery(owner, null) { News = news };
            error = null;
            return true;
        }

        if (value is not JsonArray list || list.Items.Count > MaxFeeds)
        {
            error = "feeds must be null or a list of feed IDs";
            return false;
        }

        List<Key32> feeds = [];
        foreach (JsonValue item in list.Items)
        {
            if (item is not JsonString s || !BatchParsing.TryHex32(s.Value, out Key32 feed))
            {
                error = "a feed ID is 64 lowercase hex characters";
                return false;
            }

            feeds.Add(feed);
        }

        query = new HeadsQuery(owner, feeds) { News = news };
        error = null;
        return true;
    }
}

/// <summary>One feed in a <c>HEADS</c> reply: its name, ID and every chain's latest head.</summary>
/// <param name="Name">The feed name.</param>
/// <param name="FeedId">The feed ID.</param>
/// <param name="Heads">The verified heads, one per chain.</param>
public sealed record FeedHeads(FeedName Name, Key32 FeedId, IReadOnlyList<Head> Heads);

/// <summary><c>HEADS</c> (SPEC §9.3): the answer to a <c>HEADS_QUERY</c>, only feeds the requester may read.</summary>
/// <param name="Feeds">The feeds.</param>
public sealed record HeadsReply(IReadOnlyList<FeedHeads> Feeds)
{
    /// <summary>The message type.</summary>
    public const string Type = "HEADS";

    /// <summary>
    /// Where the responder saw the query come from (<c>ip:port</c>, SPEC 1.3 §9.5): the asker's address as the internet
    /// sees it, when the query came over a direct path; otherwise <see langword="null"/>. Advisory: an invalid one is
    /// dropped on reading, never the reply.
    /// </summary>
    public string? Seen { get; init; }

    private const int MaxFeeds = Limits.FeedsPerOwner;
    private const int MaxHeadsPerFeed = Limits.ChainsPerFeed;

    /// <summary>The message bytes.</summary>
    public byte[] ToBytes()
    {
        List<KeyValuePair<string, JsonValue>> fields = [new("feeds", new JsonArray(Feeds.Select(f => (JsonValue)new JsonObject([
            new("name", new JsonString(f.Name.Name)),
            new("feed_id", new JsonString(f.FeedId.ToHex())),
            new("heads", new JsonArray(f.Heads.Select(h => StrictJson.Parse(h.StoredBytes)))),
        ]))))];
        if (Seen is not null)
        {
            fields.Add(new("seen", new JsonString(Seen)));
        }

        return Message.Write(Type, fields);
    }

    /// <summary>
    /// Reads and verifies a <c>HEADS</c> reply about <paramref name="owner"/>: every head's signature, and that each head
    /// belongs to the feed it's listed under, which must be <paramref name="owner"/>'s feed of that name (SPEC §8.4 step 1).
    /// </summary>
    public static bool TryRead(JsonObject message, IdentityKey owner, [NotNullWhen(true)] out HeadsReply? reply, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        reply = null;
        if (!message.TryGet("feeds", out JsonValue? value) || value is not JsonArray list || list.Items.Count > MaxFeeds)
        {
            error = "feeds must be a list";
            return false;
        }

        List<FeedHeads> feeds = [];
        foreach (JsonValue item in list.Items)
        {
            if (item is not JsonObject entry || !FeedName.TryParse(entry.GetString("name"), out FeedName? name) || !BatchParsing.TryHex32(entry.GetString("feed_id"), out Key32 feedId)
                || !entry.TryGet("heads", out JsonValue? headsValue) || headsValue is not JsonArray heads || heads.Items.Count > MaxHeadsPerFeed)
            {
                error = "a feed entry is { name, feed_id, heads }";
                return false;
            }

            if (name.FeedId(owner) != feedId)
            {
                error = $"{name.Name} isn't the owner's feed with that ID";
                return false;
            }

            List<Head> parsed = [];
            foreach (JsonValue headValue in heads.Items)
            {
                if (headValue is not JsonObject head)
                {
                    error = "a head must be a head object";
                    return false;
                }

                if (!Head.TryParse(Jcs.SerializeUtf8(head), out Head? h, out error))
                {
                    return false;
                }

                if (h.Feed != feedId || h.Owner != owner)
                {
                    error = "a head belongs to another feed";
                    return false;
                }

                parsed.Add(h);
            }

            feeds.Add(new FeedHeads(name, feedId, parsed));
        }

        string? seen = message.GetString("seen");
        reply = new HeadsReply(feeds) { Seen = seen is not null && AddressRules.CheckAddress(seen) is null ? seen : null };
        error = null;
        return true;
    }
}
