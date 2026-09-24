// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Core;

/// <summary>
/// Protocol and format identifiers defined by SPEC.md. Changing any of these is a protocol change (SPEC §17.1).
/// </summary>
public static class ProtocolConstants
{
    /// <summary>The ALPN of the BitBook request/response protocol (SPEC §9.1).</summary>
    public const string Alpn = "bitbook/1";

    /// <summary>The value of the <c>format</c> field in every file and document (SPEC §17.1).</summary>
    public const int FormatVersion = 1;
}
