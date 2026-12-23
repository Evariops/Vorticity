using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The distinct non-null text or binary values of each group: every value once in a table that numbers it, whatever the
/// groups that hold it, and the (group, number) pairs in another (<see cref="DistinctPairs{TValue}"/>). A slot of one group
/// alone, a count over the whole scan, holds the table of values only, its count their number.
/// </summary>
/// <remarks>
/// A pair of a group and the bytes of a value in one table copied and hashed each row's value behind its group's number, a
/// row at a time, and held a value as many times as groups met it: 2·10⁶ rows of 2·10⁵ urls by a hundred groups held 1.9
/// million urls and took 490 ms of a lane where the group by of the urls took 230. A value's hash is its own now, taken with
/// those of the rows beside it, and a dictionary's value is looked up once for all the rows of its codes.
/// </remarks>
internal sealed class BytesDistinctSlot : AggregateSlot<long>, IPairedSlot
{
    /// <summary>The rows numbered at a time, their hashes and numbers on the stack.</summary>
    private const int Chunk = 256;

    /// <summary>The values no kept group holds any more that a keep leaves in the table at least, not worth a pass over it.</summary>
    private const int LeastForgotten = 1024;

    // Every value met, numbered as it came; past a keep, some of groups let go.
    private ByteKeyTable _values = new ByteKeyTable();

    // The pairs of a group and a value's number; empty for a slot of one group.
    private DistinctPairs<int> _pairs = new DistinctPairs<int>();

    // Whether the slot holds group 0 alone, whose values are the table's.
    private bool _one;
    private Block<long> _counts;
    private int _groups;
    private MaskCache _rows;
    private SeenPairs _met;
    private CodeSet _distinct;

    // The number of each code of the dictionary read last, -1 for one not looked up yet, the codes left to look up, and
    // the dictionary, known when the arena names it: a chunk's, which every batch of its rows views.
    private ScratchBlock<int> _codes;
    private int _codesLeft;
    private CanonicalOrigin _codesOf;

    // The account the tables and the counts grow under, the query's memory's.
    private TableArrays _account = TableArrays.Uncounted;

    /// <summary>The account the slot grows from, set as it is made, before any value: its table made again on it.</summary>
    internal override void Govern(TableArrays account)
    {
        _account = account;
        _values = new ByteKeyTable(account);
        _pairs.Govern(account);
    }

    /// <summary>The values, the pairs and the counts, back to the account.</summary>
    internal override void Release()
    {
        _values.Release();
        _pairs.Release();
        _account.Return(_counts);
        _counts = default;
        _groups = 0;
        _rows.Release();
        _met.Release();
        _distinct.Release();
        Scratch.Return(ref _codes);
        _codesOf = default;
    }

    internal override void Ungrouped() => _one = true;

    internal override void EnsureGroups(int groups)
    {
        if (groups > _counts.Length)
        {
            TableArrays.Resize(_account, ref _counts, Scratch.Capacity(groups, _counts.Length));
        }

        if (!_one)
        {
            _pairs.EnsureGroups(groups);
        }

        _groups = Math.Max(_groups, groups);
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
        int before = _values.Count;
        CanonicalArena arena = input.Arena;
        int node = input.Node;
        switch (EncodedForms.EncodingOf(arena, node))
        {
            case ColumnEncoding.Constant:
                if (RowMasks.Count(_rows.And(input, input.Selection, ArenaWords.Validity(arena, node)), start, end) > 0)
                {
                    Take(group, _values.GetOrAdd(BytesBlock.Constant(arena, node), out _));
                }

                break;

            case ColumnEncoding.RunEnd:
                Run(input, start, end, group);
                break;

            case ColumnEncoding.Dictionary:
                Coded(input, start, end, group);
                break;

            default:
            {
                BytesBlock values = BytesBlock.Canonical(arena, node, out ReadOnlySpan<ulong> valid);
                Numbered(values, new RowCursor(_rows.And(input, input.Selection, valid), start, end), [], group);
                break;
            }
        }

        if (_one)
        {
            _counts[0] += _values.Count - before;
        }
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        if (_one)
        {
            StepRange(input, input.Start, input.End, 0);
            return;
        }

        CanonicalArena arena = input.Arena;
        int node = input.Node;
        switch (EncodedForms.EncodingOf(arena, node))
        {
            case ColumnEncoding.Constant:
            {
                RowCursor rows = new RowCursor(_rows.And(input, input.Selection, ArenaWords.Validity(arena, node)), input.Start, input.End);
                int number = -1;
                while (rows.Next(out int row))
                {
                    if (number < 0)
                    {
                        number = _values.GetOrAdd(BytesBlock.Constant(arena, node), out _);
                    }

                    Take(groups[row], number);
                }

                return;
            }

            case ColumnEncoding.Dictionary:
                Coded(input, groups);
                return;

            default:
            {
                BytesBlock values = BytesBlock.Canonical(arena, node, out ReadOnlySpan<ulong> valid);
                Numbered(values, new RowCursor(_rows.And(input, input.Selection, valid), input.Start, input.End), groups, 0);
                return;
            }
        }
    }

