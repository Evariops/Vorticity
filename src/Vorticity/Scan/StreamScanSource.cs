using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Keys;
using Vorticity.Paging;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity;

/// <summary>
/// A source read as a stream of batches of all its rows, in its order, with nothing in hand that
/// prunes them: a query's result, a Parquet file. What a scan asks of it is applied to each batch as
/// it arrives — the filter evaluated on it, the rows kept by their position, compacted or selected,
/// the columns projected — and an order the batches do not arrive in is a sort of the rows kept.
/// </summary>
internal abstract class StreamScanSource : ScanSource, IRowsCapability, IStatisticsCapability, IKeysCapability
{
    internal override LogicalSource Logical => new LogicalSource(LogicalSourceKind.Stream);

    internal override IRowsCapability Rows => this;

    internal override IStatisticsCapability Statistics => this;

    internal override IKeysCapability Keys => this;

    /// <summary>
    /// The source's batches, every row in its order, each borrowed until the next is asked for: the
    /// root a struct of the schema's columns that <paramref name="columns"/> names, in the schema's
    /// order, or of every column when it is null or <see cref="ReadsColumns"/> is false.
    /// </summary>
    /// <param name="spec">
    /// The scan: a source may leave out the rows before and past its <see cref="ScanSpec.Rows"/>,
    /// and the rows it proves its <see cref="ScanSpec.Filter"/> does not select, and no other.
    /// </param>
    /// <param name="columns">The columns the scan reads, ascending: those it delivers and those its filter reads; null for every column.</param>
    /// <param name="metrics">The scan's counts, for what the source reads.</param>
    /// <param name="cancellationToken">Cancels the reads.</param>
    private protected abstract IAsyncEnumerator<RecordBatch> StreamAsync(ScanSpec spec, int[]? columns, ScanCounters metrics, CancellationToken cancellationToken);

    /// <summary>
    /// The source's batches of <paramref name="part"/> alone, a part of its rows the source described
    /// itself: what a count reads of the rows its statistics did not decide. The whole stream unless
    /// the source knows parts.
    /// </summary>
    private protected virtual IAsyncEnumerator<RecordBatch> StreamAsync(ScanSpec spec, int[]? columns, ScanCounters metrics, object part, CancellationToken cancellationToken) =>
        StreamAsync(spec, columns, metrics, cancellationToken);

    /// <summary>Whether <see cref="StreamAsync(ScanSpec, int[], ScanCounters, CancellationToken)"/> delivers the columns it is asked for alone, rather than every column whatever it is asked.</summary>
    private protected virtual bool ReadsColumns => false;

    /// <summary>
    /// Whether the source's own stream brings its rows in the order <paramref name="spec"/> asks for
    /// (<see cref="ScanSpec.OrderPath"/>, <see cref="ScanSpec.Descending"/>), ties in the source's order:
    /// a file sorted on the column, as its metadata declares and its statistics bear out. The scan then
    /// streams its rows unsorted; otherwise it sorts them, a blocking stage.
    /// </summary>
    private protected virtual bool ArrivesInOrder(ScanSpec spec) => false;

    /// <summary>
    /// The rows <paramref name="spec"/> asks for, run by run in the source's order, each with what is left of the filter to judge
    /// there: where the source knows that some of it holds of every row of a part. Null for one run, judged by all of it.
    /// </summary>
    private protected virtual List<(RowRange Rows, VortexExpr? Filter)>? RunsOf(ScanSpec spec, ScanCounters metrics, object? part) => null;

    /// <summary>What the source is, as a refusal names it: "result", "Parquet file".</summary>
    private protected abstract string Kind { get; }

    public IAsyncEnumerable<RecordBatch> BatchesAsync(ScanSpec spec, ScanCounters metrics) => new Batches(this, spec, metrics);

    /// <summary>What a read of <paramref name="spec"/> will do: the stream's own plan, reading the structures it would consult with <paramref name="analyze"/>.</summary>
    public abstract ValueTask<ScanPlan> ExplainAsync(ScanSpec spec, bool analyze, CancellationToken cancellationToken);

