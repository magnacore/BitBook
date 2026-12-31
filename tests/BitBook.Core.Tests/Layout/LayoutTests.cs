// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text.Json;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;

namespace BitBook.Core.Tests.Layout;

/// <summary>Feed names, feed paths and the folder layout (SPEC §4.1, §5.1).</summary>
public sealed class LayoutTests
{
    private static readonly JsonElement Derive = TestVectors.Json("derive.json");
    private static readonly IdentityKey Alice = IdentityKey.Parse(TestVectors.Json("keys.json").GetProperty("users")[0].GetProperty("identity").Str("bech32m"));
    private static readonly IdentityKey Bob = IdentityKey.Parse(TestVectors.Json("keys.json").GetProperty("users")[1].GetProperty("identity").Str("bech32m"));

    [Fact]
    public void EveryVectorFeedNameParsesAndGivesItsFeedId()
    {
        foreach (JsonElement c in Derive.GetProperty("feed_ids").EnumerateArray())
        {
            Assert.True(FeedName.TryParse(c.Str("feed_name"), out FeedName? feed), c.Str("feed_name"));
            Assert.Equal(c.Str("output_hex"), feed.FeedId(IdentityKey.Parse(c.Str("owner"))).ToHex());
        }

        Assert.True(FeedName.TryParse("mirror-main-1", out FeedName? mirror));
        Assert.Equal(FeedKind.Mirror, mirror.Kind);
        Assert.Equal(1, mirror.Epoch);

        // The epoch is a plain decimal, and 0 is a well-formed one (SPEC §4.1), though audience feeds start at 1 (§7.3).
        Assert.True(FeedName.TryParse("mirror-aud-close-0", out FeedName? first));
        Assert.Equal(0, first.Epoch);
        Assert.Equal(Bob, FeedName.ChatTo(Bob).Recipient);
    }

    [Theory]
    [InlineData("Main")]
    [InlineData("aud-")]
    [InlineData("aud-Close")]
    [InlineData("aud-this-name-is-far-too-long-to-be-an-audience")]
    [InlineData("chat-bb1notakey")]
    [InlineData("mirror-self-1")]
    [InlineData("mirror-main-01")]
    [InlineData("peers")]
    public void BadFeedNamesAreRejected(string name)
    {
        Assert.False(FeedName.TryParse(name, out _));
    }

    [Fact]
    public void EveryOpInTheVectorBatchesSitsWhereItsKindAllows()
    {
        int checkedOps = 0;
        foreach (JsonElement chain in TestVectors.Json("documents.json").GetProperty("chains").EnumerateArray())
        {
            Assert.True(FeedName.TryParse(chain.Str("feed"), out FeedName? feed));
            foreach (JsonElement batchFile in chain.GetProperty("batches").EnumerateArray())
            {
                using JsonDocument batch = JsonDocument.Parse(TestVectors.Bytes(batchFile.GetString()!));
                foreach (JsonElement op in batch.RootElement.GetProperty("ops").EnumerateArray().Where(o => o.Str("op") == "add"))
                {
                    Assert.Null(FeedPaths.CheckKind(op.Str("kind"), op.Str("path"), feed));
                    checkedOps++;
                }
            }
        }

        Assert.True(checkedOps >= 12);
    }

    [Theory]
    [InlineData("../devices.json")]
    [InlineData("/devices.json")]
    [InlineData("posts//x.md")]
    [InlineData("posts\\2026\\x.md")]
    [InlineData(".manifest/bbs1x/head.json")]
    [InlineData("media/2026/09/01M3C0D070GDC03V0XYDPW9HEA/CON.txt")]
    [InlineData("media/2026/09/01M3C0D070GDC03V0XYDPW9HEA/com1")]
    [InlineData("media/2026/09/01M3C0D070GDC03V0XYDPW9HEA/a b.txt")]
    [InlineData("media/2026/09/01M3C0D070GDC03V0XYDPW9HEA/trailing.")]
    [InlineData("media/2026/09/01M3C0D070GDC03V0XYDPW9HEA/naïve.txt")]
    [InlineData("")]
    public void BadPathSyntaxIsRejected(string path)
    {
        Assert.NotNull(FeedPaths.CheckSyntax(path));
    }

