// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;

namespace BitBook.Daemon.Sync;

/// <summary>
/// The seeding window (SPEC §14, TODO 3.4, <c>media.seeding_window_days</c>): a friend's large file arrives as 32 MiB
/// parts, which the blob store keeps so mutual friends can fetch them here. That's a second copy of the file, so the
/// parts are kept only for the window after the file arrived; then only the reassembled file in the folder stays.
/// <c>.local/seeding.json</c> (a local record, SPEC §4.2) holds when each one arrived and whether its parts were dropped.
/// A file held from before this record starts its window when it's first seen. Thread-safe.
/// </summary>
/// <param name="options">The daemon options (the folder).</param>
/// <param name="clock">The clock.</param>
public sealed class SeedingWindow(DaemonOptions options, TimeProvider clock)
{
    private readonly Lock _lock = new();
    private readonly string _path = Path.Combine(options.Folder, ".local", "seeding.json");
    private Dictionary<string, Entry>? _entries;

    /// <summary>
    /// Notes a large file held here (its path relative to the folder, and its hash-sequence hash), from now if it's new.
    /// Returns whether its parts may still be served: its window is open and they weren't dropped.
    /// </summary>
    public bool Hold(string path, HashValue hash, TimeSpan window)
    {
        ArgumentNullException.ThrowIfNull(path);
        lock (_lock)
        {
            Dictionary<string, Entry> entries = Load();
            if (!entries.TryGetValue(path, out Entry? entry) || entry.Hash != hash)
            {
                entry = new Entry(hash, clock.GetUtcNow(), Dropped: false);
                entries[path] = entry;
                Save(entries);
            }

            return !entry.Dropped && entry.Received + window > clock.GetUtcNow();
        }
    }

    /// <summary>The hashes whose window has passed and whose parts weren't dropped yet, marked as dropped now.</summary>
    public IReadOnlyList<HashValue> Expire(TimeSpan window)
    {
        lock (_lock)
        {
            Dictionary<string, Entry> entries = Load();
            DateTimeOffset now = clock.GetUtcNow();
            List<string> due = [.. entries.Where(e => !e.Value.Dropped && e.Value.Received + window <= now).Select(e => e.Key)];
            foreach (string path in due)
            {
                entries[path] = entries[path] with { Dropped = true };
            }

            if (due.Count > 0)
            {
                Save(entries);
            }

            return [.. due.Select(p => entries[p].Hash).Distinct()];
        }
    }

    private Dictionary<string, Entry> Load()
    {
        if (_entries is not null)
        {
            return _entries;
        }

        _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        if (File.Exists(_path) && StrictJson.TryParse(File.ReadAllBytes(_path), out JsonValue? value, out _) && value is JsonObject document
            && document.TryGet("files", out JsonValue? files) && files is JsonObject map)
        {
            foreach ((string path, JsonValue item) in map.Members)
            {
                if (item is JsonObject o && HashValue.TryParse(o.GetString("hash"), out HashValue hash) && Rfc3339.TryParse(o.GetString("received"), out DateTimeOffset received))
                {
                    _entries[path] = new Entry(hash, received, o.TryGet("dropped", out JsonValue? d) && d is JsonBool { Value: true });
                }
            }
        }

        return _entries;
    }

    private void Save(Dictionary<string, Entry> entries)
    {
        JsonObject document = new([
            new("format", new JsonInt(1)),
            new("type", new JsonString("seeding")),
            new("files", new JsonObject(entries.OrderBy(e => e.Key, StringComparer.Ordinal).Select(e => new KeyValuePair<string, JsonValue>(e.Key, new JsonObject([
                new("hash", new JsonString(e.Value.Hash.ToString())),
                new("received", new JsonString(Rfc3339.Format(e.Value.Received))),
                new("dropped", new JsonBool(e.Value.Dropped)),
            ]))))),
        ]);
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllBytes(_path + ".new", Jcs.SerializeUtf8(document));
        PatientFile.Move(_path + ".new", _path, overwrite: true);
    }

    private sealed record Entry(HashValue Hash, DateTimeOffset Received, bool Dropped);
}
