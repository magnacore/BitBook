// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Daemon.Sync;

namespace BitBook.Daemon.Tests;

/// <summary>What a storage device may still fetch in one round (TODO 5.10a).</summary>
public sealed class SpaceBudgetTests
{
    [Fact]
    public void ARoundNeverPassesTheFoldersLimit()
    {
        SpaceBudget budget = new(limit: 100, held: 40, free: null);

        Assert.True(budget.TryTake(50));
        Assert.False(budget.TryTake(11)); // 90 are held now, though nothing is on the disk yet.
        Assert.True(budget.TryTake(10));
        Assert.False(budget.TryTake(1));
        Assert.Equal(2, budget.Refused);
    }

    [Fact]
    public void AFolderAlreadyPastItsLimitTakesNothingMore()
    {
        Assert.False(new SpaceBudget(limit: 100, held: 140, free: null).TryTake(1));
    }

    [Fact]
    public void TheLastGibibyteOfTheDiskStaysFree()
    {
        long free = MediaPolicy.ReserveBytes + 30;
        SpaceBudget budget = new(limit: long.MaxValue, held: 0, () => free);

        Assert.False(budget.TryTake(31));
        Assert.True(budget.TryTake(30));
        free -= 30;
        Assert.False(budget.TryTake(1));
    }
}