    [Fact]
    public void KindsOnlySitWhereTheTableAllows()
    {
        const string id = "01M3C0D070GDC03V0XYDPW9HEA";
        FeedName chat = FeedName.ChatTo(Bob);
        FeedName aud = FeedName.AudienceOf("close");
        Assert.True(FeedName.TryParse("mirror-main-1", out FeedName? mirror));

        Assert.Null(FeedPaths.CheckKind("post", $"posts/2026/09/{id}.md", aud));
        Assert.NotNull(FeedPaths.CheckKind("post", $"posts/2026/09/{id}.md", chat));
        Assert.NotNull(FeedPaths.CheckKind("post", $"posts/2026/10/{id}.md", FeedName.Main));
        Assert.NotNull(FeedPaths.CheckKind("comment", $"posts/2026/09/{id}.md", FeedName.Main));
        Assert.Null(FeedPaths.CheckKind("comment", $"comments/2026/09/{id}.md", chat));
        Assert.Null(FeedPaths.CheckKind("chat", $"messages/2026/09/{id}.md", chat));
        Assert.NotNull(FeedPaths.CheckKind("chat", $"messages/2026/09/{id}.md", FeedName.Main));
        Assert.NotNull(FeedPaths.CheckKind("profile", "profile.md", aud));
        Assert.Null(FeedPaths.CheckKind("state", "keys/3.json", aud));
        Assert.NotNull(FeedPaths.CheckKind("state", "keys/03.json", aud));
        Assert.NotNull(FeedPaths.CheckKind("state", "keys/3.json", FeedName.Self));
        Assert.NotNull(FeedPaths.CheckKind("state", "presence/bbe1notakey.json", FeedName.Main));
        Assert.NotNull(FeedPaths.CheckKind("state", "state.json", FeedName.Main));
        Assert.Null(FeedPaths.CheckKind("state", "readers.json", mirror));
        Assert.Null(FeedPaths.CheckKind("cipher", "c/" + new string('a', 64), mirror));
        Assert.NotNull(FeedPaths.CheckKind("cipher", "c/blake3" + new string('a', 64), mirror));
        Assert.NotNull(FeedPaths.CheckKind("cipher", "c/" + new string('a', 64), FeedName.Main));
        Assert.Null(FeedPaths.CheckKind("cipher", "index/12", mirror));
        Assert.Null(FeedPaths.CheckKind("poll", $"x/poll/{id}.md", FeedName.Main));
        Assert.NotNull(FeedPaths.CheckKind("poll", $"posts/2026/09/{id}.md", FeedName.Main));
        Assert.NotNull(FeedPaths.CheckKind("event", $"events/2026/09/{id}.json", FeedName.Main));
    }

    [Theory]
    [InlineData("Holiday photo (1).JPG", "Holiday_photo_1_.JPG")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\a\\trip.mp4", "trip.mp4")]
    [InlineData("naïve café.png", "na_ve_caf_.png")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("...", "file")]
    [InlineData("日本.jpg", "jpg")]
    public void FileNamesAreSanitized(string original, string expected)
    {
        Assert.Equal(expected, FeedPaths.SanitizeFileName(original));
        Assert.Null(FeedPaths.CheckSyntax(FeedPaths.SanitizeFileName(original)));
    }

    [Fact]
    public void UniquenessIgnoresAsciiCase()
    {
        Assert.Equal(FeedPaths.UniquenessKey("media/2026/09/X/Photo.JPG"), FeedPaths.UniquenessKey("media/2026/09/x/photo.jpg"));
    }

    [Fact]
    public void FeedsMapToTheirFolders()
    {
        string root = Path.Combine(Path.GetTempPath(), "bitbook-layout");
        FolderLayout layout = new(root, Alice);
        string sep = Path.DirectorySeparatorChar.ToString();
        Assert.EndsWith(Path.Combine("feeds", "main"), layout.FeedDirectory(Alice, FeedName.Main), StringComparison.Ordinal);
        Assert.Equal(Path.Combine(layout.Root, "feeds", "peers", Bob.ToString(), "main"), layout.FeedDirectory(Bob, FeedName.Main));
        Assert.EndsWith(Path.Combine("chats", Bob.ToString(), "out"), layout.FeedDirectory(Alice, FeedName.ChatTo(Bob)), StringComparison.Ordinal);
        Assert.EndsWith(Path.Combine("chats", Bob.ToString(), "in"), layout.FeedDirectory(Bob, FeedName.ChatTo(Alice)), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => layout.FeedDirectory(Bob, FeedName.ChatTo(Bob)));
        Assert.StartsWith(layout.Root + sep, layout.FileInFeed(Bob, FeedName.Main, "profile.md"), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => layout.FileInFeed(Bob, FeedName.Main, "../../../evil"));
        Assert.EndsWith(Path.Combine(".local", "quarantine"), layout.QuarantineDirectory, StringComparison.Ordinal);
    }
}