    /// <summary>A form of the question, answered by the count, the proof of a row, or the extreme the source works out.</summary>
    public async ValueTask<FormAnswer> AnswerAsync(ScanSpec spec, LogicalShape form, ScanCounters metrics, CancellationToken cancellationToken) => form switch
    {
        ExtremeShape extreme => new FormAnswer(0, await ExtremeAsync(spec, extreme.Column, extreme.Min, metrics, cancellationToken).ConfigureAwait(false)),
        _ when ReferenceEquals(form, LogicalShape.Any) => new FormAnswer(await AnyAsync(spec, metrics, cancellationToken).ConfigureAwait(false) ? 1 : 0, FilterLiteral.Null),
        _ => new FormAnswer(await CountAsync(spec, metrics, cancellationToken).ConfigureAwait(false), FilterLiteral.Null),
    };

    private protected virtual ValueTask<long> CountAsync(ScanSpec spec, ScanCounters metrics, CancellationToken cancellationToken) =>
        CountAsync(spec, metrics, part: null, cancellationToken);

    /// <summary>The rows <paramref name="spec"/> selects of those the source streams: of <paramref name="part"/> alone, when it is given.</summary>
    private protected async ValueTask<long> CountAsync(ScanSpec spec, ScanCounters metrics, object? part, CancellationToken cancellationToken)
    {
        long count = 0;
        await foreach (RecordBatch batch in SelectedAsync(spec, Layouts.FieldMask.Empty, metrics, part).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            count += batch.SelectedRows;
        }

        return count;
    }

