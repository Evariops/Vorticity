using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Layouts;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>The values of one column of the chosen rows, by group: fetched after the pass, read as results.</summary>
internal abstract class ChosenValues
{
    /// <summary>The groups below which a fetch of some is a few of many: its values at a place of their own.</summary>
    private const int Sparse = 8;

    // The place of each group fetched, when they are a few of many; null when the group is its place.
    private Dictionary<int, int>? _places;

    /// <summary>
    /// Makes room for the values of <paramref name="groups"/>, the groups a fetch reads, each below
    /// <paramref name="most"/>: arrays their number when they are a few of many, a top-k's or a window's,
    /// found through a map of their numbers; arrays indexed by the group otherwise. The arrays are held
    /// under the result's <paramref name="memory"/> until it is delivered, the ones they replace let go. A fetch's values are the ones read until the next fetch.
    /// </summary>
    /// <param name="groups">The groups the fetch reads.</param>
    /// <param name="most">A bound on the groups' numbers.</param>
    /// <param name="memory">What the values are held under; null for none.</param>
    /// <param name="session">The session whose pool holds what the values need of it.</param>
    internal abstract void EnsureGroups(ReadOnlySpan<int> groups, int most, QueryMemory? memory, VortexSession session);

    /// <summary>Lets the arrays go, and what they held of <paramref name="memory"/>.</summary>
    internal abstract void Release(QueryMemory? memory);

    /// <summary>Leaves <paramref name="group"/> without a row: its value null, or a value type's default.</summary>
    internal abstract void Clear(int group);

    /// <summary>
    /// Reads column <paramref name="node"/> of a fetched batch whose first row is the take's row
    /// <paramref name="first"/>: the take's row <c>rows[i]</c> goes to group <c>groups[i]</c>.
    /// </summary>
    internal abstract void Read(RecordBatch batch, int node, int first, ReadOnlySpan<int> rows, ReadOnlySpan<int> groups);

    /// <summary>
    /// Holds what the batch read added, whose values weigh what no one knows before they are read: in turn, between two
    /// batches of the take, and past the ceiling once nothing else goes on that would make the room.
    /// </summary>
    internal virtual ValueTask HoldReadAsync(CancellationToken cancellationToken) => default;

    /// <summary>The place of <paramref name="group"/>'s value: the group itself, or its place among a fetch's few groups.</summary>
    protected int Place(int group) => _places is null ? group : _places[group];

    /// <summary>
    /// The places a fetch of <paramref name="groups"/>, each below <paramref name="most"/>, needs: their number when they
    /// are a few of many, each group then at the place of its first mention; <paramref name="most"/> otherwise.
    /// </summary>
    protected int Places(ReadOnlySpan<int> groups, int most)
    {
        if ((long)groups.Length * Sparse >= most)
        {
            _places = null;
            return most;
        }

        _places ??= [];
        _places.Clear();
        foreach (int group in groups)
        {
            _places.TryAdd(group, _places.Count);
        }

        return _places.Count;
    }

    /// <summary>Forgets the places of the last fetch.</summary>
    protected void ForgetPlaces() => _places = null;
}

/// <summary>The values of a column of chosen rows as <typeparamref name="T"/>, and the groups that have no row.</summary>
internal sealed class ChosenValues<T>(ChosenColumnNode<T> column) : ChosenValues
{
    private ValueScratch<T> _values;
    private Block<bool> _missing;
    private ValueScratch<T> _scratch;

    /// <summary>The value of <paramref name="group"/>'s chosen row; the default when it has none.</summary>
    internal T At(int group) => _values.Values[Place(group)];

    /// <summary>Whether <paramref name="group"/> has no chosen row: no candidate, or no row its filter keeps.</summary>
    internal bool Missing(int group) => _missing[Place(group)];

