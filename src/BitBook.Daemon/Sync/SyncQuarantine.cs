// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using BitBook.Core.Crypto;
using BitBook.Core.Encodings;
using BitBook.Core.Formats;
using BitBook.Core.Layout;

namespace BitBook.Daemon.Sync;

/// <summary>What a sync found that can't be kept, and why the user is warned.</summary>
public enum SyncAlarmKind
{
    /// <summary>A device signed two different histories of its chain (SPEC §8.4 step 2): its keys run twice.</summary>
    Fork,

    /// <summary>A device signed two different versions of a state document at one <c>seq</c> (SPEC §7.1).</summary>
    StateFork,

    /// <summary>Two different files at one content path, or paths that differ only by case (SPEC §8.3, §4.1).</summary>
    Conflict,

    /// <summary>A device list naming a device that's in another person's list (SPEC §3.2 key uniqueness).</summary>
    KeyClash,

    /// <summary>Two versions of the own device list at one <c>seq</c> disagree (SPEC §3.2 convergence): merge them.</summary>
    DevicesDiverged,
}

/// <summary>One warning: what was set aside, for whose feed, and which device signed it.</summary>
/// <param name="Kind">What was found.</param>
/// <param name="Owner">The feed owner.</param>
/// <param name="Feed">The feed.</param>
/// <param name="Device">The device that signed both versions, when one did.</param>
/// <param name="Detail">In plain words.</param>
/// <param name="Evidence">Where the evidence was kept, relative to the folder.</param>
public sealed record SyncAlarm(SyncAlarmKind Kind, IdentityKey Owner, FeedName Feed, SigningKey? Device, string Detail, string Evidence = "")
{
    /// <summary>When it was kept (set by <see cref="SyncQuarantine"/>).</summary>
    public DateTimeOffset? Time { get; init; }
}

/// <summary>
/// Keeps what a sync refused for good, and warns once (SPEC §7.1, §8.3, §8.4: quarantine and warn): the evidence goes to
/// <c>.local/quarantine/sync/&lt;owner&gt;/&lt;feed&gt;/&lt;kind&gt;-&lt;hash&gt;/</c> with an <c>alarm.json</c> that says what it is, and
/// <see cref="Raised"/> fires the first time only. The same evidence seen again (every sync round meets it) is
/// recognised by its hash. It's for the user: only a merge of the own device lists reads any of it back
/// (<see cref="Evidence"/>). Thread-safe.
/// </summary>
/// <param name="options">The daemon options (the folder).</param>
/// <param name="clock">The clock, for <c>alarm.json</c>.</param>
public sealed class SyncQuarantine(DaemonOptions options, TimeProvider clock)
{
    /// <summary>
    /// How many alarms one friend can cause in <see cref="AlarmWindow"/>. A friend makes as many forks as they like
    /// (THREAT_MODEL A7): past this, nothing more is kept or said about them for a while. The refusals stand either way.
    /// </summary>
    public const int AlarmsPerFriend = 20;

    /// <summary>The time <see cref="AlarmsPerFriend"/> is counted over.</summary>
    public static readonly TimeSpan AlarmWindow = TimeSpan.FromDays(30);

    /// <summary>The largest held file copied as evidence against a friend. A bigger one is only named.</summary>
    private const long FriendEvidenceBytes = 1024 * 1024;

    private readonly Lock _lock = new();

    /// <summary>Raised once for each new alarm.</summary>
    public event EventHandler<SyncAlarm>? Raised;

    /// <summary>
    /// Sets <paramref name="evidence"/> aside under <paramref name="alarm"/>, unless the same evidence already is.
    /// Returns whether it was new (and so <see cref="Raised"/> fired).
    /// </summary>
    /// <param name="alarm">What was found.</param>
    /// <param name="evidence">Named files: bytes held in memory, or a path to copy (a file already in the folder).</param>
    /// <param name="friends">Whether it's about a friend's feed, not an own one: then it's limited.</param>
    public bool Keep(SyncAlarm alarm, IReadOnlyList<(string Name, ReadOnlyMemory<byte>? Bytes, string? CopyFrom)> evidence, bool friends = false)
    {
        ArgumentNullException.ThrowIfNull(alarm);
        ArgumentNullException.ThrowIfNull(evidence);
        string key = Key(alarm, evidence);
        string relative = Path.Combine(".local", "quarantine", "sync", alarm.Owner.ToString(), alarm.Feed.Name, $"{alarm.Kind.ToString().ToLowerInvariant()}-{key}");
        string directory = Path.Combine(options.Folder, relative);
        DateTimeOffset time;
        lock (_lock)
        {
            if (Directory.Exists(directory) || (friends && Recent(alarm.Owner) >= AlarmsPerFriend))
            {
                return false;
            }

            // Written aside first and moved in place at once, so a crash never leaves a half-kept alarm that would hide it.
            string temporary = directory + ".new";
            PatientFile.DeleteDirectory(temporary);
            Directory.CreateDirectory(temporary);
            foreach ((string name, ReadOnlyMemory<byte>? bytes, string? copyFrom) in evidence)
            {
                string target = Path.Combine(temporary, SafeName(name));
                if (bytes is ReadOnlyMemory<byte> b)
                {
                    File.WriteAllBytes(target, b.ToArray());
                }
                else if (copyFrom is not null && File.Exists(copyFrom) && (!friends || new FileInfo(copyFrom).Length <= FriendEvidenceBytes))
                {
                    File.Copy(copyFrom, target);
                }
            }

            time = clock.GetUtcNow();
            File.WriteAllBytes(Path.Combine(temporary, "alarm.json"), Jcs.SerializeUtf8(new JsonObject([
                new("kind", new JsonString(alarm.Kind.ToString().ToLowerInvariant())),
                new("owner", new JsonString(alarm.Owner.ToString())),
                new("feed", new JsonString(alarm.Feed.Name)),
                new("device", alarm.Device is SigningKey d ? new JsonString(d.ToString()) : JsonNull.Instance),
                new("detail", new JsonString(alarm.Detail)),
                new("time", new JsonString(Rfc3339.Format(time))),
            ])));
            PatientFile.MoveDirectory(temporary, directory);
        }

        Raised?.Invoke(this, alarm with { Evidence = relative.Replace(Path.DirectorySeparatorChar, '/'), Time = time });
        return true;
    }