    /// <summary>The value of each run that holds a row of [<paramref name="start"/>, <paramref name="end"/>), once.</summary>
    private void Run(in BatchInput input, int start, int end, int group)
    {
        CanonicalArena arena = input.Arena;
        int runs = EncodedForms.RunEnd(arena, input.Node, out ReadOnlySpan<uint> ends);
        BytesBlock values = BytesBlock.Canonical(arena, runs, out ReadOnlySpan<ulong> valid);
        ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, ArenaWords.Validity(arena, input.Node));
        int r = Runs.FirstEndingAfter(ends, start);
        int runStart = r == 0 ? 0 : (int)ends[r - 1];
        for (; r < ends.Length && runStart < end; r++)
        {
            int runEnd = Math.Min((int)ends[r], input.Rows);
            if (StorageValues.IsValid(valid, r) && RowMasks.Count(rows, Math.Max(runStart, start), Math.Min(runEnd, end)) > 0)
            {
                Take(group, _values.GetOrAdd(values[r], out _));
            }

            runStart = runEnd;
        }
    }

    /// <summary>
    /// The values of a column in full form at the rows of <paramref name="rows"/>, each to the group
    /// <paramref name="groups"/> gives its row, or all to <paramref name="group"/> when it is empty: <see cref="Chunk"/>
    /// rows at a time, hashed, then numbered side by side.
    /// </summary>
    [SkipLocalsInit]
    private void Numbered(BytesBlock values, RowCursor rows, ReadOnlySpan<int> groups, int group)
    {
        Span<int> gathered = stackalloc int[Chunk];
        Span<ulong> hashes = stackalloc ulong[Chunk];
        Span<int> numbers = stackalloc int[Chunk];
        ulong seed = MergeHash.Seed;
        bool more = true;
        while (more)
        {
            int count = 0;
            while (count < Chunk && (more = rows.Next(out int row)))
            {
                gathered[count] = row;
                hashes[count++] = MergeHash.Of(values[row], seed);
            }

            _values.GetOrAddMany(hashes[..count], values, gathered[..count], numbers);
            if (_one)
            {
                continue;
            }

            if (groups.IsEmpty)
            {
                for (int i = 0; i < count; i++)
                {
                    Take(group, numbers[i]);
                }

                continue;
            }

            for (int i = 0; i < count; i++)
            {
                Take(groups[gathered[i]], numbers[i]);
            }
        }
    }

    /// <summary>The values a range of a dictionary's rows names, each once.</summary>
    private void Coded(in BatchInput input, int start, int end, int group)
    {
        CanonicalArena arena = input.Arena;
        int entries = EncodedForms.Dictionary(arena, input.Node, out ReadOnlySpan<uint> codes);
        BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
        Span<int> numbers = Codes(arena, entries, dictionary.Length);
        if (_one)
        {
            // Every code looked up already, by the rows before: none of these is new.
            if (_codesLeft == 0)
            {
                return;
            }

            RowCursor all = new RowCursor(_rows.And(input, input.Selection, ArenaWords.Validity(arena, input.Node)), start, end);
            while (all.Next(out int row))
            {
                int code = (int)codes[row];
                if (numbers[code] >= 0)
                {
                    continue;
                }

                if (StorageValues.IsValid(valid, code))
                {
                    LookUp(numbers, dictionary, code);
                }
                else
                {
                    // A null's code, no number of its own: looked at once all the same.
                    numbers[code] = 0;
                    _codesLeft--;
                }
            }

            return;
        }

        ReadOnlySpan<ulong> rows = _rows.And(input, input.Selection, ArenaWords.Validity(arena, input.Node));
        if (end - start < dictionary.Length)
        {
            foreach (int code in _distinct.Few(codes, rows, start, end, dictionary.Length))
            {
                if (StorageValues.IsValid(valid, code))
                {
                    Take(group, Look(numbers, dictionary, code));
                }
            }

            return;
        }

        Span<byte> seen = _distinct.Table(dictionary.Length);
        RowCursor marked = new RowCursor(rows, start, end);
        while (marked.Next(out int row))
        {
            seen[(int)codes[row]] = 1;
        }

        for (int code = 0; code < seen.Length; code++)
        {
            if (seen[code] != 0 && StorageValues.IsValid(valid, code))
            {
                Take(group, Look(numbers, dictionary, code));
            }
        }
    }

    /// <summary>
    /// The rows of a dictionary block, each its group's value through its code: a pair of a group and a code met again in the
    /// batch since it was last looked at is passed over (<see cref="SeenPairs"/>).
    /// </summary>
    private void Coded(in BatchInput input, ReadOnlySpan<int> groups)
    {
        CanonicalArena arena = input.Arena;
        int entries = EncodedForms.Dictionary(arena, input.Node, out ReadOnlySpan<uint> codes);
        BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
        Span<int> numbers = Codes(arena, entries, dictionary.Length);
        RowCursor rows = new RowCursor(_rows.And(input, input.Selection, ArenaWords.Validity(arena, input.Node)), input.Start, input.End);
        Span<ulong> met = _met.Of(input);
        while (rows.Next(out int row))
        {
            uint code = codes[row];
            int group = groups[row];
            ulong pair = ((ulong)(uint)group << 32) | code;
            ref ulong slot = ref met[(int)((pair * 0x9E37_79B9_7F4A_7C15UL) >> (64 - SeenPairs.Bits))];
            if (slot == pair || !StorageValues.IsValid(valid, (int)code))
            {
                continue;
            }

            slot = pair;
            Take(group, Look(numbers, dictionary, (int)code));
        }
    }

    /// <summary>
    /// The number of each code of the dictionary at node <paramref name="values"/> of <paramref name="arena"/>, -1 for one not
    /// looked up yet: those the batches before looked up when they read the same dictionary.
    /// </summary>
    private Span<int> Codes(CanonicalArena arena, int values, int entries)
    {
        CanonicalOrigin origin = arena.OriginOf(values);
        if (!origin.IsKnown || origin != _codesOf)
        {
            Scratch.Grow(ref _codes, entries);
            _codes.AsSpan(0, entries).Fill(-1);
            _codesOf = origin;
            _codesLeft = entries;
        }

        return _codes.AsSpan(0, entries);
    }

    /// <summary>The number of code <paramref name="code"/>'s value, looked up the first time.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Look(Span<int> numbers, BytesBlock dictionary, int code)
    {
        int number = numbers[code];
        return number >= 0 ? number : LookUp(numbers, dictionary, code);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int LookUp(Span<int> numbers, BytesBlock dictionary, int code)
    {
        _codesLeft--;
        return numbers[code] = _values.GetOrAdd(dictionary[code], out _);
    }

    /// <summary>Counts value <paramref name="number"/> at <paramref name="group"/> when the pair is new; nothing for a slot of one group, whose values are its count.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Take(int group, int number)
    {
        if (!_one && _pairs.Add(group, number))
        {
            _counts[group]++;
        }
    }

    /// <summary>Adds <paramref name="value"/> to <paramref name="group"/>.</summary>
    private void Add(int group, ReadOnlySpan<byte> value)
    {
        int number = _values.GetOrAdd(value, out bool added);
        if (_one)
        {
            _counts[0] += added ? 1 : 0;
            return;
        }

        Take(group, number);
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        BytesDistinctSlot source = (BytesDistinctSlot)other;
        ByteKeyTable values = source._values;
        if (_one)
        {
            int before = _values.Count;
            for (int number = 0; number < values.Count; number++)
            {
                _values.GetOrAdd(values.KeyOf(number), values.SeedHashOf(number), out _);
            }

            _counts[0] += _values.Count - before;
            return;
        }

        ScratchBlock<int> given = default;
        try
        {
            // Each of the other's values numbered here the first time a pair names it.
            Scratch.Grow(ref given, values.Count);
            Span<int> numbers = given.AsSpan(0, values.Count);
            numbers.Fill(-1);
            DistinctPairs<int> pairs = source._pairs;
            if (from.Length == source._groups && Numbers.AreUpto(from))
            {
                // Every group of the other: its pairs in the order they lie, each to its group's target.
                for (int pair = 0; pair < pairs.Count; pair++)
                {
                    Take(into[pairs.GroupAt(pair)], NumberOf(values, numbers, pairs.ValueAt(pair)));
                }

                return;
            }

            // Some of them, a part of a parallel merge: their chains alone.
            for (int i = 0; i < from.Length; i++)
            {
                for (int pair = pairs.LastOf(from[i]); pair >= 0; pair = pairs.Before(pair))
                {
                    Take(into[i], NumberOf(values, numbers, pairs.ValueAt(pair)));
                }
            }
        }
        finally
        {
            Scratch.Return(ref given);
        }
    }

    /// <summary>The number here of value <paramref name="number"/> of <paramref name="values"/>, another slot's, kept in <paramref name="numbers"/>.</summary>
    private int NumberOf(ByteKeyTable values, Span<int> numbers, int number)
    {
        int known = numbers[number];
        return known >= 0 ? known : numbers[number] = _values.GetOrAdd(values.KeyOf(number), values.SeedHashOf(number), out _);
    }

    internal override long Result(int group) => _counts[group];

    internal override bool SpillsStates => true;

    /// <summary>The counts and chains of the groups, the values and the pairs, a new value and a new pair a row at most.</summary>
    internal override long GrowthFor(int more) => GrowthFor(more, more, more);

    /// <summary>The counts and chains of the new groups, and every value and pair of the other's, which may all be new where their groups are not.</summary>
    internal override long GrowthFor(AggregateSlot from, int groups)
    {
        BytesDistinctSlot source = (BytesDistinctSlot)from;
        return GrowthFor(groups, source._values.Count, source._pairs.Count);
    }

    private long GrowthFor(int groups, int values, int pairs) =>
        _values.GrowthFor(values)
        + (_one ? 0 : _pairs.GrowthFor(pairs) + TableGrowth.Of(_groups, groups, _counts.Length, _counts.Length, sizeof(long) + sizeof(int)));

    /// <summary>Each group's values, their number first, each after its length.</summary>
    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        foreach (int group in groups)
        {
            int at = buffer.Length;
            buffer.Write(0);
            int written = 0;
            if (_one)
            {
                for (; written < _values.Count; written++)
                {
                    buffer.WriteBytes(_values.KeyOf(written));
                }
            }
            else
            {
                for (int pair = _pairs.LastOf(group); pair >= 0; pair = _pairs.Before(pair))
                {
                    buffer.WriteBytes(_values.KeyOf(_pairs.ValueAt(pair)));
                    written++;
                }
            }

            buffer.Patch(at, written);
        }
    }

    internal override void ReadStates(ref SpillReader reader, int count) => ReadStates(ref reader, count, PairPass.All);

    internal override bool CountsPairs => true;

    internal override void ReadStates(ref SpillReader reader, int count, PairPass pass)
    {
        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            int values = reader.Read<int>();
            for (int v = 0; v < values; v++)
            {
                ReadOnlySpan<byte> value = reader.Bytes();
                if (pass.Whole || pass.Keeps(PairPass.Of(value)))
                {
                    Add(group, value);
                }
            }
        }
    }

    internal override void PassDone(bool last)
    {
        _codesOf = default;
        if (!last)
        {
            _values.Clear();
            _pairs.Clear();
            return;
        }

        _values.Release();
        _values = new ByteKeyTable(_account);
        _pairs.Release();
        _pairs = new DistinctPairs<int>();
        _pairs.Govern(_account);
    }

    public long Pairs => _one ? _values.Count : _pairs.Count;

    /// <summary>
    /// The values of every lane numbered alike first, by parts of their hash side by side, then the pairs of a group and
    /// one of those numbers counted by parts (<see cref="PairedParts.CountAsync"/>); for a slot of one group, the values of
    /// the parts alone.
    /// </summary>
    public async Task MergeInPartsAsync(AggregateSlot[] slots, int[][] maps, int groups, int parts, Execution.Spread degree, QueryMemory? memory, CancellationToken cancellationToken)
    {
        BytesDistinctSlot[] all = Array.ConvertAll(slots, static slot => (BytesDistinctSlot)slot);
        int shift = 64 - BitOperations.Log2((uint)parts);
        ((int[] Placed, int[] Starts)[] cuts, _, long cut) = await PairedParts.CutAsync(
            Array.ConvertAll(all, static lane => lane._values.Count),
            (p, _, partOf) => all[p].PartsOf(shift, parts, partOf),
            groups: 0,
            parts,
            degree,
            memory,
            cancellationToken).ConfigureAwait(false);

        // The number of each lane's values among those of every lane, once the parts are read: held before it is made.
        long held = 0;
        int[] distinct = new int[parts];
        try
        {
            int[][]? numbers = null;
            if (!_one)
            {
                long bytes = 0;
                foreach (BytesDistinctSlot lane in all)
                {
                    bytes += (long)lane._values.Count * sizeof(int);
                }

                memory?.Hold(bytes, "numbers of a distinct count's values");
                held = bytes;
                numbers = Array.ConvertAll(all, static lane => GC.AllocateUninitializedArray<int>(lane._values.Count));
            }

            // The parts' tables grow under one account of the query's memory, each block reserved as it is taken.
            TableArrays tables = TableArrays.OfParts(memory);
            await SideBySide.RunAsync(
                parts,
                part =>
                {
                    ByteKeyTable table = new ByteKeyTable(tables);
                    try
                    {
                        for (int p = 0; p < all.Length; p++)
                        {
                            (int[] placed, int[] starts) = cuts[p];
                            ByteKeyTable lane = all[p]._values;
                            int[]? into = numbers?[p];
                            foreach (int number in placed.AsSpan(starts[part]..starts[part + 1]))
                            {
                                int known = table.GetOrAdd(lane.KeyOf(number), lane.SeedHashOf(number), out _);
                                if (into is not null)
                                {
                                    into[number] = known;
                                }
                            }
                        }

                        distinct[part] = table.Count;
                    }
                    finally
                    {
                        table.Release();
                    }
                },
                degree,
                cancellationToken).ConfigureAwait(false);
            if (numbers is null)
            {
                _counts[0] = 0;
                foreach (int count in distinct)
                {
                    _counts[0] += count;
                }

                _values.Clear();
                return;
            }

            // A value's number among all: its part's values after those of the parts before.
            int[] first = new int[parts];
            for (int part = 1; part < parts; part++)
            {
                first[part] = checked(first[part - 1] + distinct[part - 1]);
            }

            await SideBySide.RunAsync(all.Length, p => all[p].Renumber(numbers[p], cuts[p].Placed, cuts[p].Starts, first), degree, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            memory?.LetGo(held + cut);
        }

        EnsureGroups(groups);
        await PairedParts.CountAsync(Array.ConvertAll(all, static lane => lane._pairs), maps, groups, parts, degree, memory, _counts, cancellationToken).ConfigureAwait(false);
        _values.Clear();
        _pairs.Clear();
    }

    /// <summary>Each value's part, the top bits of its hash past <paramref name="shift"/>, into <paramref name="partOf"/>; where each part starts once placed.</summary>
    private int[] PartsOf(int shift, int parts, int[] partOf)
    {
        int[] starts = new int[parts + 1];
        for (int number = 0; number < partOf.Length; number++)
        {
            int part = (int)(_values.SeedHashOf(number) >> shift);
            partOf[number] = part;
            starts[part + 1]++;
        }

        for (int part = 0; part < parts; part++)
        {
            starts[part + 1] += starts[part];
        }

        return starts;
    }

    /// <summary>
    /// The pairs under the numbers their values have among every lane's: those <paramref name="numbers"/> gives them in
    /// their parts, past the first number of each. The pairs are read by their numbers from then on, the values no more.
    /// </summary>
    private void Renumber(int[] numbers, int[] placed, int[] starts, int[] first)
    {
        for (int part = 0; part < first.Length; part++)
        {
            foreach (int number in placed.AsSpan(starts[part]..starts[part + 1]))
            {
                numbers[number] += first[part];
            }
        }

        for (int pair = 0; pair < _pairs.Count; pair++)
        {
            _pairs.SetValueAt(pair, numbers[_pairs.ValueAt(pair)]);
        }
    }

    /// <summary>The table of values, the pairs, and the counts.</summary>
    internal override long Footprint => _values.Footprint + (_one ? 0 : _pairs.Footprint) + ((long)_counts.Length * sizeof(long)) + ((long)_codes.Length * sizeof(int));

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        if (!_one)
        {
            _pairs.Keep(groups);
        }

        for (int i = 0; i < groups.Length; i++)
        {
            _counts[i] = _counts[groups[i]];
        }

        _counts.AsSpan(groups.Length, _groups - groups.Length).Clear();
        _groups = groups.Length;
        if (groups.IsEmpty)
        {
            _values.Clear();
            _codesOf = default;
        }
        else if (!_one && _values.Count > (2L * _pairs.Count) + LeastForgotten)
        {
            Forget();
        }
    }

    /// <summary>The pairs and the values forgotten in place, no spare arrays kept beside the pairs' as a keep's are.</summary>
    internal override void Clear()
    {
        _pairs.Clear();
        _values.Clear();
        _codesOf = default;
        _counts.AsSpan(0, _groups).Clear();
        _groups = 0;
    }

    /// <summary>
    /// Forgets the values no pair names any more: a group by that streams lets its groups go a batch at a time, and holds
    /// at most twice the values of those it keeps. The others are numbered again, and their pairs under those numbers.
    /// </summary>
    private void Forget()
    {
        int held = _values.Count;
        ScratchBlock<int> given = default;
        try
        {
            Scratch.Grow(ref given, 2 * held);
            Span<int> numbers = given.AsSpan(0, held);
            Span<int> kept = given.AsSpan(held, held);
            numbers.Clear();
            for (int pair = 0; pair < _pairs.Count; pair++)
            {
                numbers[_pairs.ValueAt(pair)] = 1;
            }

            int count = 0;
            for (int number = 0; number < held; number++)
            {
                if (numbers[number] != 0)
                {
                    numbers[number] = count;
                    kept[count++] = number;
                }
            }

            _values.Retain(kept[..count]);
            for (int pair = 0; pair < _pairs.Count; pair++)
            {
                _pairs.SetValueAt(pair, numbers[_pairs.ValueAt(pair)]);
            }

            _pairs.PlaceAgain();
            _codesOf = default;
        }
        finally
        {
            Scratch.Return(ref given);
        }
    }
}
