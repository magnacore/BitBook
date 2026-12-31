// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon.Sync;

/// <summary>
/// How much one round of fetching may still take (TODO 5.10a): never more than the folder's own limit, and never the last
/// <see cref="MediaPolicy.ReserveBytes"/> of the disk. What was granted counts at once, so many files fetched in one round
/// can't pass the limit together.
/// </summary>
/// <param name="limit">The most the folder may hold, in bytes.</param>
/// <param name="held">What it holds at the start of the round.</param>
/// <param name="free">The free bytes on its disk now, or <see langword="null"/> if they can't be measured.</param>
internal sealed class SpaceBudget(long limit, long held, Func<long>? free)
{
    private long _held = held;

    /// <summary>How many files were refused.</summary>
    public int Refused { get; private set; }

    /// <summary>Takes <paramref name="size"/> bytes, if they fit.</summary>
    public bool TryTake(long size)
    {
        if (size > limit - _held || (free is not null && free() - size < MediaPolicy.ReserveBytes))
        {
            Refused++;
            return false;
        }

        _held += size;
        return true;
    }
}
