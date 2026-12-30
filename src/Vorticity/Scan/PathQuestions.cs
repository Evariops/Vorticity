using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Types.Variants;

namespace Vorticity.Scanning;

/// <summary>A variant column whose paths a question asks for, and the tally they go to.</summary>
/// <param name="Field">The column.</param>
/// <param name="Tally">Where its paths are tallied.</param>
internal sealed record PathColumn(FieldExpr Field, PathTally Tally);

/// <summary>
/// A question for the paths of variant columns among the rows a scan keeps (<see cref="IRowsCapability.PathsAsync"/>): the
/// columns, whether only exact counts are taken, and the memory a census holds its counts under.
/// </summary>
/// <param name="Columns">The columns, each with its tally.</param>
/// <param name="Exact">Whether every count is exact: the rows a directory would estimate, or had left paths of out, are counted.</param>
/// <param name="Memory">What a census reserves its counts under; null for none.</param>
internal sealed record PathsQuestion(PathColumn[] Columns, bool Exact, QueryMemory? Memory)
{
    /// <summary>What the question reads, counted as it reads; one for every copy of it.</summary>
    internal PathsReads Reads { get; } = new PathsReads();

    /// <summary>The same question with tallies and reads of its own, for a part of the source answered beside the others.</summary>
    internal PathsQuestion Alone() =>
        new PathsQuestion(Array.ConvertAll(Columns, column => new PathColumn(column.Field, new PathTally())), Exact, Memory);

    /// <summary>Adds to this question's tallies and reads what <paramref name="part"/>, one of its <see cref="Alone"/>, counted.</summary>
    internal void Take(PathsQuestion part)
    {
        for (int c = 0; c < Columns.Length; c++)
        {
            Columns[c].Tally.Merge(part.Columns[c].Tally);
        }

        Reads.Add(part.Reads);
    }
}

/// <summary>What a question for the paths reads, counted as it reads (<see cref="PathsReading"/>).</summary>
internal sealed class PathsReads
{
    internal int Directories;
    internal int Unopened;
    internal int EdgeGranules;
    internal long EdgeRows;
    internal int Censuses;
    internal long CensusRows;

    /// <summary>Adds what <paramref name="other"/> read.</summary>
    internal void Add(PathsReads other)
    {
        Directories += other.Directories;
        Unopened += other.Unopened;
        EdgeGranules += other.EdgeGranules;
        EdgeRows += other.EdgeRows;
        Censuses += other.Censuses;
        CensusRows += other.CensusRows;
    }

    /// <summary>What was read so far.</summary>
    internal PathsReading Reading() => new PathsReading(Directories, Unopened, EdgeGranules, EdgeRows, Censuses, CensusRows);
}

/// <summary>The paths of variant columns among the rows a scan keeps: the question asked of a source, and the census any source answers it by.</summary>
internal static class PathQuestions
{
    /// <summary>
    /// The paths of each of <paramref name="columns"/> among the rows <paramref name="query"/> keeps, asked of
    /// <paramref name="source"/>, in the order of the columns.
    /// </summary>
    /// <exception cref="ArgumentException">A column is not a variant column of the scan.</exception>
    internal static async ValueTask<VariantPaths[]> AskAsync(
        ScanSource source, LogicalQuery query, IReadOnlyList<ColumnSym> columns, PathsOptions? options, ScanCounters counters, CancellationToken cancellationToken)
    {
        bool exact = options?.Exact ?? false;
        FieldMaskBuilder mask = new FieldMaskBuilder();
        string[] names = new string[columns.Count];
        PathColumn[] asked = new PathColumn[columns.Count];
        for (int c = 0; c < asked.Length; c++)
        {
            ColumnSym column = columns[c];
            if (column.Field is not ColumnFieldExpr || column.Type.Kind != VortexTypeKind.Variant || column.FieldPath.Length == 0)
            {
                throw new ArgumentException($"'{column.Field.Path}' is not a variant column of the scan: the paths are those of a variant column.", nameof(columns));
            }

            mask.Include(column.FieldPath);
            names[c] = column.Field.Path;
            asked[c] = new PathColumn(column.Field, new PathTally());
        }

        LogicalQuery paths = query with { Shape = new PathsShape(names, exact), Reads = mask.Build() };
        // The columns read whole, never through the keys a filter on them reads alone.
        ScanSpec spec = paths.Spec().Reading(Array.ConvertAll(asked, column => column.Field));
        PathsReads reads = new PathsReads();
        if (!spec.MatchesNothing)
        {
            // Where the question starts: its memory goes down with the spec to the sources that read it.
            using QueryMemory memory = QueryMemory.Start(source.Session);
            using QueryMemory.Doing running = memory.Runs();
            PathsQuestion question = new PathsQuestion(asked, exact, memory);
            await source.Rows.PathsAsync(spec.Under(memory), question, counters, cancellationToken).ConfigureAwait(false);
            reads = question.Reads;
        }

        VariantPaths[] answers = new VariantPaths[asked.Length];
        for (int c = 0; c < answers.Length; c++)
        {
            answers[c] = asked[c].Tally.ToPaths(names[c], reads.Reading());
        }

        return answers;
    }

