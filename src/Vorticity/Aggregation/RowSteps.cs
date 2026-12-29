using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Types;

namespace Vorticity.Aggregating;

/// <summary>
/// The operators on the groups of a result delivered in parts, cut at its orders: the filters each part applies alone, then
/// the filters and windows on the rows of every part, before its first order and after each.
/// </summary>
internal sealed class GroupSteps
{
    internal GroupSteps(AggregationQuery query)
    {
        GroupOperator[] operators = query.Operators;
        int at = Array.FindIndex(operators, static op => op is not GroupFilter);
        InParts = at < 0 ? operators.Length : at;
        List<GroupOrder> orders = [];
        List<List<GroupOperator>> runs = [[]];
        for (int o = InParts; o < operators.Length; o++)
        {
            if (operators[o] is GroupOrder order)
            {
                orders.Add(order);
                runs.Add([]);
            }
            else
            {
                runs[^1].Add(operators[o]);
            }
        }

        if (query.Skip > 0 || query.Take != long.MaxValue)
        {
            runs[^1].Add(new GroupWindow(query.Skip, query.Take));
        }

        Orders = [.. orders];
        Runs = [.. runs.ConvertAll(static run => run.ToArray())];

        if (Orders.Length > 0 && Runs[0].Length == 0)
        {
            long start = 0;
            long reach = long.MaxValue;
            foreach (GroupOperator op in Runs[1])
            {
                if (op is not GroupWindow window)
                {
                    break;
                }

                (start, reach) = KeyTop.Narrowed(start, reach, window.Skip, window.Take);
            }

            Reach = reach;
        }
    }

    /// <summary>The first operators, filters, that each part applies to its own groups.</summary>
    internal int InParts { get; }

    /// <summary>The orders, in turn.</summary>
    internal GroupOrder[] Orders { get; }

    /// <summary>The filters and windows before the first order, then those after each; the result's own window last.</summary>
    internal GroupOperator[][] Runs { get; }

    /// <summary>The first groups of the first order the windows after it can keep, when it is the first of the operators the parts leave; every one otherwise.</summary>
    internal long Reach { get; } = long.MaxValue;

    /// <summary>The windows <see cref="Runs"/> begins with: rows in no order may be left out before their other columns are read.</summary>
    internal int FirstWindows
    {
        get
        {
            int other = Array.FindIndex(Runs[0], static op => op is not GroupWindow);
            return other < 0 ? Runs[0].Length : other;
        }
    }

    /// <summary>Whether a filter comes after order <paramref name="order"/>, or before the first for -1, at any place.</summary>
    internal bool FiltersAfter(int order) => Array.Exists(Runs[(order + 1)..], static run => Array.Exists(run, static op => op is GroupFilter));
}

/// <summary>
/// The rows of a result through a run of filters and windows, in the order written, a batch at a time: a window counts the
/// rows from one batch to the next, a filter reads the columns of its results. The rows a batch keeps next to one another
/// are given without a copy.
/// </summary>
internal sealed class SteppedRows : IAsyncEnumerator<RecordBatch>, ILeavesBatches
{
    private readonly IAsyncEnumerator<RecordBatch> _rows;
    private readonly GroupOperator[] _steps;
    private readonly FilterEvaluator?[] _filters;
    private readonly long[] _skips;
    private readonly long[] _takes;
    private readonly QueryMemory? _memory;
    private readonly CancellationToken _cancellationToken;

    // The columns given, the last ones of the rows: those before them serve the operators alone. The rows' own when null.
    private readonly DType? _delivered;
    private readonly int _hidden;
    private CanonicalArena _cut;
    private ScratchBlock<int> _kept;
    private ScratchBlock<byte> _states;
    private RecordBatch? _current;
    private long _given;