    /// <summary>How many alarms about <paramref name="owner"/>'s feeds were kept in the last <see cref="AlarmWindow"/>.</summary>
    private int Recent(IdentityKey owner)
    {
        string directory = Path.Combine(options.Folder, ".local", "quarantine", "sync", owner.ToString());
        DateTimeOffset since = clock.GetUtcNow() - AlarmWindow;
        return !Directory.Exists(directory) ? 0 : Directory.EnumerateFiles(directory, "alarm.json", SearchOption.AllDirectories).Count(f => ReadTime(f) > since);
    }

    private static DateTimeOffset ReadTime(string alarm) =>
        StrictJson.TryParse(File.ReadAllBytes(alarm), out JsonValue? value, out _) && value is JsonObject o && Rfc3339.TryParse(o.GetString("time"), out DateTimeOffset time) ? time : default;

    /// <summary>Every alarm kept so far, newest first, read back from each <c>alarm.json</c>; unreadable ones are skipped.</summary>
    public IReadOnlyList<SyncAlarm> List()
    {
        string root = Path.Combine(options.Folder, ".local", "quarantine", "sync");
        List<SyncAlarm> alarms = [];
        lock (_lock)
        {
            foreach (string file in Directory.Exists(root) ? Directory.EnumerateFiles(root, "alarm.json", SearchOption.AllDirectories) : [])
            {
                if (StrictJson.TryParse(File.ReadAllBytes(file), out JsonValue? value, out _) && value is JsonObject o
                    && Enum.TryParse(o.GetString("kind"), ignoreCase: true, out SyncAlarmKind kind)
                    && IdentityKey.TryParse(o.GetString("owner"), out IdentityKey owner) && FeedName.TryParse(o.GetString("feed"), out FeedName? feed)
                    && o.GetString("detail") is string detail && Rfc3339.TryParse(o.GetString("time"), out DateTimeOffset time))
                {
                    SigningKey? device = SigningKey.TryParse(o.GetString("device"), out SigningKey d) ? d : null;
                    string evidence = Path.GetRelativePath(options.Folder, Path.GetDirectoryName(file)!).Replace(Path.DirectorySeparatorChar, '/');
                    alarms.Add(new SyncAlarm(kind, owner, feed, device, detail, evidence) { Time = time });
                }
            }
        }

        return [.. alarms.OrderByDescending(a => a.Time)];
    }

    /// <summary>
    /// The files kept with every alarm of <paramref name="kind"/> about <paramref name="feed"/>, unchecked: whoever uses
    /// them verifies them as if they had just arrived.
    /// </summary>
    public IReadOnlyList<byte[]> Evidence(SyncAlarmKind kind, IdentityKey owner, FeedName feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        string directory = Path.Combine(options.Folder, ".local", "quarantine", "sync", owner.ToString(), feed.Name);
        lock (_lock)
        {
            return !Directory.Exists(directory)
                ? []
                : [.. Directory.EnumerateDirectories(directory, $"{kind.ToString().ToLowerInvariant()}-*").Order(StringComparer.Ordinal)
                    .Where(d => !d.EndsWith(".new", StringComparison.Ordinal))
                    .SelectMany(Directory.EnumerateFiles)
                    .Where(f => Path.GetFileName(f) != "alarm.json" && new FileInfo(f).Length <= Core.Limits.MessageBytes)
                    .Select(File.ReadAllBytes)];
        }
    }

    /// <summary>The same alarm with the same evidence is the same entry, whichever order the evidence comes in.</summary>
    private static string Key(SyncAlarm alarm, IReadOnlyList<(string Name, ReadOnlyMemory<byte>? Bytes, string? CopyFrom)> evidence)
    {
        IEnumerable<string> parts = evidence
            .Select(e => e.Bytes is ReadOnlyMemory<byte> b ? Hashing.Blake3(b.Span).ToString() : $"{e.Name}:{(e.CopyFrom is not null && File.Exists(e.CopyFrom) ? new FileInfo(e.CopyFrom).Length : -1)}")
            .Order(StringComparer.Ordinal)
            .Prepend($"{alarm.Kind}|{alarm.Device}|{alarm.Detail}");
        return Hashing.Blake3(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", parts))).ToHex()[..16];
    }

    /// <summary>A file name from an evidence name (a feed path or a label), with no directories.</summary>
    private static string SafeName(string name)
    {
        string flat = name.Replace('/', '_').Replace('\\', '_');
        return string.Concat(flat.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_'));
    }
}
