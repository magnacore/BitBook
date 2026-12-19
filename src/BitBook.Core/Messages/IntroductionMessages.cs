// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Core.Messages;

/// <summary>
/// <c>INTRODUCE</c> (SPEC 1.3 §9.5): a device asks a device of a mutual friend to introduce it to
/// <paramref name="Identity"/>, whose devices it can't reach.
/// </summary>
/// <param name="Identity">The friend to be introduced to.</param>
public sealed record IntroduceRequest(IdentityKey Identity)
{
    /// <summary>The message type.</summary>
    public const string Type = "INTRODUCE";

    /// <summary>The message bytes.</summary>
    public byte[] ToBytes() => Message.Write(Type, [new("identity", new JsonString(Identity.ToString()))]);

    /// <summary>Reads an <c>INTRODUCE</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out IntroduceRequest? introduce, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        introduce = null;
        if (!IdentityKey.TryParse(message.GetString("identity"), out IdentityKey identity))
        {
            error = "identity must be an identity";
            return false;
        }

        introduce = new IntroduceRequest(identity);
        error = null;
        return true;
    }
}

/// <summary>
/// <c>INTRODUCED</c> (SPEC 1.3 §9.5): the introducer's answer: where it sees each of the friend's devices that accepted
/// (empty when none did).
/// </summary>
/// <param name="Addresses">At most 16 <c>ip:port</c> addresses.</param>
public sealed record IntroducedReply(IReadOnlyList<string> Addresses)
{
    /// <summary>The message type.</summary>
    public const string Type = "INTRODUCED";

    /// <summary>The message bytes.</summary>
    public byte[] ToBytes() => Message.Write(Type, [new("addrs", new JsonArray(Addresses.Select(a => (JsonValue)new JsonString(a))))]);

    /// <summary>Reads an <c>INTRODUCED</c>: every address must be <c>ip:port</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out IntroducedReply? introduced, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        introduced = null;
        if (!message.TryGet("addrs", out JsonValue? value) || value is not JsonArray list || list.Items.Count > AddressRules.MaxAddresses)
        {
            error = $"addrs must be a list of at most {AddressRules.MaxAddresses} addresses";
            return false;
        }

        List<string> addresses = [];
        foreach (JsonValue item in list.Items)
        {
            if (item is not JsonString s)
            {
                error = "an address must be a string";
                return false;
            }

            if (AddressRules.CheckAddress(s.Value) is string bad)
            {
                error = bad;
                return false;
            }

            addresses.Add(s.Value);
        }

        introduced = new IntroducedReply(addresses);
        error = null;
        return true;
    }
}

/// <summary>
/// <c>INTRODUCTION</c> (SPEC 1.3 §9.5): the introducer tells a friend's device that <paramref name="Identity"/>'s device
/// <paramref name="Endpoint"/> wants to reach it, and where the introducer sees that device.
/// </summary>
/// <param name="Identity">Who asked.</param>
/// <param name="Endpoint">From which device.</param>
/// <param name="Address">Where the introducer sees that device (<c>ip:port</c>).</param>
public sealed record IntroductionNotice(IdentityKey Identity, EndpointKey Endpoint, string Address)
{
    /// <summary>The message type.</summary>
    public const string Type = "INTRODUCTION";

    /// <summary>The message bytes.</summary>
    public byte[] ToBytes() => Message.Write(Type, [
        new("identity", new JsonString(Identity.ToString())),
        new("endpoint", new JsonString(Endpoint.ToString())),
        new("addr", new JsonString(Address)),
    ]);

    /// <summary>Reads an <c>INTRODUCTION</c>.</summary>
    public static bool TryRead(JsonObject message, [NotNullWhen(true)] out IntroductionNotice? introduction, [NotNullWhen(false)] out string? error)
    {
        ArgumentNullException.ThrowIfNull(message);
        introduction = null;
        if (!IdentityKey.TryParse(message.GetString("identity"), out IdentityKey identity))
        {
            error = "identity must be an identity";
            return false;
        }

        if (!EndpointKey.TryParse(message.GetString("endpoint"), out EndpointKey endpoint))
        {
            error = "endpoint must be an endpoint key";
            return false;
        }

        string? address = message.GetString("addr");
        if (address is null)
        {
            error = "addr is missing";
            return false;
        }

        if (AddressRules.CheckAddress(address) is string bad)
        {
            error = bad;
            return false;
        }

        introduction = new IntroductionNotice(identity, endpoint, address);
        error = null;
        return true;
    }
}
