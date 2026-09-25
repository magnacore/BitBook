// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Formats;

namespace BitBook.Core.Tests.Formats;

/// <summary>The front-matter YAML subset (SPEC §2.5, rule 4).</summary>
public sealed class FrontMatterTests
{
    [Fact]
    public void ParsesTheSubset()
    {
        string[] lines =
        [
            "format: 1",
            "kind: post",
            "created: 2026-09-25T10:05:00Z",
            "flag: true",
            "title: \"1.5\"",
            "target:",
            "  author: bb1abc",
            "  id: 01M3C0D070GDC03V0XYDPW9HEA",
            "attachments:",
            "  - path: media/x.txt",
            "    size: 64",
            "  - path: media/y.txt",
            "    size: 65",
            "tags:",
            "  - one",
            "  - \"two: three\"",
        ];
        Assert.True(FrontMatter.TryParse(lines, out JsonObject? fm, out string? error), error);
        Assert.Equal(1, fm.GetInt("format"));
        Assert.Equal("2026-09-25T10:05:00Z", fm.GetString("created"));
        Assert.Equal("1.5", fm.GetString("title"));
        Assert.True(fm.TryGet("flag", out JsonValue? flag) && flag is JsonBool { Value: true });
        Assert.Equal("01M3C0D070GDC03V0XYDPW9HEA", ((JsonObject)Get(fm, "target")).GetString("id"));
        JsonArray attachments = (JsonArray)Get(fm, "attachments");
        Assert.Equal(65, ((JsonObject)attachments.Items[1]).GetInt("size"));
        Assert.Equal("two: three", ((JsonString)((JsonArray)Get(fm, "tags")).Items[1]).Value);
        Assert.Equal(string.Join("\n", lines) + "\n", FrontMatter.Write(fm));
    }

    [Theory]
    [InlineData("author: a\nauthor: b", "duplicate key")]
    [InlineData("Kind: post", "uppercase key")]
    [InlineData("kind:post", "no space after the colon")]
    [InlineData("size: 1.5", "a float-looking plain scalar")]
    [InlineData("size: 1e3", "an exponent")]
    [InlineData("name: null", "plain null")]
    [InlineData("name: ~", "plain ~")]
    [InlineData("big: 9007199254740992", "integer above 2^53 - 1")]
    [InlineData("list: [a, b]", "flow sequence")]
    [InlineData("map: {a: 1}", "flow mapping")]
    [InlineData("anchor: &x value", "anchor")]
    [InlineData("alias: *x", "alias")]
    [InlineData("tag: !str value", "tag")]
    [InlineData("text: |", "block scalar")]
    [InlineData("note: hi # comment", "comment")]
    [InlineData("t:\n   a: 1", "odd indentation")]
    [InlineData("t:\n\ta: 1", "tab")]
    [InlineData("a: 1\n\nb: 2", "blank line")]
    [InlineData("name: \"unterminated", "unterminated quote")]
    [InlineData("name: \"bad \\n escape\"", "escape outside the allowed set")]
    [InlineData("name: 'single'", "single quotes")]
    [InlineData("name:  spaced", "leading space in a plain scalar")]
    [InlineData("name: -dash", "indicator character first")]
    [InlineData("a: 1\n  b: 2", "unexpected indentation")]
    public void RejectsEverythingOutsideTheSubset(string text, string reason)
    {
        Assert.False(FrontMatter.TryParse(text.Split('\n'), out _, out _), reason);
    }

    [Fact]
    public void WriterQuotesStringsThatWouldReadAsSomethingElse()
    {
        JsonObject fm = new([
            new("a", new JsonString("true")),
            new("b", new JsonString("12")),
            new("c", new JsonString("")),
            new("d", new JsonString(" x")),
            new("e", new JsonString("a: b")),
            new("f", new JsonString("say \"hi\"\\")),
        ]);
        string written = FrontMatter.Write(fm);
        Assert.True(FrontMatter.TryParse(written.TrimEnd('\n').Split('\n'), out JsonObject? back, out string? error), error);
        foreach (string key in new[] { "a", "b", "c", "d", "e", "f" })
        {
            Assert.Equal(fm.GetString(key), back.GetString(key));
        }
    }

    [Fact]
    public void ReaderFollowsTheJsonSchemaButWriterQuotesWhatOtherLibrariesMisread()
    {
        // "01" isn't a number in the YAML 1.2 JSON schema (SPEC §2.5), so a plain 01 is the string "01"...
        Assert.True(FrontMatter.TryParse(["zero: 01", "word: True"], out JsonObject? fm, out string? error), error);
        Assert.Equal("01", fm.GetString("zero"));
        Assert.Equal("True", fm.GetString("word"));

        // ...but YAML 1.1 and core-schema libraries read it as a number or boolean, so the writer quotes them.
        Assert.Equal("zero: \"01\"\nword: \"True\"\n", FrontMatter.Write(fm));
        foreach (string risky in new[] { "0x1F", "+1", ".inf", "yes", "Off", "1_000", "12:30" })
        {
            string written = FrontMatter.Write(new JsonObject([new("v", new JsonString(risky))]));
            Assert.Equal($"v: \"{risky}\"\n", written);
        }

        // Ordinary values stay plain.
        foreach (string plain in new[] { "01M3C0D070GDC03V0XYDPW9HEA", "2026-09-25T10:05:00Z", "https://relay.example.org", "text/plain", "blake3:ab12" })
        {
            Assert.Equal($"v: {plain}\n", FrontMatter.Write(new JsonObject([new("v", new JsonString(plain))])));
        }
    }

    [Fact]
    public void WriterRefusesWhatTheSubsetCantExpress()
    {
        Assert.Throws<ArgumentException>(() => FrontMatter.Write(new JsonObject([new("empty", new JsonArray([]))])));
        Assert.Throws<ArgumentException>(() => FrontMatter.Write(new JsonObject([new("n", JsonNull.Instance)])));
        Assert.Throws<ArgumentException>(() => FrontMatter.Write(new JsonObject([new("Bad", new JsonInt(1))])));
    }

    private static JsonValue Get(JsonObject o, string name)
    {
        Assert.True(o.TryGet(name, out JsonValue? v));
        return v;
    }
}