    internal override void EnsureGroups(ReadOnlySpan<int> groups, int most, QueryMemory? memory, VortexSession session)
    {
        int length = Places(groups, most);
        if (length > _missing.Length)
        {
            // Each value a fetch reads is written, or its group cleared: the values and their flags rented as they
            // are, under the query's memory, and given back once the result is built.
            GiveBack(memory);
            _values.Grow(length, memory: memory);
            _missing = Blocks.RentOn<bool>(memory, length);
        }
    }

    internal override void Release(QueryMemory? memory)
    {
        GiveBack(memory);
        _scratch.Return();
        ForgetPlaces();
    }

    private void GiveBack(QueryMemory? memory)
    {
        _values.Return(memory);
        Blocks.Return(memory, _missing);
        _missing = default;
    }

    internal override void Clear(int group)
    {
        int place = Place(group);
        _values.Values[place] = default!;
        _missing[place] = true;
    }

    internal override void Read(RecordBatch batch, int node, int first, ReadOnlySpan<int> rows, ReadOnlySpan<int> groups)
    {
        _scratch.Grow(batch.RowCount);
        Span<T> read = _scratch.Values;
        ResultValues.Copy(batch.Arena, node, column.Read.Type, read);
        Span<T> values = _values.Values;
        for (int i = 0; i < groups.Length; i++)
        {
            int place = Place(groups[i]);
            values[place] = read[rows[i] - first];
            _missing[place] = false;
        }
    }
}

/// <summary>
/// A column of chosen rows in a result: the values of the groups' rows, and for a group without one
/// a null where the column holds nulls, a value type's default where it holds none.
/// </summary>
internal sealed class ChosenResultColumn<T>(string name, VortexType type, ChosenColumnNode<T> node) : ResultColumn(name, type)
{
    private ValueScratch<T> _values;

    internal override void Append(AggregationOutcome outcome, ColumnStore store, ReadOnlySpan<int> groups)
    {
        ChosenValues<T> chosen = (ChosenValues<T>)outcome.ChosenOf(node);
        _values.Grow(groups.Length);
        Span<T> values = _values.Values;
        for (int i = 0; i < groups.Length; i++)
        {
            values[i] = chosen.At(groups[i]);
        }

        // Runs of values, and a null for each group without a row where the column takes one.
        int start = 0;
        for (int i = 0; i < groups.Length; i++)
        {
            if (Type.IsNullable && chosen.Missing(groups[i]))
            {
                ElementWriter.Append(store.Leaf, (ReadOnlySpan<T>)values[start..i]);
                store.AppendNull();
                start = i + 1;
            }
        }

        ElementWriter.Append(store.Leaf, (ReadOnlySpan<T>)values[start..groups.Length]);
    }

    internal override void Release() => _values.Return();
}

/// <summary>
/// The rows of a column of chosen rows whose values are no plain ones — a text, bytes, a list, a variant, a struct — by
/// group: kept as the rows they are, each once, in a store of the column's type, and gathered into the result's column;
/// never made .NET values, so no object is made a value or an element of a list, and what the rows take is counted. A
/// fetch's rows are the ones kept until the next fetch.
/// </summary>
/// <param name="type">The type of the result's column, nullable where a group may have no row.</param>
internal sealed class ChosenRows(VortexType type) : ChosenValues
{
    private ColumnStore? _store;
    private CanonicalArena? _arena;
    private QueryMemory? _memory;

    // The row of the store each place's group chose; -1 for a group without one.
    private int[] _rows = [];

    // The rows a gather takes: of a fetched batch, or of the store.
    private ScratchBlock<int> _picked;

    // The store's row that stands for a group without a row, added once a fetch; -1 until one is asked for.
    private int _missing = -1;

    // What the store holds of the result's memory.
    private long _held;

