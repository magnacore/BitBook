// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Core.Tests;

/// <summary>Guards the identifiers that SPEC.md fixes for protocol version 1.</summary>
public sealed class ProtocolConstantsTests
{
    [Fact]
    public void AlpnMatchesSpecSection9()
    {
        Assert.Equal("bitbook/1", ProtocolConstants.Alpn);
    }

    [Fact]
    public void FormatVersionMatchesSpecSection17()
    {
        Assert.Equal(1, ProtocolConstants.FormatVersion);
    }
}
