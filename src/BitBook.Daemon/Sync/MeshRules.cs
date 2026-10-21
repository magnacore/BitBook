// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Devices;
using BitBook.Core.Encodings;
using BitBook.Core.Feeds;
using BitBook.Core.Layout;
using BitBook.Core.State;

namespace BitBook.Daemon.Sync;

/// <summary>
/// Mutual-friend mesh (SPEC §11.3): this device may serve friend X's feed data to R only if R is an accepted friend of
/// this user, R is in the latest verified <c>audience.json</c> of that feed, and that audience has <c>mesh: true</c>.
/// Chat outboxes and the self feed are never mesh-served.
/// </summary>
public static class MeshRules
{
    /// <summary>
    /// The held <c>audience.json</c> of a friend's feed, verified again: it parses, belongs to that owner and feed, and is
    /// signed by one of the owner's devices. <see langword="null"/> if any of that fails.
    /// </summary>
    public static AudienceDocument? HeldAudience(FolderLayout layout, IdentityKey owner, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(feed);
        if (!FeedLoader.TryLoadDevices(layout, owner, out DeviceList? devices, out _))
        {
            return null;
        }

        string path = layout.FileInFeed(owner, feed, "audience.json");
        return File.Exists(path) && AudienceDocument.TryParse(File.ReadAllBytes(path), out AudienceDocument? audience, out _)
            && audience.Owner == owner && audience.Feed == feed.Name && devices.FindBySigning(audience.State.Signer) is { IsRevoked: false }
            ? audience
            : null;
    }

    /// <summary>Whether <paramref name="requester"/> may be served this friend's feed through this device (SPEC §11.3).</summary>
    public static bool MayServe(AudienceDocument? audience, FeedName feed, IdentityKey requester, bool requesterIsFriend)
    {
        ArgumentNullException.ThrowIfNull(feed);
        return feed.Kind is FeedKind.Main or FeedKind.Audience && requesterIsFriend && audience is { Mesh: true } && audience.Members.Contains(requester);
    }

    /// <summary>
    /// Who else may have a friend's feed to share: members of its audience who are also this user's friends (never the
    /// owner, never this user), only if the feed allows mesh.
    /// </summary>
    public static IReadOnlyList<IdentityKey> Peers(AudienceDocument? audience, IdentityKey owner, IdentityKey self, IReadOnlyCollection<IdentityKey> friends)
    {
        ArgumentNullException.ThrowIfNull(friends);
        return audience is { Mesh: true } ? [.. audience.Members.Where(m => m != owner && m != self && friends.Contains(m))] : [];
    }
}
