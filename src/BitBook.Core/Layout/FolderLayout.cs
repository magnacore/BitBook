// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;

namespace BitBook.Core.Layout;

/// <summary>
/// The BitBook folder (SPEC §4.1): where every feed and derived file lives on disk. Paths are always resolved under
/// the root, and anything that would escape it is refused (a received path must never write outside the folder).
/// </summary>
/// <param name="root">The BitBook folder.</param>
/// <param name="owner">The identity whose folder this is.</param>
public sealed class FolderLayout(string root, IdentityKey owner)
{
    private readonly string _root = Path.GetFullPath(root ?? throw new ArgumentNullException(nameof(root)));

    /// <summary>The BitBook folder.</summary>
    public string Root => _root;

    /// <summary>The identity whose folder this is.</summary>
    public IdentityKey Owner { get; } = owner;

    /// <summary><c>bitbook.toml</c> (SPEC §15).</summary>
    public string SettingsFile => Under("bitbook.toml");

    /// <summary><c>identity/</c>.</summary>
    public string IdentityDirectory => Under("identity");

    /// <summary><c>.local/</c>: derived or ephemeral, safe to delete (SPEC §4.2).</summary>
    public string LocalDirectory => Under(".local");

    /// <summary><c>.local/quarantine/</c>: files that failed verification (invariant 5).</summary>
    public string QuarantineDirectory => Under(".local/quarantine");

    /// <summary><c>.local/index.db</c>.</summary>
    public string IndexFile => Under(".local/index.db");

    /// <summary><c>.local/friends.json</c> (SPEC §4.3).</summary>
    public string FriendsFile => Under(".local/friends.json");

    /// <summary>
    /// The directory of a feed: own feeds under <c>feeds/</c> (own chat outboxes under <c>chats/&lt;friend&gt;/out/</c>),
    /// friends' feeds under <c>feeds/peers/&lt;identity&gt;/</c> (their outbox to us under <c>chats/&lt;friend&gt;/in/</c>, SPEC §4.1).
    /// </summary>
    public string FeedDirectory(IdentityKey feedOwner, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        if (feed.Kind == FeedKind.ChatOutbox)
        {
            if (feedOwner == Owner)
            {
                return Under($"chats/{feed.Recipient}/out");
            }

            if (feed.Recipient == Owner)
            {
                return Under($"chats/{feedOwner}/in");
            }

            throw new ArgumentException("A chat outbox between two other people isn't stored in this folder.", nameof(feed));
        }

        return feedOwner == Owner ? Under($"feeds/{feed.Name}") : Under($"feeds/peers/{feedOwner}/{feed.Name}");
    }

    /// <summary>The full path of a file in a feed, after checking the feed path (SPEC §4.1).</summary>
    /// <exception cref="ArgumentException">The path breaks the rules or would leave the feed's directory.</exception>
    public string FileInFeed(IdentityKey feedOwner, FeedName feed, string feedPath)
    {
        string? error = FeedPaths.CheckSyntax(feedPath);
        if (error is not null)
        {
            throw new ArgumentException(error, nameof(feedPath));
        }

        return Contained(FeedDirectory(feedOwner, feed), feedPath);
    }

    /// <summary>
    /// The manifest directory of a chain, <c>.manifest/&lt;signer&gt;/</c> inside the feed (written by the daemon only).
    /// </summary>
    public string ManifestDirectory(IdentityKey feedOwner, FeedName feed, SigningKey signer)
    {
        return Contained(FeedDirectory(feedOwner, feed), $".manifest/{signer}");
    }

    private string Under(string relative)
    {
        return Contained(_root, relative);
    }

    private static string Contained(string directory, string relative)
    {
        string full = Path.GetFullPath(Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"'{relative}' would leave {directory}.", nameof(relative));
        }

        return full;
    }
}
