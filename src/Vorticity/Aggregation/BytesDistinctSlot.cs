using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Paging;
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
internal sealed class BytesDistinctSlot : AggregateSlot<long>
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

    // Whether the counts are all that is left of the values.
    private bool _counted;

    // The pairs of each group, counted as each goes in; for one group alone, the values of the shares of them counted then
    // forgotten (PassDone), those held beside.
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

    // The part of each value by its number (LaidPairs), named so far, once the pairs are laid or listed by part; then the
    // numbers by part, where each part's end, and the number each has where its share is counted: written by who counts it.
    private Block<byte> _parts;
    private int _named;
    private Block<int> _byPart;
    private int[] _ends = [];
    private Block<int> _there;

    // The pairs of the share being counted, of a slot that counts shares of groups' values (CountShares); null for any other.
    private PairSet<int>? _share;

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
        _share?.Release();
        _account.Return(_parts);
        _account.Return(_byPart);
        _account.Return(_there);
        (_parts, _named, _byPart, _there) = (default, 0, default, default);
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
        if (_pairs.TurnsToLay())
        {
            Lay();
        }
    }

    internal override bool IsLaid => _pairs.Laid is not null;

    internal override void MayLay(Func<bool>? takes)
    {
        if (!_one)
        {
            _pairs.MayLay(takes);
        }
    }

    /// <summary>The pairs laid by part of their text: each group is counted with the other lanes' from then on.</summary>
    private void Lay()
    {
        _pairs.Lay(PartsNamed());
        _counts.AsSpan(0, _groups).Clear();
    }

    /// <summary>The part of every value there is, by its number.</summary>
    private ReadOnlySpan<byte> PartsNamed()
    {
        int count = _values.Count;
        if (count > _parts.Length)
        {
            TableArrays.Resize(_account, ref _parts, Scratch.Capacity(count, _parts.Length));
        }

        for (; _named < count; _named++)
        {
            _parts[_named] = (byte)LaidPairs<int>.PartOf(_values.SeedHashOf(_named));
        }

        return _parts.AsSpan(0, count);
    }

    /// <summary>The parts of the values when the pairs are laid by them; none otherwise.</summary>
    private ReadOnlySpan<byte> Parts() => IsLaid ? PartsNamed() : default;

    internal override void CutByPart()
    {
        if (_counted || !_byPart.IsDefault || _values.Count == 0)
        {
            return;
        }

        ReadOnlySpan<byte> parts = PartsNamed();
        if (!_one && !IsLaid)
        {
            Lay();
        }

        int[] ends = new int[LaidPairs<int>.Parts];
        foreach (byte part in parts)
        {
            ends[part]++;
        }

        int start = 0;
        for (int part = 0; part < ends.Length; part++)
        {
            (ends[part], start) = (start, start + ends[part]);
        }

        Block<int> there = _one ? default : _account.Rent<int>(parts.Length, zeroed: false);
        try
        {
            _byPart = _account.Rent<int>(parts.Length, zeroed: false);
        }
        catch (Paging.NoRoomException)
        {
            _account.Return(there);
            throw;
        }

        for (int number = 0; number < parts.Length; number++)
        {
            _byPart[ends[parts[number]]++] = number;
        }

        (_ends, _there) = (ends, there);
    }

    internal override void CountShares(bool isOne) => _share = isOne ? null : new PairSet<int>(_account);

    internal override void MergeShare(AggregateSlot other, ReadOnlySpan<int> map, HashShare share)
    {
        BytesDistinctSlot source = (BytesDistinctSlot)other;
        if (source._byPart.IsDefault)
        {
            return;
        }

        (int from, int to) = LaidPairs<int>.PartsOf(share);
        ReadOnlySpan<int> entries = source._byPart.AsSpan()[(from == 0 ? 0 : source._ends[from - 1])..source._ends[to - 1]];
        Span<int> known = stackalloc int[Chunk];
        for (; !entries.IsEmpty; entries = entries[Math.Min(Chunk, entries.Length)..])
        {
            ReadOnlySpan<int> some = entries[..Math.Min(Chunk, entries.Length)];
            _values.GetOrAddMany(source._values, some, known);
            for (int i = 0; !_one && i < some.Length; i++)
            {
                source._there[some[i]] = known[i];
            }
        }

        Span<PairEntry<int>> pairs = stackalloc PairEntry<int>[Chunk];
        for (int part = from; !_one && part < to; part++)
        {
            LaidPairs<int>.Walk walk = source._pairs.Laid!.Of(part);
            while (walk.Next(out ReadOnlySpan<PairEntry<int>> run))
            {
                for (; !run.IsEmpty; run = run[Math.Min(Chunk, run.Length)..])
                {
                    int count = Math.Min(Chunk, run.Length);
                    for (int i = 0; i < count; i++)
                    {
                        pairs[i] = new PairEntry<int> { Value = source._there[run[i].Value], Group = map[run[i].Group] };
                    }

                    _share!.Add(pairs[..count]);
                }
            }
        }
    }

    internal override void DropShare()
    {
        _share?.Clear();
        _values.Clear();
    }

    internal override void BeginShare(HashShare share) => _pairs.Order(share);

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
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
                AddPairs(group, numbers[..count]);
                continue;
            }

            // The rows' groups in place of the rows, read already.
            for (int i = 0; i < count; i++)
            {
                gathered[i] = groups[gathered[i]];
            }

            _pairs.AddMany(gathered[..count], numbers[..count], _counts, Parts());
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

            _pairs.AddMany(of[..count], numbers[..count], _counts, Parts());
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
        int number = numbers[code] = _values.GetOrAdd(dictionary[code], out _);
        _codesLeft--;
        return number;
    }

    /// <summary>Counts value <paramref name="number"/> at <paramref name="group"/> when the pair is new; nothing for a slot of one group, whose values are its count.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Take(int group, int number)
    {
        if (_one)
        {
            return;
        }

        if (_share is not null || IsLaid)
        {
            AddPairs(group, new ReadOnlySpan<int>(in number));
        }
        else if (_pairs.Add(group, number))
        {
            _counts[group]++;
        }
    }

    /// <summary>Counts the values <paramref name="numbers"/> at <paramref name="group"/>, those that are new to it.</summary>
    private void AddPairs(int group, ReadOnlySpan<int> numbers)
    {
        if (_share is { } share)
        {
            share.Add(group, numbers);
            return;
        }

        if (!IsLaid)
        {
            _pairs.AddMany(group, numbers, _counts);
            return;
        }

        Span<int> of = stackalloc int[Chunk];
        of[..numbers.Length].Fill(group);
        _pairs.AddMany(of[..numbers.Length], numbers, _counts, Parts());
    }

    /// <summary>Adds <paramref name="value"/> to <paramref name="group"/>.</summary>
    private void Add(int group, ReadOnlySpan<byte> value) => Take(group, _values.GetOrAdd(value, out _));

    internal override bool Grows => !_counted;

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        // The values the groups hold already are not new to them: made again after it was refused room, a merge counts none twice.
        BytesDistinctSlot source = (BytesDistinctSlot)other;
        if (source._counted)
        {
            for (int i = 0; i < from.Length; i++)
            {
                _counts[into[i]] += source._counts[from[i]];
            }

            return;
        }

        if (_counted)
        {
            // Of the groups alone: their values are counted a share at a time, by others.
            return;
        }

        ByteKeyTable values = source._values;
        if (_one)
        {
            // Every value of the source is of its one group, whichever way it holds them.
            Span<int> entries = stackalloc int[Chunk];
            Span<int> known = stackalloc int[Chunk];
            for (int start = 0; !from.IsEmpty && start < values.Count; start += Chunk)
            {
                int count = Math.Min(Chunk, values.Count - start);
                for (int i = 0; i < count; i++)
                {
                    entries[i] = start + i;
                }

                _values.GetOrAddMany(values, entries[..count], known);
            }

            return;
        }

        ScratchBlock<int> given = default;
        try
        {
            // The number each of the source's values has here, asked for once.
            Scratch.Grow(ref given, values.Count);
            Span<int> numbers = given.AsSpan(0, values.Count);
            numbers.Fill(-1);
            DistinctPairs<int> pairs = source._pairs;
            if (from.Length == source._groups && Numbers.AreUpto(from))
            {
                // Every group: the pairs as they lie, no chain to follow.
                DistinctPairs<int>.Walk all = pairs.All();
                while (all.Next(out int group, out int number))
                {
                    Take(into[group], NumberOf(values, numbers, number));
                }

                return;
            }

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

    internal override long Result(int group) => _counts[group] + (_one && !_counted ? _values.Count : 0);

    internal override bool SpillsStates => true;

    internal override bool CountsPairs => !_counted;

    /// <summary>The bytes of a group's values, at the mean of all.</summary>
    internal override long PairBytes(int group) => _values.Count == 0 ? 0 : Result(group) * (_values.Footprint / _values.Count);

    internal override long ValuesOf(int group) => Result(group);

    /// <summary>Each group's values, their number first; or its count, once that is all there is.</summary>
    internal override void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        foreach (int group in groups)
        {
            if (_counted)
            {
                buffer.Write(_counts[group]);
                continue;
            }

            long at = 0;
            WriteSome(group, buffer, HashShare.All, int.MaxValue, ref at);
        }
    }

    internal override void WriteSome(int group, SpillBuffer buffer, HashShare share, int most, ref long cursor)
    {
        int head = buffer.Length;
        buffer.Write(0);
        int written = 0;
        Span<int> numbers = stackalloc int[Chunk];
        while (cursor >= 0 && buffer.Length - head < most)
        {
            int count = 0;
            if (_one)
            {
                for (; count < numbers.Length && cursor < _values.Count; cursor++)
                {
                    numbers[count++] = (int)cursor;
                }

                cursor = cursor < _values.Count ? cursor : -1;
            }
            else
            {
                count = _pairs.CopyShare(group, HashShare.All, ref cursor, numbers);
            }

            // Pairs laid come with the share they are of (BeginShare).
            bool isWhole = share.Bits == 0 || (!_one && IsLaid);
            foreach (int number in numbers[..count])
            {
                if (isWhole || share.Holds(_values.SeedHashOf(number)))
                {
                    buffer.WriteBytes(_values.KeyOf(number));
                    written++;
                }
            }
        }

        buffer.Patch(head, written);
    }

    internal override void ReadStates(ref SpillReader reader, int count)
    {
        EnsureGroups(count);
        for (int group = 0; group < count; group++)
        {
            if (_counted)
            {
                _counts[group] = reader.Read<long>();
                continue;
            }

            for (int left = reader.Read<int>(); left > 0; left--)
            {
                Add(group, reader.Bytes());
            }
        }
    }

    internal override void PassDone(bool last)
    {
        if (_counted)
        {
            return;
        }

        _codesOf = default;
        if (_one)
        {
            _counts[0] += _values.Count;
        }

        _share?.CountInto(_counts);
        if (last)
        {
            _counted = true;
            _share?.Release();
            _share = null;
            _values.Release();
            _pairs.Release();
            return;
        }

        _values.Clear();
        _pairs.Clear();
        _pairs.EnsureGroups(_groups);
    }

    /// <summary>The table of values, the pairs, and the counts.</summary>
    internal override long Footprint =>
        _values.Footprint + (_one ? 0 : _pairs.Footprint) + (_share?.Footprint ?? 0) + _parts.Length + ((long)_counts.Length * sizeof(long))
        + ((long)(_codes.Length + _byPart.Length + _there.Length) * sizeof(int));

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        if (!_one && !_counted)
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
        else if (!_one && !_counted && !IsLaid && _values.Count > (2L * _pairs.Count) + LeastForgotten)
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

            _pairs.Renumber(numbers);
            _values.Retain(kept[..count]);
            _codesOf = default;
        }
        finally
        {
            Scratch.Return(ref given);
        }
    }
}
