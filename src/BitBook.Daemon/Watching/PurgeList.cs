// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;

namespace BitBook.Daemon.Watching;

/// <summary>
/// <c>.local/purged.json</c>: files of friends' feeds this device's user removed by hand (SPEC §4.2, §13). They're
/// local purges: never signalled to anyone, and never fetched again (TODO 2.9 checks <see cref="IsPurged"/>). Thread-safe.
/// </summary>
/// <param name="folder">The BitBook folder.</param>
public sealed class PurgeList(string folder)
{
    private readonly Lock _lock = new();
    private readonly string _path = Path.Combine(folder, ".local", "purged.json");
    private Dictionary<string, SortedSet<string>>? _feeds;

    /// <summary>Records a purge. Returns whether it was new.</summary>
    public bool Add(IdentityKey owner, FeedName feed, string path)
    {
        ArgumentNullException.ThrowIfNull(feed);
        lock (_lock)
        {
            Dictionary<string, SortedSet<string>> feeds = Load();
            string key = Key(owner, feed);
            if (!feeds.TryGetValue(key, out SortedSet<string>? paths))
            {
                feeds[key] = paths = new SortedSet<string>(StringComparer.Ordinal);
            }

            if (!paths.Add(path))
            {
                return false;
            }

            Save(feeds);
            return true;
        }
    }

    /// <summary>Lifts a purge: the user asked for the file again (TODO 3.5). Returns whether there was one.</summary>
    public bool Remove(IdentityKey owner, FeedName feed, string path)
    {
        ArgumentNullException.ThrowIfNull(feed);
        lock (_lock)
        {
            Dictionary<string, SortedSet<string>> feeds = Load();
            if (!feeds.TryGetValue(Key(owner, feed), out SortedSet<string>? paths) || !paths.Remove(path))
            {
                return false;
            }

            Save(feeds);
            return true;
        }
    }

    /// <summary>Whether this file of a friend's feed was purged.</summary>
    public bool IsPurged(IdentityKey owner, FeedName feed, string path)
    {
        ArgumentNullException.ThrowIfNull(feed);
        lock (_lock)
        {
            return Load().TryGetValue(Key(owner, feed), out SortedSet<string>? paths) && paths.Contains(path);
        }
    }

    private static string Key(IdentityKey owner, FeedName feed)
    {
        return $"{owner}/{feed.Name}";
    }

    private Dictionary<string, SortedSet<string>> Load()
    {
        if (_feeds is not null)
        {
            return _feeds;
        }

        _feeds = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        if (File.Exists(_path) && StrictJson.TryParse(File.ReadAllBytes(_path), out JsonValue? value, out _) && value is JsonObject o
            && o.TryGet("feeds", out JsonValue? feeds) && feeds is JsonObject byFeed)
        {
            foreach ((string key, JsonValue list) in byFeed.Members)
            {
                if (list is JsonArray paths)
                {
                    _feeds[key] = new SortedSet<string>(paths.Items.OfType<JsonString>().Select(p => p.Value), StringComparer.Ordinal);
                }
            }
        }

        return _feeds;
    }

    private void Save(Dictionary<string, SortedSet<string>> feeds)
    {
        JsonObject document = new([
            new("format", new JsonInt(1)),
            new("type", new JsonString("purged")),
            new("feeds", new JsonObject(feeds.OrderBy(f => f.Key, StringComparer.Ordinal)
                .Select(f => new KeyValuePair<string, JsonValue>(f.Key, new JsonArray(f.Value.Select(p => (JsonValue)new JsonString(p))))))),
        ]);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        string temporary = _path + ".new";
        File.WriteAllBytes(temporary, Jcs.SerializeUtf8(document));
        PatientFile.Move(temporary, _path, overwrite: true);
    }
}