    internal override void EnsureGroups(ReadOnlySpan<int> groups, int most, QueryMemory? memory, VortexSession session)
    {
        _memory = memory;
        int length = Places(groups, most);
        if (length > _rows.Length)
        {
            int capacity = Scratch.Capacity(length, _rows.Length);
            memory?.HoldOn((capacity - _rows.Length) * (long)sizeof(int));
            _rows = new int[capacity];
        }

        if (_store is null)
        {
            VortexSessionOptions options = session.Options;
            _store = ColumnStores.Create(VortexTypes.ToDType(type.Nullable, new DTypeArena()), QueryMemory.AccountOf(memory), options.Extensions);
            _arena = new CanonicalArena(16, QueryMemory.AccountOf(memory));
        }

        // Each fetch keeps its own rows: the store emptied, its buffers kept, none of its rows accepted.
        _store.Truncate(0);
        _store.Commit();
        _missing = -1;
    }

    internal override void Release(QueryMemory? memory)
    {
        _store?.Release();
        _arena?.Reset();
        _store = null;
        _arena = null;
        memory?.LetGo(_held + (_rows.Length * (long)sizeof(int)));
        _held = 0;
        _rows = [];
        Scratch.Return(ref _picked);
        _memory = null;
        ForgetPlaces();
    }

    internal override void Clear(int group) => _rows[Place(group)] = -1;

    /// <summary>The text or the bytes of <paramref name="group"/>'s row, the default when it has none: for a result that is that one value.</summary>
    internal T At<T>(int group)
    {
        T[] value = new T[1];
        int row = _rows[Place(group)];
        if (row >= 0)
        {
            _arena!.ResetKeepingBlocks();
            ResultValues.Copy(_arena, CanonicalFilter.Apply(_arena, _store!.Build(_arena, _store.Rows), [row]), type, value.AsSpan());
        }

        return value[0];
    }

    internal override void Read(RecordBatch batch, int node, int first, ReadOnlySpan<int> rows, ReadOnlySpan<int> groups)
    {
        Scratch.Grow(ref _picked, groups.Length);
        for (int i = 0; i < groups.Length; i++)
        {
            _picked[i] = rows[i] - first;
        }

        int start = _store!.Rows;
        StoreRows.Append(_store, batch.Arena, CanonicalFilter.Apply(batch.Arena, node, _picked.AsSpan(0, groups.Length)), validated: true);
        for (int i = 0; i < groups.Length; i++)
        {
            _rows[Place(groups[i])] = start + i;
        }
    }

    internal override async ValueTask HoldReadAsync(CancellationToken cancellationToken)
    {
        // A fetch of one choice makes room for its columns alone.
        long more = _store is null ? 0 : More();
        if (more > 0 && _memory is { } memory)
        {
            await memory.TakeInTurnAsync(more, cancellationToken).ConfigureAwait(false);
            memory.Measure(more);
            _held += more;
        }
    }

    /// <summary>
    /// Appends to <paramref name="into"/>, a store of the result's column, the rows <paramref name="groups"/> chose, in
    /// order: gathered from the store, built once a call over its buffers; a group without a row takes a null row, or the
    /// type's default where the column holds no null.
    /// </summary>
    internal void Append(ColumnStore into, ReadOnlySpan<int> groups, bool nullable)
    {
        Scratch.Grow(ref _picked, groups.Length);
        for (int i = 0; i < groups.Length; i++)
        {
            int row = _rows[Place(groups[i])];
            _picked[i] = row >= 0 ? row : Missing(nullable);
        }

        _arena!.ResetKeepingBlocks();
        int root = _store!.Build(_arena, _store.Rows);
        StoreRows.Append(into, _arena, CanonicalFilter.Apply(_arena, root, _picked.AsSpan(0, groups.Length)), validated: true);
    }

    /// <summary>The store's row a group without a row takes, added on the first ask of a fetch.</summary>
    private int Missing(bool nullable)
    {
        if (_missing < 0)
        {
            if (nullable)
            {
                _store!.AppendNull();
            }
            else
            {
                _store!.AppendDefault();
            }

            long more = More();
            if (more > 0)
            {
                _memory?.HoldOn(more);
                _held += more;
            }

            _missing = _store.Rows - 1;
        }

        return _missing;
    }

    /// <summary>The rows appended accepted, and what the store came to hold past what is reserved for it: its buffers, grown by doubling, at most twice its bytes.</summary>
    private long More()
    {
        _store!.Commit();
        return (2 * _store.CommittedBytes) - _held;
    }
}

