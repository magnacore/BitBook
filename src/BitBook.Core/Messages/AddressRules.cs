// SPDX-License-Identifier: GPL-3.0-or-later
using System.Net;

namespace BitBook.Core.Messages;

/// <summary>The address fields shared by invites and <c>bitbook/1</c> messages (SPEC §9.2, E8).</summary>
public static class AddressRules
{
    /// <summary>The most direct addresses an invite or message lists.</summary>
    public const int MaxAddresses = 16;

    /// <summary>Why an address isn't <c>ip:port</c> in its canonical spelling (IPv6 in brackets), or <see langword="null"/>.</summary>
    public static string? CheckAddress(string address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return IPEndPoint.TryParse(address, out IPEndPoint? endpoint) && endpoint.Port != 0 && endpoint.ToString() == address
            ? null
            : $"'{address}' isn't an ip:port address";
    }

    /// <summary>Why a relay isn't a plain <c>https://</c> URL, or <see langword="null"/>.</summary>
    public static string? CheckRelay(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
            ? null
            : "the relay must be an https:// URL";
    }
}