    private protected virtual async ValueTask<bool> AnyAsync(ScanSpec spec, ScanCounters metrics, CancellationToken cancellationToken)
    {
        await foreach (RecordBatch batch in SelectedAsync(spec, Layouts.FieldMask.Empty, metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (batch.SelectedRows > 0)
            {
                return true;
            }
        }

        return false;
    }

    private protected virtual async ValueTask<FilterLiteral> ExtremeAsync(ScanSpec spec, FieldExpr column, bool min, ScanCounters metrics, CancellationToken cancellationToken)
    {
        FilterLiteral best = FilterLiteral.Null;
        ScratchBlock<int> rows = default;
        try
        {
            await foreach (RecordBatch batch in SelectedAsync(spec, Whole(spec, column), metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                CanonicalArena arena = batch.Arena;
                int count = batch.RowCount;
                int node = FilterEvaluator.Resolve(arena, batch.RootIndex, column, count);
                ReadOnlySpan<ulong> selection = batch.SelectionWords;
                int listed = 0;
                if (!selection.IsEmpty)
                {
                    Scratch.Grow(ref rows, count);
                    foreach (int row in new Selection(selection, count, batch.SelectedRows))
                    {
                        rows[listed++] = row;
                    }
                }

                if (!Extremes.TryFind(arena, node, rows.AsSpan(0, listed), !selection.IsEmpty, min, out int bestRow))
                {
                    continue;
                }

                bool numeric = arena.GetNode(ComparisonKernels.Unwrap(arena, node)).DType.Kind == DTypeKind.Decimal;
                if (numeric ? LiteralReader.TryReadDecimal(arena, node, bestRow, out FilterLiteral literal) : LiteralReader.TryRead(arena, node, bestRow, out literal))
                {
                    TerminalScan.Keep(ref best, literal, min, numeric);
                }
            }
        }
        finally
        {
            Scratch.Return(ref rows);
        }

        return best;
    }

    /// <summary>
    /// The keys of a column, read whole as the source streams and sorted, held under the session's memory budget until the
    /// cursor is disposed; what others need the room of goes to the scratch, and is walked there.
    /// </summary>
    public async ValueTask<IKeyWalker> OpenKeysAsync(string path, bool distinct, bool indexes, CancellationToken cancellationToken)
    {
        if (Unordered(path, out FilterLiteralKind kind, out int column) is { } reason)
        {
            throw new NotSupportedException($"'{path}' has no key cursor: {reason}.");
        }

        Work work = QueryMemoryBudget.Start(Session);
        try
        {
            IAsyncEnumerator<RecordBatch> batches = StreamAsync(new ScanSpec().Under(work), ReadsColumns ? [column] : null, new ScanCounters(), cancellationToken);
            KeySource source = await ResultKeySource.ReadAsync(batches, new ColumnFieldExpr(path), kind, Session, work, cancellationToken).ConfigureAwait(false);
            return new KeyCursor(source, distinct);
        }
        catch
        {
            work.Dispose();
            throw;
        }
    }

    public ValueTask<KeyPlan> ExplainKeysAsync(string path, bool distinct, bool indexes, CancellationToken cancellationToken) =>
        new ValueTask<KeyPlan>(Unordered(path, out _, out _) is { } reason
            ? new KeyPlan(path, KeySourceKind.None, 0, null, HasRows: false, [new KeySourceRejection(KeySourceKind.InMemory, reason)])
            : new KeyPlan(path, KeySourceKind.InMemory, 1, null, HasRows: true, []));

    /// <summary>Why the column at <paramref name="path"/> has no key order, or null with its key domain and its column.</summary>
    private string? Unordered(string path, out FilterLiteralKind kind, out int top)
    {
        kind = FilterLiteralKind.Null;
        top = -1;
        DType column = VortexTypes.ToDType(Schema, new DTypeArena());
        foreach (string name in path.Split('.'))
        {
            while (column.Kind == DTypeKind.Extension)
            {
                column = column.StorageType;
            }

            int index = column.Kind == DTypeKind.Struct ? column.IndexOfField(name) : -1;
            if (index < 0)
            {
                return $"the {Kind} has no such column";
            }

            top = top < 0 ? index : top;
            column = column.GetField(index);
        }

        return SortedColumnSource.TryKeyKind(column, out kind) ? null : $"a {column.Kind} column has no key order a cursor can walk";
    }

    /// <summary>
    /// The batches of <paramref name="spec"/> left whole, with a selection of the rows kept: what a count
    /// or an extreme reads. Nothing past the count or the extreme sees them, so a source may keep its
    /// columns encoded, which a filter then answers once per distinct value.
    /// </summary>
    /// <param name="spec">The scan, whose own projection names what a read of rows delivers, and nothing here.</param>
    /// <param name="reads">The columns read beside the filter's: none for a count, its column for an extreme.</param>
    /// <param name="metrics">The scan's counts.</param>
    /// <param name="part">The part of the source's rows to read, or null for all of them.</param>
    private Batches SelectedAsync(ScanSpec spec, Layouts.FieldMask? reads, ScanCounters metrics, object? part = null) =>
        new Batches(this, spec with { Projection = reads, KeepEncodings = true, Options = spec.Options with { Compact = false } }, metrics, part);

    /// <summary>The top-level column <paramref name="column"/> lies in, whole; what <paramref name="spec"/> projects when the source has none of its name.</summary>
    private Layouts.FieldMask? Whole(ScanSpec spec, FieldExpr column) =>
        VortexTypes.ToDType(Schema, new DTypeArena()).IndexOfField(column.SegmentsUtf8[0]) is int field and >= 0
            ? Layouts.FieldMask.Single(field)
            : spec.Projection;

    /// <summary>
    /// The columns a spec reads, ascending: those it projects, and the top-level column of every path
    /// its filter reads; null for every column.
    /// </summary>
    private int[]? ColumnsOf(ScanSpec spec)
    {
        if (!ReadsColumns || spec.Projection is not { IsAll: false } mask)
        {
            return null;
        }

        bool[] read = new bool[Schema.Count];
        for (int i = 0; i < mask.NamedFieldCount; i++)
        {
            read[mask.GetNamedField(i)] = true;
        }

        if (spec.Filter is { } filter)
        {
            DType schema = VortexTypes.ToDType(Schema, new DTypeArena());
            List<FieldExpr> paths = [];
            ScanBuilder.FieldsOf(filter, paths);
            foreach (FieldExpr path in paths)
            {
                if (schema.IndexOfField(path.SegmentsUtf8[0]) is int field and >= 0)
                {
                    read[field] = true;
                }
            }
        }

        int count = 0;
        foreach (bool column in read)
        {
            count += column ? 1 : 0;
        }

        int[] columns = new int[count];
        for (int field = 0, at = 0; field < read.Length; field++)
        {
            if (read[field])
            {
                columns[at++] = field;
            }
        }

        return columns;
    }

    /// <summary>The batches a spec asks of the source: of a part of its rows, when one is given.</summary>
    private sealed class Batches(StreamScanSource source, ScanSpec spec, ScanCounters metrics, object? part = null) : IAsyncEnumerable<RecordBatch>
    {
        public IAsyncEnumerator<RecordBatch> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            if (spec.MatchesNothing)
            {
                return new Enumerator(source, spec, EmptyBatches.Instance, null);
            }

            // An order the source does not arrive in is a sort of the rows kept: a question whose work, begun here when no
            // question gave one, the rows are read under too.
            bool sorts = spec.OrderPath is not null && !source.ArrivesInOrder(spec);
            WorkOwner? owner = sorts && spec.Work is null ? new WorkOwner(QueryMemoryBudget.Start(source.Session)) : null;
            ScanSpec read = owner is null ? spec : spec.Under(owner.Work);
            if (!sorts)
            {
                return KeptAsync(read, cancellationToken);
            }

            IAsyncEnumerator<RecordBatch> kept = KeptAsync(read with { Options = spec.Options with { Compact = true } }, cancellationToken);
            return new SortedEnumerator(source, read, kept, owner, cancellationToken);
        }

        /// <summary>The rows <paramref name="read"/> keeps, in the source's order, whatever the one it asks for.</summary>
        private IAsyncEnumerator<RecordBatch> KeptAsync(ScanSpec read, CancellationToken cancellationToken)
        {
            ScanSpec kept = read.OrderPath is null ? read : read with { OrderPath = null, Descending = false };
            return source.RunsOf(kept, metrics, part) is { } runs
                ? new RunsEnumerator(runs, (rows, filter) => StreamAsync(kept with { Rows = rows, Filter = filter }, cancellationToken))
                : StreamAsync(kept, cancellationToken);
        }

        private Enumerator StreamAsync(ScanSpec kept, CancellationToken cancellationToken)
        {
            int[]? columns = source.ColumnsOf(kept);
            IAsyncEnumerator<RecordBatch> stream = part is null
                ? source.StreamAsync(kept, columns, metrics, cancellationToken)
                : source.StreamAsync(kept, columns, metrics, part, cancellationToken);
            return new Enumerator(source, kept, stream, columns);
        }
    }

    /// <summary>The rows a spec keeps, a run after the other, each judged by what is left of its filter there.</summary>
    private sealed class RunsEnumerator(
        List<(RowRange Rows, VortexExpr? Filter)> runs, Func<RowRange, VortexExpr?, IAsyncEnumerator<RecordBatch>> read) : IAsyncEnumerator<RecordBatch>
    {
        private IAsyncEnumerator<RecordBatch>? _run;
        private int _next;

        public RecordBatch Current => _run?.Current ?? throw new InvalidOperationException("The stream has no current batch.");

        [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
        public async ValueTask<bool> MoveNextAsync()
        {
            while (true)
            {
                if (_run is not null)
                {
                    if (await _run.MoveNextAsync().ConfigureAwait(false))
                    {
                        return true;
                    }

                    await DisposeAsync().ConfigureAwait(false);
                }

                if (_next == runs.Count)
                {
                    return false;
                }

                (RowRange rows, VortexExpr? filter) = runs[_next++];
                _run = read(rows, filter);
            }
        }

        public ValueTask DisposeAsync()
        {
            IAsyncEnumerator<RecordBatch>? run = _run;
            _run = null;
            return run?.DisposeAsync() ?? ValueTask.CompletedTask;
        }
    }

    /// <summary>
    /// The rows a spec keeps of the source, in the order of one of its columns, nulls last, ties in
    /// the source's order: sorted under the session's memory budget, in memory while it holds them, by
    /// runs set aside and merged back otherwise; delivered a batch at a time. A blocking stage.
    /// </summary>
    private sealed class SortedEnumerator : IAsyncEnumerator<RecordBatch>
    {
        private readonly StreamScanSource _source;
        private readonly ScanSpec _spec;
        private readonly IAsyncEnumerator<RecordBatch> _kept;
        private readonly CancellationToken _cancellationToken;

        // The question the sort began, which ends with it; null for one that asks for the sort.
        private readonly WorkOwner? _owner;
        private ExternalSort? _sort;
        private IAsyncEnumerator<RecordBatch>? _sorted;
        private Work.Visit _away;

        /// <param name="source">The source sorted.</param>
        /// <param name="spec">The spec, of the question whose memory the rows were read under and are sorted under.</param>
        /// <param name="kept">The rows it keeps, in the source's order.</param>
        /// <param name="owner">The question the sort began, which ends with it; null for one that asks for the sort.</param>
        /// <param name="cancellationToken">Stops the sort.</param>
        internal SortedEnumerator(StreamScanSource source, ScanSpec spec, IAsyncEnumerator<RecordBatch> kept, WorkOwner? owner, CancellationToken cancellationToken)
        {
            _source = source;
            _spec = spec;
            _owner = owner;
            _cancellationToken = cancellationToken;
            _kept = kept;
        }

        public RecordBatch Current => _sorted?.Current ?? throw new InvalidOperationException("The stream has no current batch.");

        [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
        public async ValueTask<bool> MoveNextAsync()
        {
            _away.Dispose();
            _away = default;
            if (_sorted is null)
            {
                VortexSchema schema = _spec.Projection is { IsAll: false } mask ? ToolPaths.Project(_source.Schema, mask) : _source.Schema;
                VortexSession session = _source.Session;
                VortexType type = schema.IndexOfName(_spec.OrderPath!) is int at and >= 0 ? schema[at].Type : VortexType.Null;
                int[] delivered = new int[schema.Count];
                for (int c = 0; c < delivered.Length; c++)
                {
                    delivered[c] = c;
                }

                _sort = new ExternalSort(session, schema, [new SortKey(new ColumnFieldExpr(_spec.OrderPath!), type, _spec.Descending)], delivered, _spec.Work!, GroupBatches.Rows);
                while (await _kept.MoveNextAsync().ConfigureAwait(false))
                {
                    await _sort.AddAsync(_kept.Current, _cancellationToken).ConfigureAwait(false);
                }

                _sorted = _sort.SortedAsync(_cancellationToken);
            }

            bool more = await _sorted.MoveNextAsync().ConfigureAwait(false);
            _away = _owner?.Work.AtCaller() ?? default;
            return more;
        }

        public async ValueTask DisposeAsync()
        {
            _away.Dispose();
            _away = default;
            if (_sorted is not null)
            {
                await _sorted.DisposeAsync().ConfigureAwait(false);
            }

            await _kept.DisposeAsync().ConfigureAwait(false);
            if (_sort is not null)
            {
                await _sort.DisposeAsync().ConfigureAwait(false);
            }

            _owner?.Dispose();
        }
    }

    /// <summary>A source with no batch: a filter known to match nothing.</summary>
    private sealed class EmptyBatches : IAsyncEnumerator<RecordBatch>
    {
        internal static readonly EmptyBatches Instance = new EmptyBatches();

        public RecordBatch Current => throw new InvalidOperationException("The stream has no current batch.");

        public ValueTask<bool> MoveNextAsync() => new ValueTask<bool>(false);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// The source's batches with the spec applied to each: the rows it keeps, by position and by
    /// filter, compacted or selected, and the columns it delivers.
    /// </summary>
    /// <summary>
    /// The rows of a batch from <paramref name="start"/> that the ascending <paramref name="taken"/> positions, all inside
    /// the batch, do not ask for, their states set false; the taken rows' states left as they are.
    /// </summary>
    /// <remarks>
    /// The taken rows' states held aside a block of them at a time, the batch's set false at once, and theirs put back:
    /// a step a taken row and a fill, where a compare a row of the batch.
    /// </remarks>
    internal static void LeaveOutUntaken(Span<byte> states, ReadOnlySpan<long> taken, long start)
    {
        if (taken.Length == states.Length)
        {
            // Every row taken: nothing left out.
            return;
        }

        Span<byte> held = stackalloc byte[256];
        int from = 0;
        while (from < taken.Length)
        {
            // A block of taken rows held, the rows below the next block's first cleared, the block's put back.
            int count = Math.Min(held.Length, taken.Length - from);
            ReadOnlySpan<long> block = taken.Slice(from, count);
            for (int k = 0; k < count; k++)
            {
                held[k] = states[(int)(block[k] - start)];
            }

            int clearFrom = from == 0 ? 0 : (int)(taken[from - 1] - start) + 1;
            int clearTo = from + count < taken.Length ? (int)(taken[from + count] - start) : states.Length;
            states[clearFrom..clearTo].Fill(Trilean.False);
            for (int k = 0; k < count; k++)
            {
                states[(int)(block[k] - start)] = held[k];
            }

            from += count;
        }

        if (taken.IsEmpty)
        {
            states.Fill(Trilean.False);
        }
    }

    private sealed class Enumerator : IAsyncEnumerator<RecordBatch>
    {
        private readonly ScanSpec _spec;
        private readonly IAsyncEnumerator<RecordBatch> _inner;
        private readonly FilterEvaluator? _filter;

        /// <summary>Per column delivered, its field in the stream's struct; null when the stream's struct is delivered as it is.</summary>
        private readonly int[]? _fields;

        private readonly DType _projected;
        private ScratchBlock<byte> _states;
        private ScratchBlock<int> _kept;
        private RecordBatch? _current;
        private int _taken;

        internal Enumerator(StreamScanSource source, ScanSpec spec, IAsyncEnumerator<RecordBatch> inner, int[]? columns)
        {
            if (spec.OrderPath is not null)
            {
                throw new NotSupportedException("The source's batches arrive in its own order: order the query with OrderBy before the Select.");
            }

            _spec = spec;
            _inner = inner;
            _filter = spec.Filter is { } filter ? new FilterEvaluator(filter) : null;
            if (spec.Projection is { IsAll: false } mask)
            {
                VortexSchema projected = ToolPaths.Project(source.Schema, mask);
                _fields = new int[mask.NamedFieldCount];
                for (int i = 0; i < _fields.Length; i++)
                {
                    int field = mask.GetNamedField(i);
                    _fields[i] = columns is null ? field : Array.BinarySearch(columns, field);
                }

                _projected = VortexTypes.ToDType(projected, new DTypeArena());
            }
        }

        public RecordBatch Current => _current ?? throw new InvalidOperationException("The stream has no current batch.");

        [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
        public async ValueTask<bool> MoveNextAsync()
        {
            while (await _inner.MoveNextAsync().ConfigureAwait(false))
            {
                RecordBatch batch = _inner.Current;
                if (Past(batch.StartRow))
                {
                    break;
                }

                if (Keep(batch))
                {
                    return true;
                }
            }

            _current?.Dispose();
            return false;
        }

        public ValueTask DisposeAsync()
        {
            _current?.Dispose();
            Scratch.Return(ref _states);
            Scratch.Return(ref _kept);
            return _inner.DisposeAsync();
        }

        /// <summary>Whether no row from <paramref name="start"/> on is one the spec asks for, so that the read stops.</summary>
        private bool Past(long start) =>
            (_spec.Rows is { } range && start >= range.End) || (_spec.Take is { } take && _taken >= take.Length);

        /// <summary>The rows of <paramref name="batch"/> the spec keeps, as the current batch; false when it keeps none.</summary>
        private bool Keep(RecordBatch batch)
        {
            int rows = batch.RowCount;
            long start = batch.StartRow;
            CanonicalArena arena = batch.Arena;
            int root = batch.RootIndex;
            Span<byte> states = _inner is IFilteredBatches filtered ? filtered.Truths : default;
            if (states.IsEmpty)
            {
                Scratch.Grow(ref _states, rows);
                states = _states.AsSpan(0, rows);
                if (_filter is null)
                {
                    states.Fill(Trilean.True);
                }
                else
                {
                    _filter.Evaluate(arena, root, rows, states);
                }
            }

            if (_spec.Rows is { } range)
            {
                // The rows before the range and past it.
                states[..(int)Math.Clamp(range.Start - start, 0, rows)].Fill(Trilean.False);
                states[(int)Math.Clamp(range.End - start, 0, rows)..].Fill(Trilean.False);
            }

            if (_spec.Take is { } asked)
            {
                ReadOnlySpan<long> take = asked.Span;

                // The positions asked for, sorted: those of this batch are a run of them, after those
                // of any rows the source left out, which its filter does not select.
                while (_taken < take.Length && take[_taken] < start)
                {
                    _taken++;
                }

                int first = _taken;
                while (_taken < take.Length && take[_taken] < start + rows)
                {
                    _taken++;
                }

                LeaveOutUntaken(states[..rows], take[first.._taken], start);
            }

            int selected = Trilean.CountTrue(states);
            if (selected == 0)
            {
                return false;
            }

            Buffers.VortexBuffer words = default;
            if (selected < rows)
            {
                if (_spec.Options.Compact)
                {
                    Scratch.Grow(ref _kept, rows);
                    int count = CanonicalFilter.Select(states, _kept);
                    root = CanonicalFilter.Apply(arena, root, _kept.AsSpan(0, count));
                }
                else
                {
                    words = arena.AllocateUninitialized(Math.Max((rows + 63) >> 6, 1) * sizeof(ulong), 64, out Span<byte> raw);
                    Span<ulong> bits = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(raw);
                    bits[0] = 0;
                    Trilean.ToWords(states, Trilean.True, equal: true, bits);
                }
            }

            _current?.Dispose();
            _current = RecordBatch.Over(arena, Project(arena, root), start, _current);
            if (!words.IsEmpty)
            {
                _current.Select(words, selected);
            }

            return true;
        }

        /// <summary>The columns the spec delivers, a struct of them over the same children.</summary>
        private int Project(CanonicalArena arena, int root)
        {
            if (_fields is null)
            {
                return root;
            }

            CanonicalNode node = arena.GetNode(root);

            // Past 64 fields a block of the pool, where an array was allocated at every batch.
            Block<int> rented = _fields.Length <= 64 ? default : Blocks.Rent<int>(_fields.Length);
            try
            {
                Span<int> children = rented.IsDefault ? stackalloc int[_fields.Length] : rented.AsSpan();
                for (int i = 0; i < children.Length; i++)
                {
                    children[i] = node.GetFieldIndex(_fields[i]);
                }

                return arena.AddStruct(_projected, node.Length, node.Validity, children);
            }
            finally
            {
                Blocks.Return(rented);
            }
        }
    }
}

/// <summary>
/// A stream of batches whose source judged the scan's filter as it read them, to spare the columns past the filter's where it
/// keeps no row.
/// </summary>
internal interface IFilteredBatches
{
    /// <summary>
    /// The filter's truth for each row of the current batch, the reader's to change until it asks for the next batch; empty
    /// when the source did not judge it, and the reader evaluates the filter.
    /// </summary>
    Span<byte> Truths { get; }
}
