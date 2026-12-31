using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Dataset;

// The partitions of a dataset as sections of its rows: a group by the partition's column has all its rows in one.
internal sealed partial class DatasetScanSource
{
    /// <summary>The sections a lane folds, about: enough for the last lane to end with the others, few enough to cost no table each.</summary>
    private const int SectionsPerLane = 4;

    /// <inheritdoc/>
    public async ValueTask<RowRange[][]?> SectionsAsync(ScanSpec spec, IReadOnlyList<Aggregating.ColumnShape> keys, int degree, CancellationToken cancellationToken)
    {
        if (degree <= 1 || spec.OrderPath is not null || _version.Schema.Cut is not { Path: { } path } cut || cut.Column.Kind == DTypeKind.Primitive && cut.Column.PType.IsFloat()
            || !Decides(keys, path, cut))
        {
            return null;
        }

        SummaryPruner? pruner = spec.Options.UseStatistics && spec.Filter is { } filter ? new SummaryPruner(AsScansRead(filter)) : null;
        long from = spec.Rows?.Start ?? 0;
        long to = spec.Rows?.End ?? long.MaxValue;
        Dictionary<FilterLiteral, Section> partitions = [];
        long total = 0;
        await foreach (PositionedObject held in _version.WalkAsync(pruner, from, to, null, cancellationToken).ConfigureAwait(false))
        {
            RowRange rows = new RowRange(System.Math.Max(from, held.FirstRow), System.Math.Min(to, held.FirstRow + held.Entry.Rows));
            if (rows.IsEmpty)
            {
                continue;
            }

            if (cut.Single(held.Entry.Summaries) is not { } partition)
            {
                // Rows of several partitions, or of none the summaries prove.
                return null;
            }

            if (!partitions.TryGetValue(partition, out Section? section))
            {
                partitions.Add(partition, section = new Section());
            }

            section.Add(rows);
            total += rows.Length;
        }

        List<Section> largest = [.. partitions.Values];
        largest.Sort(static (left, right) => right.Rows.CompareTo(left.Rows));
        if (largest.Count < 2 || largest[0].Rows > total / degree * 5 / 4)
        {
            // One lane would still fold the largest partition once the others are done: its rows are better shared.
            return null;
        }

        // Small partitions share a table, each going where the fewest rows are.
        PriorityQueue<Section, long> lanes = new PriorityQueue<Section, long>();
        for (int at = 0; at < largest.Count; at++)
        {
            Section section = largest[at];
            if (at >= degree * SectionsPerLane)
            {
                Section fewest = lanes.Dequeue();
                fewest.Take(section);
                section = fewest;
            }

            lanes.Enqueue(section, section.Rows);
        }

        List<Section> sections = [];
        while (lanes.TryDequeue(out Section? section, out _))
        {
            sections.Add(section);
        }

        sections.Reverse();
        return [.. sections.ConvertAll(static section => section.Ranges.ToArray())];
    }

    /// <summary>Whether one of <paramref name="keys"/> says which partition a row is in: the column <paramref name="cut"/> reads, or the partition's own function of it.</summary>
    private static bool Decides(IReadOnlyList<Aggregating.ColumnShape> keys, string path, ValueCut cut)
    {
        foreach (Aggregating.ColumnShape key in keys)
        {
            if (key.Path == path && (key.Field is ColumnFieldExpr
                || (key.Field is FunctionFieldExpr { Column: ColumnFieldExpr } read && cut.Partition.Function is { } function && read.Function.Text == function.Text)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Rows that share no group with another section's: ranges, those that touch as one.</summary>
    private sealed class Section
    {
        internal List<RowRange> Ranges { get; } = [];

        internal long Rows { get; private set; }

        internal void Add(RowRange rows)
        {
            Rows += rows.Length;
            if (Ranges.Count > 0 && Ranges[^1].End == rows.Start)
            {
                Ranges[^1] = new RowRange(Ranges[^1].Start, rows.End);
                return;
            }

            Ranges.Add(rows);
        }

        internal void Take(Section other)
        {
            foreach (RowRange rows in other.Ranges)
            {
                Add(rows);
            }
        }
    }
}
