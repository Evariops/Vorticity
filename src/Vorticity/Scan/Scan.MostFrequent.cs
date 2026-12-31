using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Execution;

namespace Vorticity;

public sealed partial class Scan<TRecord>
{
    /// <summary>
    /// The <paramref name="count"/> values <paramref name="column"/> holds most often, and the rows of each, in a memory that does
    /// not grow with the values: <c>await scan.MostFrequentAsync(r =&gt; r.Url, 10)</c>.
    /// </summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <param name="count">The values at most.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    /// <returns>
    /// The values, a null left out, with exact counts, the same at any degree; and what a value they leave out may have at the
    /// most (<see cref="FrequentValues{T}.MostLeftOut"/>).
    /// </returns>
    /// <remarks>
    /// <para>
    /// The rows are read twice, but for the result of a question, whose values are then all counted at once. Each lane first counts them in a small table, which forgets the rarest values as it fills: any
    /// value of more than a 16 384th of the rows is left there. The few that may be among the first are then counted exactly.
    /// Where the most frequent values are all rarer than that, fewer are given than asked, or none:
    /// <c>GroupBy(r =&gt; r.Url).OrderByDescending(g =&gt; g.Count()).Take(10)</c> gives them, in a memory that grows with the values.
    /// </para>
    /// <para>
    /// For the most frequent values of each group, count the pairs, and keep the first of each group:
    /// <see cref="TakeBy{TKey}(int, Func{Probe{TRecord}, Sym{TKey}})"/> over the counts.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> is not positive.</exception>
    public async ValueTask<FrequentValues<T>> MostFrequentAsync<T>(Func<Probe<TRecord>, Sym<T>> column, int count, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(column);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        Scan<TRecord> second = Again();
        AggregationQuery counted = Counts(this, column);
        AggregationPlan plan = counted.Plan;

        // The result of a question is read once: every value of it is counted at that read.
        plan.KeepsFrequent = _source is not ResultScanSource;
        plan.Blocking = true;

        // The values that may be among the first, the most frequent first: each count lacks as many rows as were taken off at most.
        List<FrequentValue<T>> candidates = [];
        long rows = 0;
        long groups = 0;
        long least = 0;
        bool isOver = false;
        await foreach ((ArraySegment<T> values, ArraySegment<long> counts) in PartsAsync<T>(counted, cancellationToken).ConfigureAwait(false))
        {
            groups += counts.Count;
            for (int i = 0; i < counts.Count; i++)
            {
                rows += counts[i];
                isOver = isOver || (candidates.Count >= count && counts[i] + plan.LastLessened < least);
                if (!isOver && values[i] is { } value)
                {
                    candidates.Add(new FrequentValue<T>(value, counts[i]));
                    least = candidates.Count == count ? counts[i] : least;
                }
            }
        }

        long lessened = plan.LastLessened;
        rows += plan.LastForgotten;
        if (lessened == 0 && groups <= AggregationPlan.FrequentGroups)
        {
            // Nothing was forgotten, whatever the lanes: the counts are exact, and the values all there are.
            return Given(candidates, floor: 0);
        }

        // No count lost more rows than this: a value of more is among those left, whatever the lanes took off.
        long floor = rows / AggregationPlan.FrequentGroups;
        candidates.RemoveAll(candidate => candidate.Count + lessened <= floor);
        if (lessened == 0 || candidates.Count == 0)
        {
            return Given(candidates, floor);
        }

        List<FrequentValue<T>> found = [];

        // An In keeps no NaN, which is a value like another here.
        T[] among = [.. candidates.ConvertAll(static candidate => candidate.Value)];
        AggregationQuery exact = Counts(Array.Exists(among, IsNaN) ? second : second.Where(record => column(record).In(among)), column);
        await foreach ((ArraySegment<T> values, ArraySegment<long> counts) in PartsAsync<T>(exact, cancellationToken).ConfigureAwait(false))
        {
            for (int i = 0; i < counts.Count && counts[i] > floor && found.Count < count; i++)
            {
                if (values[i] is { } value)
                {
                    found.Add(new FrequentValue<T>(value, counts[i]));
                }
            }

            if (found.Count == count || (counts.Count > 0 && counts[^1] <= floor))
            {
                break;
            }
        }

        return Given(found, floor);

        FrequentValues<T> Given(List<FrequentValue<T>> values, long floor)
        {
            values.RemoveRange(Math.Min(count, values.Count), Math.Max(0, values.Count - count));
            return new FrequentValues<T>(values, rows, values.Count == count ? values[^1].Count : floor);
        }

        static bool IsNaN(T value) => value switch
        {
            double wide => double.IsNaN(wide),
            float single => float.IsNaN(single),
            Half half => Half.IsNaN(half),
            _ => false,
        };
    }

    /// <summary>The rows of each value of <paramref name="column"/>, the most first, then in the values' order.</summary>
    private static AggregationQuery Counts<T>(Scan<TRecord> scan, Func<Probe<TRecord>, Sym<T>> column) =>
        (AggregationQuery)scan.GroupBy(column).OrderByDescending(static g => g.Count()).Select(static g => (g.Key, g.Count())).Query;

    /// <summary>The values and the counts of <paramref name="query"/>, a batch at a time, until the next.</summary>
    private static async IAsyncEnumerable<(ArraySegment<T> Values, ArraySegment<long> Counts)> PartsAsync<T>(
        AggregationQuery query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        T[] values = [];
        long[] counts = [];
        IAsyncEnumerator<RecordBatch> batches = HeldSteps<RecordBatch>.OverAsync(query.BatchesAsync(cancellationToken), query.Session.Lanes, cancellationToken);
        await using (batches.ConfigureAwait(false))
        {
            while (await batches.MoveNextAsync().ConfigureAwait(false))
            {
                RecordBatch batch = batches.Current;
                int rows = batch.RowCount;
                if (values.Length < rows)
                {
                    (values, counts) = (new T[rows], new long[rows]);
                }

                Arrays.CanonicalNode root = batch.Arena.GetNode(batch.RootIndex);
                ResultValues.Copy(batch, batch.Arena, root.GetFieldIndex(0), query.Schema[0].Type, query.Session.Options.Extensions, values, query.RecordOf(0));
                ResultValues.Copy(batch, batch.Arena, root.GetFieldIndex(1), query.Schema[1].Type, query.Session.Options.Extensions, counts, record: null);
                yield return (new ArraySegment<T>(values, 0, rows), new ArraySegment<long>(counts, 0, rows));
            }
        }
    }

    /// <summary>The same scan, for another pass over its rows, which it counts with this one's.</summary>
    private Scan<TRecord> Again() => new Scan<TRecord>(_source, _counters)
    {
        _filter = _filter,
        _rows = _rows,
        _take = _take,
        _options = _options,
        _cancellation = _cancellation,
    };
}
