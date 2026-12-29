using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The distinct non-null text or binary values of each group: every value once in a table that numbers it, whatever the
/// groups that hold it, and the (group, number) pairs apart (<see cref="DistinctPairs{TValue}"/>). A slot of one group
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

    /// <summary>
    /// Room for the values that <paramref name="expected"/> rows will meet, as a uniform column's: grown by doubling, their
    /// table placed every one again at each step.
    /// </summary>
    internal override void Foretell(long rows, long expected, long groups, QueryMemory? memory, int lanes, bool whole)
    {
        long values = AggregationPartition.ForetoldValues(rows, _values.Count, expected);
        if (values >= 2L * _values.Count && values <= int.MaxValue / 4
            && (memory is null || memory.CanGrow(_values.GrowthFor((int)values - _values.Count) * lanes)))
        {
            _values.Reserve((int)values, (int)values);
        }

        // Pairs whose bits, a value's number each, would weigh less than their table are left to become them.
        if (whole && !_one && groups <= int.MaxValue
            && DistinctBits.BytesFor((int)groups, 0, Math.Max(values, 1) - 1) > DistinctPairs<int>.BytesOf(AggregationPartition.ForetoldValues(rows, _pairs.Count, expected)))
        {
            _pairs.TryLay(rows, expected, groups, memory, lanes, _counts);
        }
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
                _pairs.AddMany(group, numbers[..count], _counts);
                continue;
            }

            // The rows' groups in place of the rows, read already.
            for (int i = 0; i < count; i++)
            {
                gathered[i] = groups[gathered[i]];
            }

            _pairs.AddMany(gathered[..count], numbers[..count], _counts);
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

                // The last code of the dictionary: the rows after can only name one looked up.
                if (_codesLeft == 0)
                {
                    return;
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

    /// <summary>The rows of a dictionary block, each its group's value through its code.</summary>
    [SkipLocalsInit]
    private void Coded(in BatchInput input, ReadOnlySpan<int> groups)
    {
        CanonicalArena arena = input.Arena;
        int entries = EncodedForms.Dictionary(arena, input.Node, out ReadOnlySpan<uint> codes);
        BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
        Span<int> known = Codes(arena, entries, dictionary.Length);
        RowCursor rows = new RowCursor(_rows.And(input, input.Selection, ArenaWords.Validity(arena, input.Node)), input.Start, input.End);
        Span<int> of = stackalloc int[Chunk];
        Span<int> numbers = stackalloc int[Chunk];
        bool more = true;
        while (more)
        {
            int count = 0;
            while (count < Chunk && (more = rows.Next(out int row)))
            {
                int code = (int)codes[row];
                int number = known[code];
                if (number < 0)
                {
                    if (!StorageValues.IsValid(valid, code))
                    {
                        continue;
                    }

                    number = LookUp(known, dictionary, code);
                }

                of[count] = groups[row];
                numbers[count++] = number;
            }

            _pairs.AddMany(of[..count], numbers[..count], _counts);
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
            Span<int> entries = stackalloc int[Chunk];
            Span<int> known = stackalloc int[Chunk];
            for (int start = 0; start < values.Count; start += Chunk)
            {
                int count = Math.Min(Chunk, values.Count - start);
                for (int i = 0; i < count; i++)
                {
                    entries[i] = start + i;
                }

                _values.GetOrAddMany(values, entries[..count], known);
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
            bool whole = from.Length == source._groups && Numbers.AreUpto(from);
            if (whole && (Laid || source.Laid))
            {
                // Values that go with no pair held are numbered too: each came with a row of the other's.
                for (int number = 0; number < numbers.Length; number++)
                {
                    _ = NumberOf(values, numbers, number);
                }

                _ = _pairs.TryMergeLaid(pairs, into, numbers, _counts);
                return;
            }

            Settle();
            source.Settle();
            if (whole)
            {
                // Every group of the other: its pairs in the order they lie, each to its group's target.
                DistinctPairs<int>.Walk all = pairs.All();
                while (all.Next(out int group, out int number))
                {
                    Take(into[group], NumberOf(values, numbers, number));
                }

                return;
            }

            // Some of them, a part of a parallel merge: their own pairs alone.
            for (int i = 0; i < from.Length; i++)
            {
                DistinctPairs<int>.Walk walk = pairs.Of(from[i]);
                while (walk.Next(out _, out int number))
                {
                    Take(into[i], NumberOf(values, numbers, number));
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

    internal override long Result(int group) => _pairs.Laid is null ? _counts[group] : throw PairedParts.Uncounted();

    /// <inheritdoc/>
    internal override void Settle() => _pairs.Settle(_counts);

    /// <inheritdoc/>
    public bool Laid => _pairs.Laid is not null;

    internal override bool SpillsStates => true;

    /// <summary>The counts of the groups, the values and the pairs, a new value and a new pair a row at most.</summary>
    internal override long GrowthFor(int more) => GrowthFor(more, more, more);

    /// <summary>The counts of the new groups, and every value and pair of the other's, which may all be new where their groups are not.</summary>
    internal override long GrowthFor(AggregateSlot from, int groups)
    {
        BytesDistinctSlot source = (BytesDistinctSlot)from;
        return GrowthFor(groups, source._values.Count, (int)Math.Min(source._pairs.Count, int.MaxValue));
    }

    private long GrowthFor(int groups, int values, int pairs) =>
        _values.GrowthFor(values)
        + (_one ? 0 : _pairs.GrowthFor(groups, pairs, 0, (long)_values.Count + values) + TableGrowth.Of(_groups, groups, _counts.Length, _counts.Length, sizeof(long)));

    /// <summary>Each group's values, their number first, each after its length.</summary>
    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer) => WriteStates(groups, buffer, PairPass.All, long.MaxValue);

    /// <summary>A group's values, each of the length of them all on average.</summary>
    internal override long PairBytes(int group) => _values.Count == 0 ? 0 : _counts[group] * (_values.Footprint / _values.Count);

    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer, PairPass share, long most)
    {
        _pairs.Order();
        foreach (int group in groups)
        {
            int at = buffer.Length;
            buffer.Write(0);
            PairPass of = PairBytes(group) > most ? share : PairPass.All;
            if (of.Whole && share.Pass > 0)
            {
                continue;
            }

            int written = 0;
            if (_one)
            {
                for (int number = 0; number < _values.Count; number++)
                {
                    written += Write(_values.KeyOf(number), of, buffer);
                }
            }
            else
            {
                DistinctPairs<int>.Walk walk = _pairs.Of(group);
                while (walk.Next(out _, out int number))
                {
                    written += Write(_values.KeyOf(number), of, buffer);
                }
            }

            buffer.Patch(at, written);
        }
    }

    /// <summary>Writes <paramref name="value"/> when <paramref name="share"/> keeps it: 1, or 0.</summary>
    private static int Write(ReadOnlySpan<byte> value, PairPass share, SpillBuffer buffer)
    {
        if (!share.Whole && !share.Keeps(PairPass.Of(value)))
        {
            return 0;
        }

        buffer.WriteBytes(value);
        return 1;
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
    /// the parts alone. The values of one lane alone have their numbers already.
    /// </summary>
    public async Task MergeInPartsAsync(AggregateSlot[] slots, int[][] maps, int groups, int parts, Execution.Spread degree, QueryMemory? memory, CancellationToken cancellationToken)
    {
        if (slots.Length == 1 && !_one)
        {
            await PairedParts.CountAsync([_pairs], null, 0, maps, groups, parts, degree, memory, _counts, cancellationToken).ConfigureAwait(false);
            _values.Clear();
            _pairs.Clear();
            return;
        }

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

                await PairedParts.HoldAsync(memory, bytes, cancellationToken).ConfigureAwait(false);
                held = bytes;
                numbers = Array.ConvertAll(all, static lane => GC.AllocateUninitializedArray<int>(lane._values.Count));
            }

            // The parts' tables grow under one account of the query's memory, each begun in the query's turn, and counted to its
            // end whatever it takes.
            TableArrays tables = TableArrays.OfParts(memory);
            tables.Overdraws = true;
            await PairedParts.InTurnAsync(
                parts,
                static _ => QueryMemory.Chunk,
                part =>
                {
                    ByteKeyTable table = new ByteKeyTable(tables);
                    Span<int> known = stackalloc int[Chunk];
                    try
                    {
                        // Room for the values of the lane that holds most of the part, which are all apart.
                        int most = 0;
                        foreach ((_, int[] starts) in cuts)
                        {
                            most = Math.Max(most, starts[part + 1] - starts[part]);
                        }

                        table.Reserve(most, most);
                        for (int p = 0; p < all.Length; p++)
                        {
                            (int[] placed, int[] starts) = cuts[p];
                            ByteKeyTable lane = all[p]._values;
                            int[]? into = numbers?[p];
                            ReadOnlySpan<int> entries = placed.AsSpan(starts[part]..starts[part + 1]);
                            for (int start = 0; start < entries.Length; start += Chunk)
                            {
                                ReadOnlySpan<int> chunk = entries.Slice(start, Math.Min(Chunk, entries.Length - start));
                                table.GetOrAddMany(lane, chunk, known);
                                for (int i = 0; into is not null && i < chunk.Length; i++)
                                {
                                    into[chunk[i]] = known[i];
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
                memory,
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
            int values = 0;
            for (int part = 0; part < parts; part++)
            {
                first[part] = values;
                values = checked(values + distinct[part]);
            }

            await SideBySide.RunAsync(
                all.Length,
                p =>
                {
                    (int[] placed, int[] starts) = cuts[p];
                    for (int part = 1; part < parts; part++)
                    {
                        foreach (int number in placed.AsSpan(starts[part]..starts[part + 1]))
                        {
                            numbers[p][number] += first[part];
                        }
                    }
                },
                degree,
                cancellationToken).ConfigureAwait(false);
            EnsureGroups(groups);
            await PairedParts.CountAsync(
                Array.ConvertAll(all, static lane => lane._pairs), numbers, values, maps, groups, parts, degree, memory, _counts, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            memory?.LetGo(held + cut);
        }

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

    // What a slot of one group wrote to its lane's scratch, the values it held, each time its budget held them no more.
    private SpillFile? _file;
    private List<SpillRun>? _runs;

    /// <summary>The values of a slot of one group, which go to the scratch a table at a time.</summary>
    internal override bool SpillsAlone => _one;

    internal override bool Spilled => _runs is not null;

    internal override long GrowthAhead(int rows) => _values.GrowthFor(rows);

    /// <summary>The slot's values written to the lane's file as a run, each its length and its bytes, then the table let go and a new one started.</summary>
    internal override async ValueTask SpillAsync(SpillScope scope, SpillBuffer buffer, CancellationToken cancellationToken)
    {
        if (_values.Count > 0)
        {
            SpillRun run = await SpillRun.WriteAsync(_file ??= scope.NewFile(), _values.Count, Sections, WriteValues, scope.Memory, lanes: 1, cancellationToken).ConfigureAwait(false);
            (_runs ??= []).Add(run);
            scope.Ran(run.Bytes);
        }

        _values.Release();
        _values = new ByteKeyTable(_account);
        _codesOf = default;
    }

    /// <summary>The section of each value, the top byte of its hash.</summary>
    private void Sections(byte[] sections)
    {
        for (int number = 0; number < sections.Length; number++)
        {
            sections[number] = (byte)(_values.SeedHashOf(number) >> (64 - SpillRun.SectionBits));
        }
    }

    private void WriteValues(int[] placed, int start, int count, SpillBuffer buffer)
    {
        foreach (int number in placed.AsSpan(start, count))
        {
            buffer.WriteBytes(_values.KeyOf(number));
        }
    }

    /// <summary>
    /// The values every lane's runs hold, made distinct part by part (<see cref="ValueRuns"/>): the lanes' tables written as
    /// runs too first, which gives their memory to the parts.
    /// </summary>
    internal override async Task MergeSpilledAsync(AggregateSlot[] lanes, SpillScope scope, Execution.Spread spread, QueryMemory memory, CancellationToken cancellationToken)
    {
        List<SpillRun> runs = [];
        SpillBuffer page = SpillBuffer.Writing(memory);
        try
        {
            foreach (AggregateSlot slot in lanes)
            {
                BytesDistinctSlot lane = (BytesDistinctSlot)slot;
                await lane.SpillAsync(scope, page, cancellationToken).ConfigureAwait(false);
                lane._account.GiveBackAhead();
                runs.AddRange(lane._runs ?? []);
                lane._runs = null;
                lane._counts[0] = 0;
            }
        }
        finally
        {
            page.Release();
        }

        long count = await ValueRuns.CountAsync(
            runs, ByteKeyTable.BytesFor, static (account, _, least, _) => new Read(account, least), spread, memory, cancellationToken).ConfigureAwait(false);
        _counts[0] = count;
    }

    /// <summary>The values of a stretch of hashes read back (<see cref="ValueRuns"/>).</summary>
    private sealed class Read : ReadValues
    {
        private readonly ByteKeyTable _values;
        private readonly ulong _seed = MergeHash.Seed;

        internal Read(TableArrays account, int capacity)
        {
            _values = new ByteKeyTable(account);
            _values.Reserve(capacity, capacity);
        }

        internal override long Count => _values.Count;

        internal override int Add(ReadOnlySpan<byte> bytes, HashSpan span)
        {
            int at = 0;
            while (bytes.Length - at >= sizeof(int))
            {
                int length = MemoryMarshal.Read<int>(bytes[at..]);
                if (length > bytes.Length - at - sizeof(int))
                {
                    break;
                }

                ReadOnlySpan<byte> value = bytes.Slice(at + sizeof(int), length);
                ulong hash = MergeHash.Of(value, _seed);
                if (!span.Partial || span.Holds(hash))
                {
                    _ = _values.GetOrAdd(value, hash, out _);
                }

                at += sizeof(int) + length;
            }

            return at;
        }

        internal override void Release() => _values.Release();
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
        else if (!_one && !Laid && _values.Count > (2L * _pairs.Count) + LeastForgotten)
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
            DistinctPairs<int>.Walk walk = _pairs.All();
            while (walk.Next(out _, out int value))
            {
                numbers[value] = 1;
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
            _pairs.Renumber(numbers);
            _codesOf = default;
        }
        finally
        {
            Scratch.Return(ref given);
        }
    }
}
