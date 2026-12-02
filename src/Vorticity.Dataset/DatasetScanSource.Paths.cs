using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Dataset;

internal sealed partial class DatasetScanSource : IPathsCapability
{
    /// <summary>Its: the objects a job wrote keep the paths the handle that compacted declared, and are asked one by one.</summary>
    internal override IPathsCapability? Paths => this;

    /// <summary>
    /// The trees of the objects that answer a group by prefixes of one emitter whole: the filter names the emitter by an
    /// equality on each of its columns, and the object's summaries prove the rest true over its every row; no delete marked
    /// a row of it; its columns are the version's in their places; and it keeps the paths of the question's lists from its
    /// end with every measure it sums. Such an object whose paths name no such emitter holds no row of it: it answers with
    /// no tree. One whose emitter's tree left out a node is read as rows, as any other.
    /// </summary>
    public async ValueTask<PathAnswer?> AnswerPathsAsync(ScanSpec spec, PathQuestion question, ScanCounters counters, CancellationToken cancellationToken)
    {
        if (spec.MatchesNothing || spec.Filter is not { } filter || !_version.MayKeepCounts)
        {
            return null;
        }

        // The equalities that may name an emitter, by the column they fix; the rest, which an object's summaries prove.
        DType schema = _version.Schema.DType;
        List<VortexExpr> conjuncts = [];
        GroupPredicates.Conjuncts(filter, conjuncts);
        Dictionary<int, FilterLiteral> fixes = [];
        List<VortexExpr> rest = [];
        foreach (VortexExpr conjunct in conjuncts)
        {
            if (conjunct is ComparisonExpr { Field: ColumnFieldExpr column, Op: ComparisonOp.Equal } equality
                && schema.IndexOfField(column.Path) is int field and >= 0 && fixes.TryAdd(field, equality.Value))
            {
                continue;
            }

            rest.Add(conjunct);
        }

        if (fixes.Count == 0)
        {
            return null;
        }

        SummaryPruner? others = GroupPredicates.And(null, rest) is { } left ? new SummaryPruner(left) : null;
        SummaryPruner pruner = new SummaryPruner(filter);
        List<PathAnswered> trees = [];
        List<RowRange> rows = [];

        // The rollups that answer, of the highest rank first, none covering another's objects: each in place of every object
        // it covers, which the walk below passes over.
        List<RollupEntry> chosen = await RollupsAsync(question, schema, fixes, pruner, others, trees, counters, cancellationToken).ConfigureAwait(false);
        await foreach (PositionedObject held in _version.WalkAsync(pruner, 0, long.MaxValue, null, cancellationToken).ConfigureAwait(false))
        {
            ObjectEntry entry = held.Entry;
            if (Covered(chosen, held))
            {
                rows.Add(new RowRange(held.FirstRow, held.FirstRow + entry.PhysicalRows));
                continue;
            }

            if (entry.HasDeletions || entry.Contents is not { DirectoryRegion: not null } || !_version.Schema.Holds(entry)
                || (others is not null && !others.MustMatch(held.Summaries(_version.Schema.Key).Columns, entry.PhysicalRows)))
            {
                continue;
            }

            if (await _dataset.ReadPathCountsAsync(entry, question.Lists[0], cancellationToken, counters).ConfigureAwait(false) is not { } counts
                || !Answers(counts, question, out int[] measureOf) || Key(counts, schema, fixes) is not { } key)
            {
                continue;
            }

            int emitter = counts.Find(key);
            if (emitter >= 0 && !counts.IsComplete(emitter))
            {
                continue;
            }

            // An emitter the object's paths do not name has no row in it: the object answers with nothing.
            if (emitter >= 0)
            {
                trees.Add(new PathAnswered(counts, counts.TreeOf(emitter), measureOf));
            }

            rows.Add(new RowRange(held.FirstRow, held.FirstRow + entry.PhysicalRows));
        }

        return rows.Count == 0 ? null : new PathAnswer(trees, rows);
    }

