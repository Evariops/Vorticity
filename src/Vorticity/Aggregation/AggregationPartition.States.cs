using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Aggregating;

// The batches of states a source kept of some of its rows, folded as those rows would be.
internal sealed partial class AggregationPartition
{
    // The column of distinct sketches of each distinct count's column a batch of states may hold, named at the first.
    private byte[]?[]? _distinctColumns;

    // The names of each measure's columns in a batch of states, made at the first batch.
    private StateNames?[]? _stateNames;

    /// <summary>
    /// Folds a batch of states (<see cref="RecordBatch.CarriesStates"/>), which only a pass that asked
    /// for them (<see cref="StateRequest"/>) is sent: its key columns, read through the functions the rows'
    /// are, by the names a batch of states gives them (<see cref="StateRequest.KeyField"/>), give each row
    /// its group, and each slot folds its aggregate's states, a row standing for the rows of the data it
    /// counts, to the bits those rows would have given.
    /// </summary>
    private void ProcessStates(RecordBatch batch)
    {
        int rows = batch.RowCount;
        if (rows == 0 || batch.SelectedRows == 0)
        {
            return;
        }

        if (_componentKeys is not null || _settling is not null || Top is not null || _masks is not null)
        {
            throw new InvalidOperationException("A batch of states reached a pass that streams, settles, takes a top or filters an aggregate, which asks for none.");
        }

        // The key table numbers its groups as they come: numbering them by value is judged on a first
        // batch of rows, which this pass may never see first.
        _wholeJudged = true;
        CanonicalArena arena = batch.Arena;
        int root = batch.RootIndex;
        ReadOnlySpan<ulong> selection = batch.SelectionWords;
        if (_rowGroups.Length < rows)
        {
            RentRowGroups(rows);
        }

        Span<int> groups = _rowGroups.AsSpan(0, rows);
        if (Keys is null)
        {
            groups.Clear();
        }
        else
        {
            for (int c = 0; c < _keyCount; c++)
            {
                // A partial's keys are as the functions gave them, under names of their places.
                FieldExpr key = batch.KeysApplied ? StateRequest.PartialField(c) : StateRequest.KeyField(_columns[c].Field);
                _nodes[c] = ComparisonKernels.Unwrap(arena, FilterEvaluator.Resolve(arena, root, key, rows));
            }

            _ranges.Clear();
            if (Keys.Assign(arena, _nodes.AsSpan(0, _keyCount), rows, selection, _rowGroups, _ranges))
            {
                _ranges.Spread(groups);
            }
        }

        int count = Keys?.Count ?? 1;
        EnsureGroups(count);

        ReadOnlySpan<long> stood = StateColumn(arena, root, StateNames.Rows);
        if (!_readied)
        {
            _batch++;
            _startRow = batch.StartRow;
            _readied = true;
        }

        // Those whose states grow first: refused room, the others are folded once, at the end.
        for (int at = 0; at < 2 * Slots.Length; at++)
        {
            int i = at % Slots.Length;
            if (_inputs[i] == Settled || Slots[i].Grows != at < Slots.Length || _done[i])
            {
                continue;
            }

            if (StateRequest.FoldsValues(_plan.Aggregates[i].Kind))
            {
                // A table of sketches holds the sketch of the column's values in each row, in place of the column, which
                // an approximate count merges.
                int column = _inputs[i];
                _distinctColumns ??= new byte[]?[Slots.Length];
                byte[] sketches = _distinctColumns[i] ??= StateNames.DistinctOf(StateRequest.NameOf(_columns[column].Field));
                if (Sketched(arena, root, sketches, stood, out StateInput distinct))
                {
                    if (_plan.Aggregates[i].Kind != AggregateKind.ApproximateCountDistinct || !Slots[i].StepStates(in distinct, selection, groups))
                    {
                        throw new InvalidOperationException($"A batch of distinct sketches reached the aggregate {_plan.Aggregates[i].Kind}, which folds none.");
                    }

                    Folded(i);
                    continue;
                }

                // A distinct count folds the column the states are keyed by, a value a row of states: the values the
                // rows hold, each met once or more, which a distinct count does not tell apart.
                _nodes[column] = ComparisonKernels.Unwrap(arena, FilterEvaluator.Resolve(arena, root, StateRequest.KeyField(_columns[column].Field), rows));
                Slots[i].StepRows(Input(_batch, arena, i, rows, selection).Window(Slots[i].Folded, rows), groups);
                Folded(i);
                continue;
            }

            StateNames? names = null;
            if (_plan.Aggregates[i].Input is { } measured)
            {
                _stateNames ??= new StateNames?[Slots.Length];
                names = _stateNames[i] ??= new StateNames(StateRequest.NameOf(measured.Field));
            }

            StateInput input = StatesOf(arena, root, names, stood, sketched: _plan.Aggregates[i].Kind is AggregateKind.Distribution or AggregateKind.Quantile);
            if (!Slots[i].StepStates(in input, selection, groups))
            {
                throw new InvalidOperationException($"A batch of states reached the aggregate {_plan.Aggregates[i].Kind}, which folds none.");
            }

            Folded(i);
        }

        _rowsFolded += rows;
        Unready();
    }

