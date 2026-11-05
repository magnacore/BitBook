// SPDX-License-Identifier: GPL-3.0-or-later
using QRCoder;

namespace BitBook.Cli;

/// <summary>A QR code drawn with half-block characters, for invites and pairing codes in a terminal.</summary>
public static class QrText
{
    /// <summary>Draws <paramref name="text"/> as a QR code (error correction M), two modules per character row.</summary>
    public static string Render(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        using QRCodeGenerator generator = new();
        using QRCodeData data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        using AsciiQRCode code = new(data);
        return code.GetGraphicSmall();
    }
}