/// <summary>A column of chosen rows that holds no single value, in a result: the groups' rows gathered from where the fetch kept them.</summary>
internal sealed class ChosenRowsColumn(string name, VortexType type, IChosenColumn node) : ResultColumn(name, type)
{
    internal override void Append(AggregationOutcome outcome, ColumnStore store, ReadOnlySpan<int> groups) =>
        ((ChosenRows)outcome.ChosenOf(node)).Append(store, groups, Type.IsNullable);
}

/// <summary>
/// The late reading of chosen rows: once a pass has kept each group's rows as positions, the rows
/// of a set of groups are sorted and taken from the source in one take, each row once whatever
/// number of choices and groups it serves, for the columns read from them alone, which decodes only
/// those rows where the encoding allows. A first row and a last that share their chunks decode
/// them once.
/// </summary>
internal static class ChosenFetch
{
    /// <summary>The groups whose chosen rows are read at once when memory is short.</summary>
    private const int LeastAtOnce = 1_024;

    /// <summary>The rows of a batch of <paramref name="batchRows"/> at most whose chosen rows are read alone: as many as the budget leaves the take that reads them.</summary>
    internal static int Batched(ScanSpec spec, QueryMemory? memory, int batchRows)
    {
        int rows = memory is null ? 0 : AggregationEngine.Batched(spec, memory, lanes: 1).Options.BatchRows;
        return rows > 0 ? Math.Min(rows, batchRows) : batchRows;
    }

    /// <summary>
    /// How many of the <paramref name="rows"/> left of a batch have their chosen rows read at once: all of them, or a few when
    /// memory is short, whose texts and lists weigh what no one knows before they are read.
    /// </summary>
    internal static int AtOnce(QueryMemory? memory, int rows) => memory is { IsShort: true } ? Math.Min(rows, LeastAtOnce) : rows;