    /// <summary>
    /// Counts into the tallies of <paramref name="columns"/>, each a column of <paramref name="question"/>, the paths of the rows of
    /// <paramref name="batches"/> their selections keep, each column found in a batch by its field; its counts held under the
    /// question's memory while they grow, and added to the tallies, which hold the answer, once it has no room for more. A shredded column handed over as its shredding holds it
    /// (<see cref="ScanBuilder.ForCensus"/>) is counted so (<see cref="ApartCensus"/>), a column of values whole row by row.
    /// </summary>
    internal static async ValueTask CountAsync(
        IAsyncEnumerable<RecordBatch> batches, PathsQuestion question, IReadOnlyList<PathColumn> columns, CancellationToken cancellationToken)
    {
        PathCensus[] census = new PathCensus[columns.Count];
        EdgeCounts?[] shredded = new EdgeCounts?[columns.Count];
        ulong[] words = [];
        for (int c = 0; c < census.Length; c++)
        {
            census[c] = new PathCensus();
        }

        question.Reads.Censuses++;
        using CensusMemory memory = new CensusMemory(question.Memory);
        try
        {
            await foreach (RecordBatch batch in batches.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                long keys = 0;
                question.Reads.CensusRows += batch.SelectedRows;
                for (int c = 0; c < census.Length; c++)
                {
                    int node = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, columns[c].Field, batch.RowCount);
                    if (ApartCensus.IsGroup(batch.Arena, node))
                    {
                        EdgeCounts counts = shredded[c] ??= new EdgeCounts(PathCensus.MaxKeys * 2);
                        ApartCensus.Add(batch.Arena, node, batch.RowCount, Kept(batch, ref words, out ReadOnlySpan<ulong> none), none, counts);
                    }
                    else
                    {
                        census[c].Add(PathCensus.Prepare(batch.Arena, node, batch.RowCount), batch.SelectionWords);
                    }

                    keys += census[c].HeldKeys + (shredded[c]?.Count ?? 0);
                }

                if (!await memory.TryHoldAsync(keys, cancellationToken).ConfigureAwait(false))
                {
                    Tally();
                    memory.LetGo();
                }
            }

            Tally();
        }
        finally
        {
            foreach (PathCensus counted in census)
            {
                counted.Release();
            }
        }

        // What the censuses counted goes to the answer, and they start again from nothing.
        void Tally()
        {
            for (int c = 0; c < census.Length; c++)
            {
                columns[c].Tally.AddCensus(census[c]);
                census[c].Release();
                census[c] = new PathCensus();
                if (shredded[c] is { } counts)
                {
                    columns[c].Tally.AddCounted(counts);
                    shredded[c] = null;
                }
            }
        }
    }

    /// <summary>
    /// The rows of <paramref name="batch"/> its selection keeps, a bit each, the bits past them clear, in
    /// <paramref name="words"/>, grown as it must; and as many clear words after them, the rows of no census.
    /// </summary>
    private static ReadOnlySpan<ulong> Kept(RecordBatch batch, ref ulong[] words, out ReadOnlySpan<ulong> none)
    {
        int count = (batch.RowCount + 63) >> 6;
        if (words.Length < 2 * count)
        {
            words = new ulong[2 * count];
        }

        Span<ulong> kept = words.AsSpan(0, count);
        ReadOnlySpan<ulong> selection = batch.SelectionWords;
        if (selection.IsEmpty)
        {
            kept.Fill(ulong.MaxValue);
        }
        else
        {
            selection[..count].CopyTo(kept);
        }

        if ((batch.RowCount & 63) != 0)
        {
            kept[^1] &= (1UL << (batch.RowCount & 63)) - 1;
        }

        Span<ulong> clear = words.AsSpan(count, count);
        clear.Clear();
        none = clear;
        return kept;
    }
}

/// <summary>What the censuses of a question hold of its memory, by the keys they count, given back once disposed.</summary>
internal sealed class CensusMemory(QueryMemory? memory) : IDisposable
{
    /// <summary>The bytes a census holds for each key it counts, its counts and its name.</summary>
    private const long KeyBytes = 512;

    private long _held;

    /// <summary>
    /// Holds what censuses of <paramref name="keys"/> keys do, in turn when others hold the memory: false, and nothing more
    /// held, once nothing else goes on that would give some back. What they counted then goes where it takes less.
    /// </summary>
    internal async ValueTask<bool> TryHoldAsync(long keys, CancellationToken cancellationToken)
    {
        long more = (keys * KeyBytes) - _held;
        if (more <= 0 || memory is null)
        {
            return true;
        }

        using MemoryStep step = memory.Step();
        if (!await step.RoomAsync(more, cancellationToken, gives: _held).ConfigureAwait(false))
        {
            return false;
        }

        step.Keep();
        memory.Measure(more);
        _held += more;
        return true;
    }

    /// <summary>Holds what censuses of <paramref name="keys"/> keys do, and no more, whatever the budget has left: counts the question goes on with to its end.</summary>
    internal void Hold(long keys)
    {
        LetGo();
        _held = memory is null ? 0 : keys * KeyBytes;
        memory?.HoldOn(_held);
    }

    /// <summary>Gives back what the censuses held.</summary>
    internal void LetGo()
    {
        memory?.LetGo(_held);
        _held = 0;
    }

    public void Dispose() => LetGo();
}
