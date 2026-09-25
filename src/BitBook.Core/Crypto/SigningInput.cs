// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;

namespace BitBook.Core.Crypto;

/// <summary>The domain-separated signing input of SPEC §2.3: <c>UTF-8(tag) || 0x00 || payload</c>.</summary>
public static class SigningInput
{
    /// <summary>Builds the signing input for a registered tag.</summary>
    /// <exception cref="ArgumentException">The tag isn't registered in <see cref="DomainTags"/>.</exception>
    public static byte[] Build(string tag, ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(tag);
        if (!DomainTags.SigningTags.Contains(tag))
        {
            throw new ArgumentException($"'{tag}' isn't a registered signing tag (SPEC §2.3).", nameof(tag));
        }

        int tagLength = Encoding.UTF8.GetByteCount(tag);
        byte[] input = new byte[tagLength + 1 + payload.Length];
        Encoding.UTF8.GetBytes(tag, input);
        payload.CopyTo(input.AsSpan(tagLength + 1));
        return input;
    }
}
