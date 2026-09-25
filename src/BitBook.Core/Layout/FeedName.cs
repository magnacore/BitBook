// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.RegularExpressions;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;

namespace BitBook.Core.Layout;

/// <summary>The kinds of feed (SPEC §5.1, §12.4).</summary>
public enum FeedKind
{
    /// <summary><c>main</c>: all accepted friends.</summary>
    Main,

    /// <summary><c>aud-&lt;name&gt;</c>: a chosen subset of friends.</summary>
    Audience,

    /// <summary><c>chat-&lt;recipient&gt;</c>: a chat outbox to one friend.</summary>
    ChatOutbox,

    /// <summary><c>self</c>: the owner's own devices only.</summary>
    Self,

    /// <summary><c>mirror-&lt;feed&gt;-&lt;epoch&gt;</c>: ciphertext for storage nodes.</summary>
    Mirror,
}

/// <summary>A validated feed name (SPEC §5.1).</summary>
public sealed partial record FeedName
{
    private FeedName(string name, FeedKind kind, IdentityKey? recipient, string? mirroredFeed, long? epoch)
    {
        Name = name;
        Kind = kind;
        Recipient = recipient;
        MirroredFeed = mirroredFeed;
        Epoch = epoch;
    }

    /// <summary>The main feed.</summary>
    public static FeedName Main { get; } = new("main", FeedKind.Main, null, null, null);

    /// <summary>The self feed.</summary>
    public static FeedName Self { get; } = new("self", FeedKind.Self, null, null, null);

    /// <summary>The name as written.</summary>
    public string Name { get; }

    /// <summary>The kind.</summary>
    public FeedKind Kind { get; }

    /// <summary>The recipient of a chat outbox.</summary>
    public IdentityKey? Recipient { get; }

    /// <summary>The feed a mirror feed mirrors (<c>main</c> or <c>aud-*</c>).</summary>
    public string? MirroredFeed { get; }

    /// <summary>The epoch of a mirror feed.</summary>
    public long? Epoch { get; }

    /// <summary>The feed ID: <c>derive_key("bitbook/v1/feed-id", owner || UTF-8(name))</c> (SPEC §5.1).</summary>
    public Key32 FeedId(IdentityKey owner)
    {
        return Hashing.DeriveKey(DomainTags.FeedId, [.. owner.Key.Span, .. System.Text.Encoding.UTF8.GetBytes(Name)]);
    }

    /// <summary>The chat outbox to a recipient.</summary>
    public static FeedName ChatTo(IdentityKey recipient)
    {
        return new FeedName($"chat-{recipient}", FeedKind.ChatOutbox, recipient, null, null);
    }

    /// <summary>An audience feed.</summary>
    /// <exception cref="ArgumentException">The name doesn't match <c>[a-z0-9-]{1,32}</c>.</exception>
    public static FeedName AudienceOf(string name)
    {
        return TryParse($"aud-{name}", out FeedName? feed) && feed.Kind == FeedKind.Audience ? feed : throw new ArgumentException("An audience name is [a-z0-9-]{1,32}.", nameof(name));
    }

    /// <summary>Parses a feed name strictly.</summary>
    public static bool TryParse([NotNullWhen(true)] string? text, [NotNullWhen(true)] out FeedName? feed)
    {
        feed = null;
        switch (text)
        {
            case null:
                return false;
            case "main":
                feed = Main;
                return true;
            case "self":
                feed = Self;
                return true;
        }

        if (AudiencePattern().IsMatch(text))
        {
            feed = new FeedName(text, FeedKind.Audience, null, null, null);
            return true;
        }

        if (text.StartsWith("chat-", StringComparison.Ordinal) && IdentityKey.TryParse(text["chat-".Length..], out IdentityKey recipient))
        {
            feed = new FeedName(text, FeedKind.ChatOutbox, recipient, null, null);
            return true;
        }

        Match mirror = MirrorPattern().Match(text);
        if (mirror.Success && long.TryParse(mirror.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long epoch) && epoch >= 1)
        {
            feed = new FeedName(text, FeedKind.Mirror, null, mirror.Groups[1].Value, epoch);
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return Name;
    }

    [GeneratedRegex("^aud-[a-z0-9-]{1,32}$", RegexOptions.CultureInvariant)]
    private static partial Regex AudiencePattern();

    [GeneratedRegex("^mirror-(main|aud-[a-z0-9-]{1,32})-([1-9][0-9]*)$", RegexOptions.CultureInvariant)]
    private static partial Regex MirrorPattern();
}
