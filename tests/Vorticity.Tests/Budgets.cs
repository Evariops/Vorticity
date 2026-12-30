// The budgets the tests set are often far under what a host may: a few pages, so that a few thousand rows fill them.
using System;
using System.Numerics;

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
            : new QueryMemoryBudget(bytes, (int)BitOperations.RoundUpToPowerOf2((ulong)Math.Max(1_024, bytes / 256)));
}
