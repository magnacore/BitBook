// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;

namespace BitBook.Daemon;

/// <summary>
/// The feeds a folder holds (SPEC §4.1), found from its directories: one place for every service that grants, seeds,
/// announces, answers for or indexes them.
/// </summary>
public static class FolderFeeds
{
    /// <summary>
    /// This identity's feeds: <c>main</c>, <c>self</c>, every <c>aud-*</c>, and the chat outbox to every friend with a
    /// <c>chats/&lt;friend&gt;/out/</c> directory.
    /// </summary>
    public static IEnumerable<FeedName> Own(FolderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        yield return FeedName.Main;
        yield return FeedName.Self;
        string feeds = Path.Combine(layout.Root, "feeds");
        foreach (string directory in Directory.Exists(feeds) ? Directory.EnumerateDirectories(feeds, "aud-*").Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            if (FeedName.TryParse(Path.GetFileName(directory), out FeedName? feed) && feed.Kind == FeedKind.Audience)
            {
                yield return feed;
            }
        }

        foreach (IdentityKey friend in ChatPeers(layout).Where(f => Directory.Exists(Path.Combine(layout.Root, "chats", f.ToString(), "out"))))
        {
            yield return FeedName.ChatTo(friend);
        }
    }

    /// <summary>This identity's mirror feeds held here (SPEC §12.4): written by the primary, held by storage devices.</summary>
    public static IEnumerable<FeedName> Mirrors(FolderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        string feeds = Path.Combine(layout.Root, "feeds");
        foreach (string directory in Directory.Exists(feeds) ? Directory.EnumerateDirectories(feeds, "mirror-*").Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            if (FeedName.TryParse(Path.GetFileName(directory), out FeedName? feed) && feed.Kind == FeedKind.Mirror)
            {
                yield return feed;
            }
        }
    }

    /// <summary>
    /// Refuses a new own feed (an audience or a chat outbox) once the owner has as many as one owner may (SPEC §16, E15).
    /// </summary>
    /// <exception cref="DaemonRefusedException">There's no room for another feed.</exception>
    public static void RequireRoomForANewFeed(FolderLayout layout)
    {
        if (Own(layout).Count() >= Limits.FeedsPerOwner)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, $"You have {Limits.FeedsPerOwner} feeds already, the most there can be (each chat and each audience is one).");
        }
    }

    /// <summary>
    /// Friends' feeds held here: their <c>main</c> and <c>aud-*</c> under <c>feeds/peers/</c>, and their chat outbox to
    /// this identity under <c>chats/&lt;friend&gt;/in/</c>.
    /// </summary>
    public static IEnumerable<(IdentityKey Owner, FeedName Feed)> Received(FolderLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        string peers = Path.Combine(layout.Root, "feeds", "peers");
        foreach (string owner in Directory.Exists(peers) ? Directory.EnumerateDirectories(peers).Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            if (!IdentityKey.TryParse(Path.GetFileName(owner), out IdentityKey friend) || friend == layout.Owner)
            {
                continue;
            }

            foreach (string directory in Directory.EnumerateDirectories(owner).Order(StringComparer.Ordinal))
            {
                if (FeedName.TryParse(Path.GetFileName(directory), out FeedName? feed) && feed.Kind is FeedKind.Main or FeedKind.Audience)
                {
                    yield return (friend, feed);
                }
            }
        }

        foreach (IdentityKey friend in ChatPeers(layout).Where(f => Directory.Exists(Path.Combine(layout.Root, "chats", f.ToString(), "in"))))
        {
            yield return (friend, FeedName.ChatTo(layout.Owner));
        }
    }

    private static IEnumerable<IdentityKey> ChatPeers(FolderLayout layout)
    {
        string chats = Path.Combine(layout.Root, "chats");
        foreach (string directory in Directory.Exists(chats) ? Directory.EnumerateDirectories(chats).Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
        {
            if (IdentityKey.TryParse(Path.GetFileName(directory), out IdentityKey friend) && friend != layout.Owner)
            {
                yield return friend;
            }
        }
    }
}