    /// <summary>Fetches the columns of the chosen rows of <paramref name="groups"/> into <paramref name="outcome"/>.</summary>
    /// <param name="outcome">The aggregation whose slots hold the positions, and where the values go.</param>
    /// <param name="source">The source the pass read.</param>
    /// <param name="spec">The pass's scan, whose options the take keeps; its filter is not applied again, the rows being kept already.</param>
    /// <param name="metrics">Where the take's reads count.</param>
    /// <param name="groups">The groups whose rows are read.</param>
    /// <param name="cancellationToken">Cancels the take.</param>
    /// <param name="choice">The one choice whose rows are read, by its place in the plan; every one by default.</param>
    internal static async ValueTask FetchAsync(
        AggregationOutcome outcome, ScanSource source, ScanSpec spec, ScanCounters metrics, BlockSlice<int> groups, CancellationToken cancellationToken, int choice = -1)
    {
        (IAggregateNode Row, int[] Columns)[] choices = choice < 0 ? outcome.Plan.ChosenRows : [outcome.Plan.ChosenRows[choice]];

        // Reserved under the result's memory while the take runs, with the lanes that read it: the blocks the rows are sorted
        // and read by, and what the take may make of the positions, a long a group and choice, as a dataset's objects each
        // list their own. The take reads the sorted positions in place.
        int entries = groups.Length * choices.Length;
        long beside = ((entries < LeastSorted ? 3 : 5) * Blocks.BytesFor<long>(entries)) + (2 * Blocks.BytesFor<int>(entries));
        int degree = source.Session.DegreeOf(spec.Options.DegreeOfParallelism);
        QueryMemory? memory = outcome.Memory;
        using Rereading rereading = await Rereading.BeginAsync(memory, degree, spec, beside, cancellationToken).ConfigureAwait(false);
        IChosenColumn[] chosen = outcome.Plan.Chosen;
        int most = 0;
        foreach (int group in groups.Span)
        {
            most = Math.Max(most, group + 1);
        }

        foreach ((_, int[] columns) in choices)
        {
            foreach (int column in columns)
            {
                outcome.ChosenOf(chosen[column]).EnsureGroups(groups.Span, most, memory, source.Session);
            }
        }

        // Each row a group chose, with the choice and the group it serves; a group without a row
        // for a choice has the choice's columns left empty.
        Block<long> positions = Blocks.Rent<long>(entries);
        Block<long> owners = default;
        Block<int> rowOf = default;
        Block<int> groupOf = default;
        try
        {
            owners = Blocks.Rent<long>(entries);
            rowOf = Blocks.Rent<int>(entries);
            groupOf = Blocks.Rent<int>(entries);

            // On as many lanes as were admitted, the scan's own when that is all it asked for.
            ScanSpec pass = rereading.Pass;
            pass = pass with { Options = pass.Options with { DegreeOfParallelism = rereading.Lanes < degree ? rereading.Lanes : spec.Options.DegreeOfParallelism } };
            await ReadChosenAsync(outcome, source, pass, metrics, groups, chosen, choices, positions, owners, rowOf, groupOf, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            Blocks.Return(positions);
            Blocks.Return(owners);
            Blocks.Return(rowOf);
            Blocks.Return(groupOf);
        }
    }

    /// <summary>
    /// The rows <paramref name="groups"/> chose, sorted into one take of the source, and read into the columns of the
    /// chosen rows: <paramref name="positions"/>, <paramref name="owners"/>, <paramref name="rowOf"/> and
    /// <paramref name="groupOf"/> are scratch an entry a group and choice long at least.
    /// </summary>
    private static async ValueTask ReadChosenAsync(
        AggregationOutcome outcome, ScanSource source, ScanSpec spec, ScanCounters metrics, BlockSlice<int> groups,
        IChosenColumn[] chosen, (IAggregateNode Row, int[] Columns)[] choices, Block<long> positions, Block<long> owners, Block<int> rowOf, Block<int> groupOf,
        CancellationToken cancellationToken)
    {
        int[] ofChoice = new int[choices.Length + 1];
        int count = 0;
        for (int r = 0; r < choices.Length; r++)
        {
            AggregateSlot<long> slot = (AggregateSlot<long>)outcome.SlotOf(choices[r].Row);
            foreach (int group in groups.Span)
            {
                long position = slot.Result(group);
                if (position >= 0)
                {
                    positions[count] = position;
                    owners[count++] = ((long)r << 32) | (uint)group;
                    ofChoice[r + 1]++;
                    continue;
                }

                foreach (int column in choices[r].Columns)
                {
                    outcome.ChosenOf(chosen[column]).Clear(group);
                }
            }
        }

        if (count == 0)
        {
            return;
        }

        // A take reads its positions in order, each once: the rows sorted, a row two choices share
        // read for both. Each choice lists, in that order, the row of the take it reads and the
        // group it serves.
        Sort(positions, owners, count);
        for (int r = 0; r < choices.Length; r++)
        {
            ofChoice[r + 1] += ofChoice[r];
        }

        int[] next = ofChoice[..^1];
        int distinct = 0;
        for (int e = 0; e < count; e++)
        {
            if (distinct == 0 || positions[distinct - 1] != positions[e])
            {
                positions[distinct++] = positions[e];
            }

            int at = next[(int)(owners[e] >> 32)]++;
            rowOf[at] = distinct - 1;
            groupOf[at] = (int)owners[e];
        }

        FieldMaskBuilder mask = new FieldMaskBuilder();
        foreach ((_, int[] columns) in choices)
        {
            foreach (int column in columns)
            {
                mask.Include(chosen[column].Read.FieldPath);
            }
        }

        ScanSpec take = spec with
        {
            Filter = null,
            MatchesNothing = false,
            Rows = null,
            Take = new BlockMemory<long>(positions).Memory[..distinct],
            Projection = mask.Build(),
            OrderPath = null,
            Descending = false,
            KeepEncodings = false,
            SinkDecodes = false,
            PositionsUnread = false,
            Analysis = null,
            Answering = null,
            Options = spec.Options with { Compact = true },
        };

        // Each batch of the take: for each choice, its rows among the batch's, read into its columns.
        int first = 0;
        int[] read = ofChoice[..^1];
        await foreach (RecordBatch batch in source.Rows.BatchesAsync(take, metrics).WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            int rows = batch.RowCount;
            if (first + rows > distinct)
            {
                throw new InvalidOperationException($"A take of {distinct} rows delivered more.");
            }

            for (int r = 0; r < choices.Length; r++)
            {
                int from = read[r];
                int until = from;
                while (until < ofChoice[r + 1] && rowOf[until] < first + rows)
                {
                    until++;
                }

                if (until == from)
                {
                    continue;
                }

                foreach (int column in choices[r].Columns)
                {
                    int node = FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, chosen[column].Read.Field, rows);
                    outcome.ChosenOf(chosen[column]).Read(batch, node, first, rowOf.AsSpan(from, until - from), groupOf.AsSpan(from, until - from));
                }

                read[r] = until;
            }

            foreach (IChosenColumn column in chosen)
            {
                await outcome.ChosenOf(column).HoldReadAsync(cancellationToken).ConfigureAwait(false);
            }

            first += rows;
        }

        if (first != distinct)
        {
            throw new InvalidOperationException($"A take of {distinct} rows delivered {first}.");
        }
    }

