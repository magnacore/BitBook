// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Formats;

namespace BitBook.Core.Tests.Formats;

/// <summary>
/// Randomized robustness tests (AGENTS.md: parsers get fuzz or property tests). Mutated inputs must be accepted or
/// rejected, never crash the parser, and anything accepted must round-trip through the canonical writer.
/// </summary>
public sealed class ParserRobustnessTests
{
    private const int Iterations = 4000;
    private const string Alphabet = "{}[]\":,-0123456789 \n\\ue";

    [Fact]
    public void StrictJsonNeverThrowsOnMutatedDocuments()
    {
        Random random = new(20260925);
        List<byte[]> seeds = [.. JsonFiles().Select(TestVectors.Bytes)];
        for (int i = 0; i < Iterations; i++)
        {
            byte[] input = Mutate(seeds[random.Next(seeds.Count)], random);
            if (StrictJson.TryParse(input, out JsonValue? value, out _))
            {
                string canonical = Jcs.Serialize(value);
                Assert.True(StrictJson.TryParse(canonical, out JsonValue? again, out string? error), error);
                Assert.Equal(canonical, Jcs.Serialize(again));
            }
        }
    }

    [Fact]
    public void SignedRecordNeverThrowsOnMutatedRecords()
    {
        Random random = new(20260926);
        List<byte[]> seeds = [.. RecordFiles().Select(TestVectors.Bytes)];
        for (int i = 0; i < Iterations; i++)
        {
            byte[] input = Mutate(seeds[random.Next(seeds.Count)], random);
            if (SignedRecord.TryParse(input, out SignedRecord? record, out _))
            {
                Assert.True(SignedRecord.TryParse(record.Reserialize(), out _, out string? error), error);
            }
        }
    }

    [Fact]
    public void DeepNestingIsRejectedNotOverflowed()
    {
        string deep = new string('[', 100_000) + new string(']', 100_000);
        Assert.False(StrictJson.TryParse(deep, out _, out string? error));
        Assert.Contains("nesting", error, StringComparison.Ordinal);
    }

    private static byte[] Mutate(byte[] seed, Random random)
    {
        byte[] data = [.. seed];
        int edits = random.Next(1, 4);
        for (int e = 0; e < edits && data.Length > 0; e++)
        {
            int at = random.Next(data.Length);
            switch (random.Next(4))
            {
                case 0:
                    data[at] = (byte)random.Next(256);
                    break;
                case 1:
                    data[at] = (byte)Alphabet[random.Next(Alphabet.Length)];
                    break;
                case 2:
                    data = [.. data[..at], .. data[(at + 1)..]];
                    break;
                default:
                    data = [.. data[..at], data[random.Next(data.Length)], .. data[at..]];
                    break;
            }
        }

        return data;
    }

    private static IEnumerable<string> JsonFiles()
    {
        return TestVectors.Json("documents.json").GetProperty("documents").EnumerateArray()
            .Where(d => d.Str("format") is "json" or "snapshot-manifest").Select(d => d.Str("file"));
    }

    private static IEnumerable<string> RecordFiles()
    {
        return TestVectors.Json("documents.json").GetProperty("documents").EnumerateArray()
            .Where(d => d.Str("format") == "markdown").Select(d => d.Str("file"));
    }
}