    /// <param name="rows">The rows, whose reader disposes them.</param>
    /// <param name="steps">The filters and windows they go through.</param>
    /// <param name="hidden">The first columns left out of what is given.</param>
    /// <param name="delivered">The type of the columns given, when some are left out.</param>
    /// <param name="memory">What the batches are counted under.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    internal SteppedRows(
        IAsyncEnumerator<RecordBatch> rows, ReadOnlySpan<GroupOperator> steps, int hidden, DType? delivered, QueryMemory? memory, CancellationToken cancellationToken)
    {
        _rows = rows;
        _steps = steps.ToArray();
        _filters = Array.ConvertAll(_steps, static step => step is GroupFilter filter ? new FilterEvaluator(filter.Predicate) : null);
        _skips = Array.ConvertAll(_steps, static step => step is GroupWindow window ? window.Skip : 0);
        _takes = Array.ConvertAll(_steps, static step => step is GroupWindow window ? window.Take : long.MaxValue);
        _hidden = hidden;
        _delivered = delivered;
        _memory = memory;
        _cancellationToken = cancellationToken;
        _cut = new CanonicalArena(64, QueryMemory.AccountOf(memory));
    }

    public RecordBatch Current => _current!;

    public IDisposable? Leave()
    {
        LeftBatch left = new LeftBatch(_current, null, _cut, (_rows as ILeavesBatches)?.Leave());
        _current = null;
        _cut = new CanonicalArena(64, QueryMemory.AccountOf(_memory));
        return left;
    }

    public async ValueTask<bool> MoveNextAsync()
    {
        // Once a window has given its last row no other goes out, and nothing more is read.
        while (Array.IndexOf(_takes, 0) < 0 && await _rows.MoveNextAsync().ConfigureAwait(false))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (Step(_rows.Current))
            {
                return true;
            }
        }

        return false;
    }

    public ValueTask DisposeAsync()
    {
        _current?.Dispose();
        _current = null;
        _cut.Reset();
        Scratch.Return(ref _kept);
        Scratch.Return(ref _states);
        return ValueTask.CompletedTask;
    }

    /// <summary>The rows of <paramref name="batch"/> the steps keep as the current batch; false when they keep none.</summary>
    private bool Step(RecordBatch batch)
    {
        int first = 0;
        int count = batch.RowCount;
        bool listed = false;
        for (int s = 0; s < _steps.Length && count > 0; s++)
        {
            if (_filters[s] is { } filter)
            {
                count = Filter(filter, batch, listed, first, count);
                (listed, first) = (true, 0);
                continue;
            }

            int skipped = (int)Math.Min(_skips[s], count);
            _skips[s] -= skipped;
            first += skipped;
            count = (int)Math.Min(count - skipped, _takes[s]);
            _takes[s] -= _takes[s] == long.MaxValue ? 0 : count;
        }

        if (count == 0)
        {
            return false;
        }

        _current?.Dispose();
        _cut.ResetKeepingBlocks();
        CanonicalArena arena = listed ? batch.Arena : _cut;
        int root = listed
            ? CanonicalFilter.Apply(arena, batch.RootIndex, _kept.AsSpan(first, count))
            : CanonicalSlice.SliceAcross(batch.Arena, _cut, batch.RootIndex, first, count);
        if (_delivered is { } type)
        {
            CanonicalNode row = arena.GetNode(root);
            int[] columns = new int[type.FieldCount];
            for (int c = 0; c < columns.Length; c++)
            {
                columns[c] = row.GetFieldIndex(_hidden + c);
            }

            root = arena.AddStruct(type, count, Validity.NonNullable, columns);
        }

        _current = RecordBatch.Over(arena, root, _given, _current);
        _given += count;
        return true;
    }

    /// <summary>The rows <paramref name="filter"/> keeps of those kept before it, listed from the first place on: how many.</summary>
    private int Filter(FilterEvaluator filter, RecordBatch batch, bool listed, int first, int count)
    {
        int rows = batch.RowCount;
        Scratch.Grow(ref _states, rows);
        Scratch.Grow(ref _kept, rows);
        Span<byte> states = _states.AsSpan(0, rows);
        filter.Evaluate(batch.Arena, batch.RootIndex, rows, states);
        Span<int> places = _kept.AsSpan(0, rows);
        int kept = 0;
        for (int i = first; i < first + count; i++)
        {
            // A row kept moves to the front, never past one not read yet.
            int row = listed ? places[i] : i;
            if (states[row] == Trilean.True)
            {
                places[kept++] = row;
            }
        }

        return kept;
    }
}
