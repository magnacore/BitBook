// SPDX-License-Identifier: GPL-3.0-or-later
using System.Globalization;
using BitBook.Core.Encodings;

namespace BitBook.Daemon.Publishing;

/// <summary>
/// <c>.local/receipts.log</c>: when this device received each batch of another own device's chain. Revocation sets
/// <c>last_seq</c> by the owner's own receive times (SPEC §3.2), never by the lost device's claimed time, and not by file
/// dates, which a copy or a restore of the folder changes. One line per batch (<c>feed-id signer seq unix-ms</c>),
/// appended by <see cref="FeedWriter"/> under its lock. It's a local log (SPEC §4.2): if it's lost, revocation falls back
/// to the batch files' dates.
/// </summary>
public static class ReceiptLog
{
    private const string FileName = "receipts.log";

    /// <summary>Appends one line per batch, received at <paramref name="at"/>.</summary>
    public static void Append(string folder, IEnumerable<(Key32 Feed, SigningKey Signer, long Seq)> batches, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(batches);
        string ms = at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        string lines = string.Concat(batches.Select(b => $"{b.Feed.ToHex()} {b.Signer} {b.Seq.ToString(CultureInfo.InvariantCulture)} {ms}\n"));
        if (lines.Length == 0)
        {
            return;
        }

        string path = Path.Combine(folder, ".local", FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.AppendAllText(path, lines);
    }

    /// <summary>The first receive time of every batch logged; unreadable lines are skipped.</summary>
    public static IReadOnlyDictionary<(Key32 Feed, SigningKey Signer, long Seq), DateTimeOffset> Read(string folder)
    {
        string path = Path.Combine(folder, ".local", FileName);
        Dictionary<(Key32, SigningKey, long), DateTimeOffset> times = [];
        if (!File.Exists(path))
        {
            return times;
        }

        foreach (string line in File.ReadLines(path))
        {
            string[] parts = line.Split(' ');
            if (parts.Length == 4 && parts[0].Length == 64 && SigningKey.TryParse(parts[1], out SigningKey signer)
                && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out long seq)
                && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out long ms))
            {
                try
                {
                    times.TryAdd((new Key32(Convert.FromHexString(parts[0])), signer, seq), DateTimeOffset.FromUnixTimeMilliseconds(ms));
                }
                catch (FormatException)
                {
                    // Not hex: a damaged line.
                }
            }
        }

        return times;
    }
}