    /// <summary>The digits of a position a pass of <see cref="Sort"/> orders by.</summary>
    private const int DigitBits = 11;

    /// <summary>The positions from which <see cref="Sort"/> orders them by their digits, into blocks as long as theirs.</summary>
    private const int LeastSorted = 4_096;

    /// <summary>
    /// Sorts the first <paramref name="count"/> positions ascending, their owners with them: below
    /// a few thousand by comparison, above by their digits, from the lowest, each pass stable, as
    /// many passes as the largest position has digits. A position is a row of the source, so two
    /// passes order four million rows; a comparison sort of a million would take ten times longer.
    /// </summary>
    private static void Sort(Block<long> positions, Block<long> owners, int count)
    {
        if (count < LeastSorted)
        {
            positions.AsSpan(0, count).Sort(owners.AsSpan(0, count));
            return;
        }

        long largest = 0;
        for (int i = 0; i < count; i++)
        {
            largest = Math.Max(largest, positions[i]);
        }

        Block<long> fromPositions = positions;
        Block<long> fromOwners = owners;
        Block<long> intoPositions = Blocks.Rent<long>(count);
        Block<long> intoOwners = Blocks.Rent<long>(count);
        Block<int> starts = Blocks.Rent<int>(1 << DigitBits);
        try
        {
            for (int shift = 0; shift < 64 && (largest >> shift) > 0; shift += DigitBits)
            {
                starts.Clear();
                for (int i = 0; i < count; i++)
                {
                    starts[(int)((fromPositions[i] >> shift) & ((1 << DigitBits) - 1))]++;
                }

                int start = 0;
                for (int d = 0; d < starts.Length; d++)
                {
                    (starts[d], start) = (start, start + starts[d]);
                }

                for (int i = 0; i < count; i++)
                {
                    int at = starts[(int)((fromPositions[i] >> shift) & ((1 << DigitBits) - 1))]++;
                    intoPositions[at] = fromPositions[i];
                    intoOwners[at] = fromOwners[i];
                }

                (fromPositions, intoPositions) = (intoPositions, fromPositions);
                (fromOwners, intoOwners) = (intoOwners, fromOwners);
            }

            if (!fromPositions.SameBytes(positions))
            {
                fromPositions.AsSpan(0, count).CopyTo(positions);
                fromOwners.AsSpan(0, count).CopyTo(owners);
            }
        }
        finally
        {
            // The rented pair is whichever two the passes did not leave the result in.
            Blocks.Return(fromPositions.SameBytes(positions) ? intoPositions : fromPositions);
            Blocks.Return(fromOwners.SameBytes(owners) ? intoOwners : fromOwners);
            Blocks.Return(starts);
        }
    }
}
