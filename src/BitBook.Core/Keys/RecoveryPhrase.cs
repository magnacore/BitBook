// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace BitBook.Core.Keys;

/// <summary>
/// The 24-word BIP39 recovery phrase (SPEC §3.1). The identity seed <em>is</em> the BIP39 entropy, so only
/// entropy ↔ words is needed: 256 bits plus 8 checksum bits, in 24 groups of 11 bits.
/// </summary>
public static class RecoveryPhrase
{
    /// <summary>The number of words.</summary>
    public const int WordCount = 24;

    private const string ResourceName = "BitBook.Core.Bip39.english.txt";

    /// <summary>The SHA-256 of the official English word list (src/AGENTS.md).</summary>
    private const string WordListSha256 = "2f5eed53a4727b4bf8880d8f3f199efc90e58503646d9ff8eff3a2ed3b24dbda";

    private static readonly Lazy<string[]> Words = new(LoadWords);
    private static readonly Lazy<Dictionary<string, int>> Index = new(() => Words.Value.Select((w, i) => (w, i)).ToDictionary(x => x.w, x => x.i, StringComparer.Ordinal));

    /// <summary>The 24 words for a 32-byte identity seed.</summary>
    /// <exception cref="ArgumentException">The entropy isn't 32 bytes long.</exception>
    public static string FromEntropy(ReadOnlySpan<byte> entropy)
    {
        if (entropy.Length != 32)
        {
            throw new ArgumentException("The recovery phrase encodes exactly 32 bytes.", nameof(entropy));
        }

        byte checksum = SHA256.HashData(entropy)[0];
        byte[] bits = [.. entropy, checksum];
        string[] words = new string[WordCount];
        for (int w = 0; w < WordCount; w++)
        {
            int index = 0;
            for (int b = 0; b < 11; b++)
            {
                int bit = w * 11 + b;
                index = (index << 1) | ((bits[bit / 8] >> (7 - bit % 8)) & 1);
            }

            words[w] = Words.Value[index];
        }

        return string.Join(' ', words);
    }

    /// <summary>
    /// Parses a phrase into its 32-byte seed. Case and extra whitespace are forgiven; unknown words, a wrong word
    /// count and a wrong checksum are not.
    /// </summary>
    public static bool TryParse(string? phrase, [NotNullWhen(true)] out byte[]? entropy, [NotNullWhen(false)] out string? error)
    {
        entropy = null;
        if (phrase is null)
        {
            error = "no phrase";
            return false;
        }

        string[] words = phrase.ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words.Length != WordCount)
        {
            error = $"expected {WordCount} words, got {words.Length}";
            return false;
        }

        byte[] bits = new byte[33];
        for (int w = 0; w < WordCount; w++)
        {
            if (!Index.Value.TryGetValue(words[w], out int index))
            {
                error = $"word {w + 1} ('{words[w]}') isn't in the BIP39 English list";
                return false;
            }

            for (int b = 0; b < 11; b++)
            {
                int bit = w * 11 + b;
                if (((index >> (10 - b)) & 1) == 1)
                {
                    bits[bit / 8] |= (byte)(1 << (7 - bit % 8));
                }
            }
        }

        byte[] candidate = bits[..32];
        if (SHA256.HashData(candidate)[0] != bits[32])
        {
            CryptographicOperations.ZeroMemory(candidate);
            error = "the checksum doesn't match (a word is wrong or out of order)";
            return false;
        }

        entropy = candidate;
        error = null;
        return true;
    }

    private static string[] LoadWords()
    {
        using Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource {ResourceName}.");
        using MemoryStream copy = new();
        stream.CopyTo(copy);
        byte[] bytes = copy.ToArray();
        if (!string.Equals(Convert.ToHexStringLower(SHA256.HashData(bytes)), WordListSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The embedded BIP39 word list doesn't match its expected SHA-256.");
        }

        string[] words = Encoding.ASCII.GetString(bytes).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 2048 ? words : throw new InvalidOperationException("The BIP39 word list must have 2048 words.");
    }
}
