// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.Manifests;
using BitBook.Core.State;
using BitBook.Daemon.Encryption;
using BitBook.Daemon.Publishing;

namespace BitBook.Daemon.Tests;

/// <summary>What a mirror should hold and what may leave it (SPEC §12.4, TODO 5.32): only on proof, never because a file is missing.</summary>
public sealed class MirrorContentTests : IDisposable
{
    private const string One = "media/2026/12/01MB60T4V2NDSCK9DZCPP2D853/lake.jpg";
    private const string Two = "media/2026/12/01MB60T4V2NDSCK9DZCPP2D854/lake.jpg";
    private readonly string _root = TestHost.NewScratch();
    private readonly Ed25519KeyPair _identity = Ed25519KeyPair.Generate();
    private readonly Ed25519KeyPair _signer = Ed25519KeyPair.Generate();
    private readonly FeedWriter _writer;
    private readonly FolderLayout _layout;

    public MirrorContentTests()
    {
        Directory.CreateDirectory(_root);
        _writer = new FeedWriter(_root, TimeProvider.System);
        _layout = new FolderLayout(_root, new IdentityKey(_identity.PublicKey));
    }

    public void Dispose()
    {
        _writer.Dispose();
        _identity.Dispose();
        _signer.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ADeletedFileMayGoOnceNoPathHasItsBytes()
    {
        await PublishAsync([Photo(One, "lake"), Photo(Two, "lake")]);
        Assert.Empty(Read().Deleted);

        // The same photo in another post keeps the copy.
        await PublishAsync([], One);
        Assert.Equal((false, true), (Read().Deleted.Contains(Hash("lake")), Read().Files.ContainsKey(Hash("lake"))));

        await PublishAsync([], Two);
        Assert.Equal((true, false), (Read().Deleted.Contains(Hash("lake")), Read().Files.ContainsKey(Hash("lake"))));

        // Posted again, it's wanted again.
        await PublishAsync([Photo("media/2026/12/01MB60T4V2NDSCK9DZCPP2D855/lake.jpg", "lake")]);
        Assert.Equal((false, true), (Read().Deleted.Contains(Hash("lake")), Read().Files.ContainsKey(Hash("lake"))));
    }

    [Fact]
    public async Task AMissingFileIsNeverGone()
    {
        await PublishAsync([Photo(One, "lake"), Audience(1)]);
        string audience = _layout.FileInFeed(_layout.Owner, FeedName.Main, "audience.json");
        HashValue first = Hashing.Blake3(await File.ReadAllBytesAsync(audience, Ct));
        await PublishAsync([Audience(2)]);
        Assert.Equal((true, false), (Read().Superseded.Contains(first), Read().Deleted.Contains(first)));

        // A folder that was just recovered: the chain is there, the files aren't yet.
        File.Delete(_layout.FileInFeed(_layout.Owner, FeedName.Main, One));
        File.Delete(audience);
        MirrorContent content = Read();
        Assert.Empty(content.Deleted);
        Assert.Empty(content.Superseded);
        Assert.DoesNotContain(Hash("lake"), content.Files.Keys);

        // Nor does a file changed by hand prove anything about the version before it.
        await File.WriteAllTextAsync(audience, "{}", Ct);
        Assert.Empty(Read().Superseded);

        // Not even the chain: an empty folder gives up nothing.
        Directory.Delete(Path.Combine(_layout.FeedDirectory(_layout.Owner, FeedName.Main), ".manifest"), recursive: true);
        Assert.Equal((0, 0, 0, 0), (Read().Deleted.Count, Read().Superseded.Count, Read().Files.Count, Read().Heads.Count));
    }

    [Fact]
    public async Task ItHoldsEveryFileOfTheFeedButItsKeysAndNothingThatIsntSigned()
    {
        PublishedBatch first = await PublishAsync([Photo(One, "lake"), Audience(1), new FileWrite("keys/1.json", "state", Encoding.UTF8.GetBytes("{\"keys\":1}"))]);
        await File.WriteAllTextAsync(Path.Combine(_layout.FeedDirectory(_layout.Owner, FeedName.Main), "my own notes.txt"), "not published", Ct);
        PublishedBatch second = await PublishAsync([Audience(2)]);

        MirrorContent content = Read();

        Assert.Equal(["1.json", "2.json", "audience.json", "head.json", "lake.jpg"], content.Files.Values.Select(Path.GetFileName).Order(StringComparer.Ordinal));
        foreach ((HashValue hash, string path) in content.Files)
        {
            Assert.Equal(hash, Hashing.Blake3(await File.ReadAllBytesAsync(path, Ct)));
        }

        // The head before the current one was replaced; the current one and another chain's weren't.
        Assert.Equal((true, false), (content.Replaced(first.Head), content.Replaced(second.Head)));
        using Ed25519KeyPair other = Ed25519KeyPair.Generate();
        Assert.False(content.Replaced(Head.Create(Batch.Create(FeedName.Main.FeedId(_layout.Owner), _layout.Owner, other, 1, null, DateTimeOffset.UnixEpoch, null, []), null, null, DateTimeOffset.UnixEpoch, other)));
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static HashValue Hash(string content) => Hashing.Blake3(Encoding.UTF8.GetBytes(content));

    private static FileWrite Photo(string path, string content) => new(path, "media", Encoding.UTF8.GetBytes(content));

    private FileWrite Audience(long seq) => new("audience.json", "state", AudienceDocument.Create("main", _layout.Owner, seq, DateTimeOffset.UnixEpoch, [_layout.Owner], true, 1, new Key32(new byte[32]), _signer).State.StoredBytes);

    private MirrorContent Read() => MirrorContent.Read(_layout, FeedName.Main);

    private Task<PublishedBatch> PublishAsync(IReadOnlyList<FileWrite> files, params string[] removals) => _writer.PublishAsync(_layout.Owner, FeedName.Main, _signer, files, Ct, removals: removals);
}
