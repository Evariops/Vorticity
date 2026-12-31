// The budgets the tests set are often far under what a host may: a few pages, so that a few thousand rows fill them.
using System;
using System.Numerics;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests;

/// <summary>Memory budgets of any size, for tests.</summary>
internal static class Budgets
{
    /// <summary>
    /// A budget of <paramref name="bytes"/>: as a host makes it from its least, 4 MiB, under the process's; below, one apart
    /// from the process's, cut in as many pages.
    /// </summary>
    internal static QueryMemoryBudget Of(long bytes) =>
        bytes >= QueryMemoryBudget.LeastBytes
            ? new QueryMemoryBudget(bytes)
            : Apart(bytes);

    /// <summary>A budget of <paramref name="bytes"/> under <paramref name="process"/>, which stands for the process's; apart from any without it.</summary>
    internal static QueryMemoryBudget Of(long bytes, QueryMemoryBudget? process) => process is null ? Apart(bytes) : new QueryMemoryBudget(bytes, process);

    /// <summary>A budget of <paramref name="bytes"/> that no other bounds, cut in 256 pages, of a mebibyte at most.</summary>
    private static QueryMemoryBudget Apart(long bytes) =>
        new QueryMemoryBudget(bytes, (int)BitOperations.RoundUpToPowerOf2((ulong)Math.Clamp(bytes / 256, 1_024, 1 << 20)));

    /// <summary>
    /// Holds <paramref name="bytes"/> of <paramref name="budget"/> until disposed, as a query that gives nothing back would:
    /// what the questions of a test then lack for good, and not for a refusal alone.
    /// </summary>
    internal static IDisposable Press(QueryMemoryBudget budget, long bytes)
    {
        Work work = budget.Engine.Begin(budget.Ceiling);
        Assert.True(work.Own.Owing.TryTake(bytes));

        // Its caller never comes back: nobody waits for it to end.
        _ = work.AtCaller();
        return work;
    }
}
