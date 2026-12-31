using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Paging;

/// <summary>
/// Sorted runs too many for one merge to read at once, merged by levels first: each level merges consecutive groups of them
/// into one each, in order, and writes what they hold once; a run left alone at a level's end is carried to the next.
/// </summary>
internal static class RunLevels
{
    /// <summary>
    /// <paramref name="runs"/>, or fewer that hold the same in the same order: as many as one merge reads at once, which
    /// <paramref name="most"/> says of those of a level, two at least.
    /// </summary>
    /// <param name="runs">The runs, left as they are.</param>
    /// <param name="most">How many of the runs given one merge reads at once.</param>
    /// <param name="merge">Merges some of them into one, and lets go of them.</param>
    /// <param name="cancellationToken">Cancels the merges.</param>
    internal static async ValueTask<List<T>> ReduceAsync<T>(
        List<T> runs, Func<IReadOnlyList<T>, int> most, Func<List<T>, CancellationToken, ValueTask<T>> merge, CancellationToken cancellationToken)
    {
        while (most(runs) is int atOnce && runs.Count > atOnce)
        {
            List<T> merged = [];
            for (int first = 0; first < runs.Count; first += atOnce)
            {
                List<T> group = runs.GetRange(first, Math.Min(atOnce, runs.Count - first));
                merged.Add(group.Count == 1 ? group[0] : await merge(group, cancellationToken).ConfigureAwait(false));
            }

            runs = merged;
        }

        return runs;
    }
}
