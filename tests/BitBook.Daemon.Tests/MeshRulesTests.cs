// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Core.State;
using BitBook.Daemon.Sync;

namespace BitBook.Daemon.Tests;

/// <summary>The three conditions of SPEC §11.3, and the feeds that are never mesh-served.</summary>
public sealed class MeshRulesTests
{
    private static readonly IdentityKey Owner = Identity();
    private static readonly IdentityKey Self = Identity();
    private static readonly IdentityKey Carol = Identity();
    private static readonly IdentityKey Dave = Identity();

    [Fact]
    public void OnlyFriendsInAMeshAudienceAreServed()
    {
        AudienceDocument mesh = Audience(mesh: true, Self, Carol, Dave);
        Assert.True(MeshRules.MayServe(mesh, FeedName.Main, Carol, requesterIsFriend: true));
        Assert.False(MeshRules.MayServe(mesh, FeedName.Main, Carol, requesterIsFriend: false)); // not my friend
        Assert.False(MeshRules.MayServe(Audience(mesh: true, Self, Dave), FeedName.Main, Carol, requesterIsFriend: true)); // not in the audience
        Assert.False(MeshRules.MayServe(Audience(mesh: false, Self, Carol), FeedName.Main, Carol, requesterIsFriend: true)); // mesh: false
        Assert.False(MeshRules.MayServe(null, FeedName.Main, Carol, requesterIsFriend: true)); // no verified audience
        Assert.True(MeshRules.MayServe(mesh, FeedName.AudienceOf("close"), Carol, requesterIsFriend: true));
        Assert.False(MeshRules.MayServe(mesh, FeedName.Self, Carol, requesterIsFriend: true));
        Assert.False(MeshRules.MayServe(mesh, FeedName.ChatTo(Carol), Carol, requesterIsFriend: true));
    }

    [Fact]
    public void MeshPeersAreFriendsInTheAudienceOtherThanTheOwnerAndMe()
    {
        AudienceDocument mesh = Audience(mesh: true, Owner, Self, Carol, Dave);
        Assert.Equal([Carol], MeshRules.Peers(mesh, Owner, Self, [Owner, Carol]));
        Assert.Empty(MeshRules.Peers(Audience(mesh: false, Self, Carol), Owner, Self, [Carol]));
        Assert.Empty(MeshRules.Peers(null, Owner, Self, [Carol]));
    }

    private static AudienceDocument Audience(bool mesh, params IdentityKey[] members)
    {
        using Ed25519KeyPair signer = Ed25519KeyPair.Generate();
        return AudienceDocument.Create("main", Owner, 1, DateTimeOffset.UnixEpoch, members, mesh, 0, new Key32(new byte[32]), signer);
    }

    private static IdentityKey Identity()
    {
        using Ed25519KeyPair key = Ed25519KeyPair.Generate();
        return new IdentityKey(key.PublicKey);
    }
}
