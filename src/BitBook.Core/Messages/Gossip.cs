// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Manifests;

namespace BitBook.Core.Messages;

/// <summary>Feed gossip (SPEC §9.4).</summary>
public static class GossipTopic
{
    /// <summary>
    /// <c>topic_id = BLAKE3.derive_key("bitbook/v1/gossip-topic", feed_id || topic_key)</c>: only those who can read the
    /// feed's <c>audience.json</c> can compute it.
    /// </summary>
    public static Key32 Id(Key32 feedId, Key32 topicKey)
    {
        return Hashing.DeriveKey(DomainTags.GossipTopic, [.. feedId.Span, .. topicKey.Span]);
    }
}

/// <summary><c>HEAD_ANNOUNCE</c> (SPEC §9.4): a chain's new head, at most 4 KiB. The head is verified on reading.</summary>
/// <param name="Head">The verified head.</param>
public sealed record HeadAnnounce(Head Head)
{
    /// <summary>The message type.</summary>
    public const string Type = "HEAD_ANNOUNCE";

    /// <summary>The message bytes.</summary>
    /// <exception cref="InvalidOperationException">The message would exceed 4 KiB (a head never does).</exception>
    public byte[] ToBytes()
    {
        ArgumentNullException.ThrowIfNull(Head);
        byte[] bytes = Message.Write(Type, new KeyValuePair<string, JsonValue>("head", StrictJson.Parse(Head.StoredBytes)));
        return bytes.Length <= Limits.GossipMessageBytes ? bytes : throw new InvalidOperationException("A HEAD_ANNOUNCE is at most 4 KiB.");
    }

    /// <summary>Parses and verifies a gossip message. It never throws on hostile input.</summary>
    public static bool TryParse(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out HeadAnnounce? announce, [NotNullWhen(false)] out string? error)
    {
        announce = null;
        if (bytes.Length > Limits.GossipMessageBytes)
        {
            error = "a gossip message is at most 4 KiB";
            return false;
        }

        if (!Message.TryParse(bytes, out JsonObject? message, out string? type, out error))
        {
            return false;
        }

        if (type != Type || !message.TryGet("head", out JsonValue? value) || value is not JsonObject head)
        {
            error = "not a HEAD_ANNOUNCE with a head";
            return false;
        }

        if (!Head.TryParse(Jcs.SerializeUtf8(head), out Head? parsed, out error))
        {
            return false;
        }

        announce = new HeadAnnounce(parsed);
        return true;
    }
}