    /// <summary>
    /// The group of each of the first <paramref name="rows"/> rows of the last batch of states the partition folded: what an
    /// estimate sums by stratum beside the states the partition merges.
    /// </summary>
    internal ReadOnlySpan<int> StateGroups(int rows) => _rowGroups.AsSpan(0, rows);

    /// <summary>
    /// The states of the aggregate whose measure's columns <paramref name="names"/> names in a batch of states, and with
    /// <paramref name="sketched"/>, a distribution's, its sketches; the rows alone for a count of rows.
    /// </summary>
    private static StateInput StatesOf(CanonicalArena arena, int root, StateNames? names, ReadOnlySpan<long> rows, bool sketched)
    {
        if (names is null)
        {
            return new StateInput { Rows = rows };
        }

        CanonicalNode batch = arena.GetNode(root);
        bool floats = batch.DType.IndexOfField(names.FloatSums[0]) >= 0;

        // The columns MeasureLayout.Names lists, found one at a time by their names in UTF-8, made once for the partition.
        byte[][] sum = floats ? names.FloatSums : names.IntegerSums;

        // A table of sketches holds each measure's besides its states, a binary column of them, which a distribution alone
        // looks for.
        StateInput sketches = default;
        bool sketch = sketched && Sketched(arena, root, names.Sketch, rows, out sketches);
        return new StateInput
        {
            Rows = rows,
            Values = StateColumn(arena, root, names.Values),
            Sum0 = StateColumn(arena, root, sum[0]),
            Sum1 = StateColumn(arena, root, sum[1]),
            Sum2 = floats ? StateColumn(arena, root, sum[2]) : default,
            Sum3 = floats ? StateColumn(arena, root, sum[3]) : default,
            Sum4 = floats ? StateColumn(arena, root, sum[4]) : default,
            Least = StateColumn(arena, root, names.Least),
            Greatest = StateColumn(arena, root, names.Greatest),
            Floats = floats,
            SketchViews = sketch ? sketches.SketchViews : default,
            SketchData = sketch ? sketches.SketchData : default,
        };
    }

    /// <summary>
    /// The sketches of the binary column <paramref name="name"/> of a batch of states, beside the rows each row of states
    /// stands for, when the batch holds the column.
    /// </summary>
    private static bool Sketched(CanonicalArena arena, int root, ReadOnlySpan<byte> name, ReadOnlySpan<long> rows, out StateInput sketches)
    {
        CanonicalNode batch = arena.GetNode(root);
        int field = batch.DType.IndexOfField(name);
        if (field < 0)
        {
            sketches = default;
            return false;
        }

        CanonicalNode column = arena.GetNode(EncodedForms.Canonical(arena, batch.GetFieldIndex(field)));
        if (column.Kind != CanonicalKind.VarBinView)
        {
            throw new InvalidOperationException($"The column '{System.Text.Encoding.UTF8.GetString(name)}' of a batch of states is not binary.");
        }

        sketches = new StateInput { Rows = rows, SketchViews = column.Views.Span, SketchData = column.DataBuffers };
        return true;
    }

    /// <summary>The 64-bit integers of the field <paramref name="name"/> of a batch of states.</summary>
    private static ReadOnlySpan<long> StateColumn(CanonicalArena arena, int root, ReadOnlySpan<byte> name)
    {
        CanonicalNode batch = arena.GetNode(root);
        int field = batch.DType.IndexOfField(name);
        if (field < 0)
        {
            throw new InvalidOperationException($"A batch of states holds no column '{System.Text.Encoding.UTF8.GetString(name)}'.");
        }

        CanonicalNode column = arena.GetNode(batch.GetFieldIndex(field));
        if (column.Kind != CanonicalKind.Primitive || column.PType != PType.I64)
        {
            throw new InvalidOperationException($"The column '{System.Text.Encoding.UTF8.GetString(name)}' of a batch of states is not 64-bit integers.");
        }

        return column.Values.Cast<long>();
    }
}
