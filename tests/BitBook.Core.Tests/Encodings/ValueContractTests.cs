// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;

namespace BitBook.Core.Tests.Encodings;

/// <summary>The small contracts of the value types: lengths, equality, ordering and the folder's fixed paths.</summary>
public sealed class ValueContractTests
{
    [Fact]
    public void FixedLengthValuesRefuseOtherLengths()
    {
        Assert.Throws<ArgumentException>(() => new Key32(new byte[31]));
        Assert.Throws<ArgumentException>(() => new SignatureValue(new byte[63]));
        Assert.Throws<ArgumentException>(() => Ulid.FromParts(0, new byte[9]));
        Assert.Throws<ArgumentException>(() => Ed25519KeyPair.FromSeed(new byte[31]));
        Assert.Throws<ArgumentException>(() => X25519.PublicKeyFromSecret(new byte[33]));
        Assert.Equal("(uninitialized)", default(Key32).ToString());
    }

    [Fact]
    public void EqualityAndOrderingAgree()
    {
        using Ed25519KeyPair key = Ed25519KeyPair.Generate();
        SignatureValue a = key.Sign(DomainTags.Record, "a"u8);
        SignatureValue b = key.Sign(DomainTags.Record, "b"u8);
        SignatureValue a2 = new(a.Bytes.ToArray());
        Assert.True(a == a2 && a != b && a.Equals((object)a2) && !a.Equals((object)"a"));
        Assert.Equal(a.GetHashCode(), a2.GetHashCode());

        Key32 k = key.PublicKey;
        Assert.True(k.Equals((object)new Key32(k.Span)) && !k.Equals((object)1));

        Ulid early = Ulid.FromParts(1, new byte[10]);
        Ulid late = Ulid.New(DateTimeOffset.UnixEpoch.AddSeconds(1));
        Ulid sameAsEarly = Ulid.FromParts(1, new byte[10]);
        Assert.True(early < late && late > early && early <= sameAsEarly && late >= early && early != late && early == sameAsEarly);
        Assert.True(early.Equals((object)Ulid.FromParts(1, new byte[10])) && !early.Equals((object)"x"));
        Assert.NotEqual(Ulid.New(DateTimeOffset.UnixEpoch), Ulid.New(DateTimeOffset.UnixEpoch)); // random part
    }

    [Fact]
    public void TheFolderHasItsFixedPaths()
    {
        using Ed25519KeyPair identity = Ed25519KeyPair.FromSeed(new byte[32]);
        IdentityKey owner = new(identity.PublicKey);
        FolderLayout layout = new(Path.Combine(AppContext.BaseDirectory, "layout"), owner);
        string root = layout.Root + Path.DirectorySeparatorChar;
        Assert.Equal(root + "bitbook.toml", layout.SettingsFile);
        Assert.Equal(root + "identity", layout.IdentityDirectory);
        Assert.Equal(root + ".local", layout.LocalDirectory);
        Assert.Equal(Path.Combine(root, ".local", "index.db"), layout.IndexFile);
        Assert.Equal(Path.Combine(root, ".local", "friends.json"), layout.FriendsFile);
        SigningKey signer = new(owner.Key);
        Assert.Equal(Path.Combine(root, "feeds", "main", ".manifest", signer.ToString()), layout.ManifestDirectory(owner, FeedName.Main, signer));
    }
}