    /// <summary>
    /// The rollups whose paths answer the question, of the highest rank first, none covering a key of its level another covers:
    /// those the filter may match, whose summaries prove its conjuncts other than the emitter's true over every row they cover,
    /// and whose tree of the emitter is whole or absent; their trees added to <paramref name="trees"/>. A rollup covers objects
    /// no commit changed since, a commit that changes one taking the rollup away.
    /// </summary>
    private async ValueTask<List<RollupEntry>> RollupsAsync(
        PathQuestion question, DType schema, Dictionary<int, FilterLiteral> fixes, SummaryPruner pruner, SummaryPruner? others,
        List<PathAnswered> trees, ScanCounters counters, CancellationToken cancellationToken)
    {
        List<RollupEntry> chosen = [];
        if (_version.Levels.Rollups.IsEmpty)
        {
            return chosen;
        }

        foreach (RollupEntry rollup in await _version.RollupsAsync(cancellationToken).ConfigureAwait(false))
        {
            if (rollup.PathsOf(question.Lists[0]) is null || !pruner.MayMatch(rollup.Summaries.Columns, rollup.Rows) || Overlaps(chosen, rollup)
                || (others is not null && !others.MustMatch(rollup.Summaries.Columns, rollup.Rows)))
            {
                continue;
            }

            if (await _dataset.ReadRollupPathsAsync(rollup, question.Lists[0], counters, cancellationToken).ConfigureAwait(false) is not { } counts
                || !Answers(counts, question, out int[] measureOf) || Key(counts, schema, fixes) is not { } key)
            {
                continue;
            }

            int emitter = counts.Find(key);
            if (emitter >= 0 && !counts.IsComplete(emitter))
            {
                continue;
            }

            chosen.Add(rollup);
            if (emitter >= 0)
            {
                trees.Add(new PathAnswered(counts, counts.TreeOf(emitter), measureOf));
            }
        }

        return chosen;
    }

    /// <summary>Whether <paramref name="rollup"/> covers a key of its level a rollup of <paramref name="chosen"/> covers.</summary>
    private static bool Overlaps(List<RollupEntry> chosen, RollupEntry rollup)
    {
        foreach (RollupEntry taken in chosen)
        {
            if (taken.Level == rollup.Level
                && taken.FirstKey.Span.SequenceCompareTo(rollup.LastKey.Span) <= 0
                && rollup.FirstKey.Span.SequenceCompareTo(taken.LastKey.Span) <= 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a rollup of <paramref name="chosen"/> covers the object <paramref name="held"/>.</summary>
    private static bool Covered(List<RollupEntry> chosen, in PositionedObject held)
    {
        foreach (RollupEntry rollup in chosen)
        {
            if (rollup.Level == held.Level && rollup.Covers(held.TreeKey.Span))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether <paramref name="counts"/> keep the paths of the question's lists from its end, and each measure it sums, at the place <paramref name="measureOf"/> gives.</summary>
    private static bool Answers(PathCounts counts, PathQuestion question, out int[] measureOf)
    {
        measureOf = new int[question.Measures.Length];
        if (counts.End != question.End || !counts.ListFields.AsSpan().SequenceEqual(question.Lists))
        {
            return false;
        }

        for (int m = 0; m < measureOf.Length; m++)
        {
            measureOf[m] = Array.IndexOf(counts.MeasureFields, question.Measures[m]);
            if (measureOf[m] < 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The emitter the equalities name, composed as the writer composes it: each of the paths' emitter columns' value, its
    /// validity, its length and its bytes, text and binary as they are, an integer at its column's width; null when an
    /// emitter column is not fixed, or by a value of another kind.
    /// </summary>
    private static byte[]? Key(PathCounts counts, DType schema, Dictionary<int, FilterLiteral> fixes)
    {
        List<byte> key = [];
        Span<byte> number = stackalloc byte[sizeof(ulong)];
        Span<byte> length = stackalloc byte[sizeof(int)];
        foreach (int field in counts.ByFields)
        {
            if (!fixes.TryGetValue(field, out FilterLiteral value) || field >= schema.FieldCount)
            {
                return null;
            }

            DType type = schema.GetField(field);
            scoped ReadOnlySpan<byte> bytes;
            if (type.Kind is DTypeKind.Utf8 or DTypeKind.Binary && value.Kind == FilterLiteralKind.Bytes)
            {
                bytes = value.BytesValue;
            }
            else if (type.Kind == DTypeKind.Primitive && type.PType.IsInteger() && value.Kind is FilterLiteralKind.Signed or FilterLiteralKind.Unsigned)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(number, value.Kind == FilterLiteralKind.Signed ? unchecked((ulong)value.SignedValue) : value.UnsignedValue);
                bytes = number[..type.PType.ByteWidth()];
            }
            else
            {
                return null;
            }

            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            key.Add(1);
            key.AddRange(length);
            key.AddRange(bytes);
        }

        return [.. key];
    }
}
