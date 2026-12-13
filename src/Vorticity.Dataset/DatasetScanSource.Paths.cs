using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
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
    /// equality on each of its columns, and the object's summaries prove the rest true over its every row, an equality on a
    /// column that is not one of the emitter's among the rest; no delete marked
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

        // The equalities that may name an emitter, by the column they fix; the rest, which an object's summaries prove. Which
        // columns name the emitter is known once an object's paths are read: an equality its key does not read is proven
        // with the rest (Unkeyed), or the filter would lose it.
        DType schema = _version.Schema.DType;
        List<VortexExpr> conjuncts = [];
        GroupPredicates.Conjuncts(filter, conjuncts);
        Dictionary<int, Fix> fixes = [];
        List<VortexExpr> rest = [];
        foreach (VortexExpr conjunct in conjuncts)
        {
            if (conjunct is ComparisonExpr { Field: ColumnFieldExpr column, Op: ComparisonOp.Equal } equality
                && schema.IndexOfField(column.Path) is int field and >= 0 && fixes.TryAdd(field, new Fix(equality.Value, conjunct)))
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
        Unkeyed unkeyed = new Unkeyed(fixes);
        List<PathAnswered> trees = [];
        List<RowRange> rows = [];

        // The rollups that answer, of the highest rank first, none covering another's objects: each in place of every object
        // it covers, which the walk below passes over.
        List<RollupEntry> chosen = await RollupsAsync(question, schema, fixes, unkeyed, pruner, others, trees, counters, cancellationToken).ConfigureAwait(false);

        // The paths of the next objects read while those before are answered, as the sparse indexes of a pruned scan are: each
        // object's two round trips cold, its directory then its region, waited one object after the other before. A covered
        // object takes its turn with no read, so that the rows come in the walk's order. A failure calls off the reads still
        // on their way, and awaits them.
        Ahead<(PositionedObject Held, IReadOnlyList<ColumnSummary>? Summaries), Indexes.PathCounts?> reading =
            new(DatasetScanBuilder.KeysAhead, "dataset.read_ahead", cancellationToken);
        await using (reading.ConfigureAwait(false))
        {
            await foreach (PositionedObject held in _version.WalkAsync(pruner, 0, long.MaxValue, null, cancellationToken).ConfigureAwait(false))
            {
                ObjectEntry entry = held.Entry;
                IReadOnlyList<ColumnSummary>? summaries = null;
                if (!Covered(chosen, held))
                {
                    if (entry.HasDeletions || entry.Contents is not { DirectoryRegion: not null } || !_version.Schema.Holds(entry))
                    {
                        continue;
                    }

                    summaries = held.Summaries(_version.Schema.Key).Columns;
                    if (others is not null && !others.MustMatch(summaries, entry.PhysicalRows))
                    {
                        continue;
                    }
                }

                if (!reading.HasRoom)
                {
                    Answer(await reading.NextAsync().ConfigureAwait(false));
                }

                reading.Begin((held, summaries), summaries is null ? default : _dataset.ReadPathCountsAsync(entry, question.Lists[0], reading.Token, counters));
            }

            while (reading.Count > 0)
            {
                Answer(await reading.NextAsync().ConfigureAwait(false));
            }
        }

        return rows.Count == 0 ? null : new PathAnswer(trees, rows);

        // The object's rows answered when it is covered, or when its paths name the emitter whole or not at all.
        void Answer(((PositionedObject Held, IReadOnlyList<ColumnSummary>? Summaries) Turn, Indexes.PathCounts? Counts) read)
        {
            ((PositionedObject held, IReadOnlyList<ColumnSummary>? summaries), Indexes.PathCounts? counts) = read;
            ObjectEntry entry = held.Entry;
            if (summaries is not null)
            {
                if (counts is null
                    || !Answers(counts, question, out int[] measureOf) || !TryKey(counts, schema, fixes, out byte[]? key)
                    || (unkeyed.Of(counts) is { } proven && !proven.MustMatch(summaries, entry.PhysicalRows)))
                {
                    return;
                }

                int emitter = key is null ? -1 : counts.Find(key);
                if (emitter >= 0 && !counts.IsComplete(emitter))
                {
                    return;
                }

                // An emitter the object's paths do not name has no row in it: the object answers with nothing.
                if (emitter >= 0)
                {
                    trees.Add(new PathAnswered(counts, counts.TreeOf(emitter), measureOf));
                }
            }

            rows.Add(new RowRange(held.FirstRow, held.FirstRow + entry.PhysicalRows));
        }
    }

    /// <summary>
    /// The rollups whose paths answer the question, of the highest rank first, none covering a key of its level another covers:
    /// those the filter may match, whose summaries prove its conjuncts other than the emitter's true over every row they cover,
    /// and whose tree of the emitter is whole or absent; their trees added to <paramref name="trees"/>. A rollup covers objects
    /// no commit changed since, a commit that changes one taking the rollup away.
    /// </summary>
    private async ValueTask<List<RollupEntry>> RollupsAsync(
        PathQuestion question, DType schema, Dictionary<int, Fix> fixes, Unkeyed unkeyed, SummaryPruner pruner, SummaryPruner? others,
        List<PathAnswered> trees, ScanCounters counters, CancellationToken cancellationToken)
    {
        List<RollupEntry> chosen = [];
        if (_version.Levels.Rollups.IsEmpty)
        {
            return chosen;
        }

        // The paths of the next rollups read while those before are chosen, as the objects' are; but not those of one that a
        // rollup read and not chosen yet overlaps, which waits until that one is: chosen, it passes over the one it overlaps,
        // whose paths are then not read, as a rollup at a time read them.
        RollupEntry[] rollups = await _version.RollupsAsync(cancellationToken).ConfigureAwait(false);
        List<RollupEntry> pending = [];
        Ahead<RollupEntry, Indexes.PathCounts?> reading = new(DatasetScanBuilder.KeysAhead, "dataset.read_ahead", cancellationToken);
        await using (reading.ConfigureAwait(false))
        {
            int next = 0;
            while (true)
            {
                while (next < rollups.Length && reading.HasRoom)
                {
                    RollupEntry ahead = rollups[next];
                    if (ahead.PathsOf(question.Lists[0]) is null || !pruner.MayMatch(ahead.Summaries.Columns, ahead.Rows) || Overlaps(chosen, ahead)
                        || (others is not null && !others.MustMatch(ahead.Summaries.Columns, ahead.Rows)))
                    {
                        next++;
                        continue;
                    }

                    if (Overlaps(pending, ahead))
                    {
                        break;
                    }

                    next++;
                    pending.Add(ahead);
                    reading.Begin(ahead, _dataset.ReadRollupPathsAsync(ahead, question.Lists[0], counters, reading.Token));
                }

                if (reading.Count == 0)
                {
                    break;
                }

                (RollupEntry rollup, Indexes.PathCounts? counts) = await reading.NextAsync().ConfigureAwait(false);
                pending.RemoveAt(0);
                if (counts is null
                    || !Answers(counts, question, out int[] measureOf) || !TryKey(counts, schema, fixes, out byte[]? key)
                    || (unkeyed.Of(counts) is { } proven && !proven.MustMatch(rollup.Summaries.Columns, rollup.Rows)))
                {
                    continue;
                }

                int emitter = key is null ? -1 : counts.Find(key);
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
    /// validity, its length and its bytes, text and binary as they are, an integer at its column's width. False when an
    /// emitter column is not fixed, or by a value of another kind: the object is read as rows. True with no key when an
    /// integer lies outside its column's type, which no row holds: no emitter, and the object answers with nothing.
    /// </summary>
    private static bool TryKey(PathCounts counts, DType schema, Dictionary<int, Fix> fixes, out byte[]? key)
    {
        key = null;
        List<byte> composed = [];
        Span<byte> number = stackalloc byte[sizeof(ulong)];
        Span<byte> length = stackalloc byte[sizeof(int)];
        bool held = true;
        foreach (int field in counts.ByFields)
        {
            if (!fixes.TryGetValue(field, out Fix fix) || field >= schema.FieldCount)
            {
                return false;
            }

            FilterLiteral value = fix.Value;
            DType type = schema.GetField(field);
            scoped ReadOnlySpan<byte> bytes;
            if (type.Kind is DTypeKind.Utf8 or DTypeKind.Binary && value.Kind == FilterLiteralKind.Bytes)
            {
                bytes = value.BytesValue;
            }
            else if (type.Kind == DTypeKind.Primitive && type.PType.IsInteger() && value.Kind is FilterLiteralKind.Signed or FilterLiteralKind.Unsigned)
            {
                // Cut to the column's width, a value past its type would name another one: 300 the 44 of a byte column.
                held &= value.Kind == FilterLiteralKind.Signed
                    ? TypedScalarReader.FitsSigned(value.SignedValue, type.PType)
                    : TypedScalarReader.FitsUnsigned(value.UnsignedValue, type.PType);
                BinaryPrimitives.WriteUInt64LittleEndian(number, value.Kind == FilterLiteralKind.Signed ? unchecked((ulong)value.SignedValue) : value.UnsignedValue);
                bytes = number[..type.PType.ByteWidth()];
            }
            else
            {
                return false;
            }

            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            composed.Add(1);
            composed.AddRange(length);
            composed.AddRange(bytes);
        }

        key = held ? [.. composed] : null;
        return true;
    }

    /// <summary>An equality of the filter that may name an emitter: the value it fixes its column to, and the conjunct itself.</summary>
    private readonly record struct Fix(FilterLiteral Value, VortexExpr Conjunct);

    /// <summary>
    /// The equalities an emitter's key does not read, on a column that is not one of its paths' emitter columns, as a pruner
    /// the summaries must prove true over every row, as they prove the rest of the filter; null when the key reads them all.
    /// The last set of emitter columns is kept with its pruner, since the objects of one declaration share it.
    /// </summary>
    private sealed class Unkeyed(Dictionary<int, Fix> fixes)
    {
        private int[]? _by;
        private SummaryPruner? _pruner;

        internal SummaryPruner? Of(PathCounts counts)
        {
            if (_by is not null && _by.AsSpan().SequenceEqual(counts.ByFields))
            {
                return _pruner;
            }

            List<VortexExpr> left = [];
            foreach ((int field, Fix fix) in fixes)
            {
                if (Array.IndexOf(counts.ByFields, field) < 0)
                {
                    left.Add(fix.Conjunct);
                }
            }

            _by = counts.ByFields;
            _pruner = GroupPredicates.And(null, left) is { } and ? new SummaryPruner(and) : null;
            return _pruner;
        }
    }
}
