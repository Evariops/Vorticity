using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Paging;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>Row ranges of one batch that each belong to a single group, for the aggregates to fold a range at a time.</summary>
internal sealed class GroupRanges
{
    // Made at the first range: a key that is not in runs never adds one, and every partition made three
    // arrays for them all the same. The starts, the ends and the groups lie in one block, a third each, as
    // many places as the capacity.
    private Block<int> _ranges;
    private int _capacity;

    internal int Count { get; private set; }

    /// <summary>The ranges' first rows, ascending: a range starts where the one before it ends, or past it.</summary>
    internal ReadOnlySpan<int> Starts => _ranges.AsSpan(0, Count);

    /// <summary>The rows past the ranges.</summary>
    internal ReadOnlySpan<int> Ends => _ranges.AsSpan(_capacity, Count);

    /// <summary>The ranges' groups.</summary>
    internal ReadOnlySpan<int> Groups => _ranges.AsSpan(2 * _capacity, Count);

    internal int StartAt(int index) => _ranges[index];

    internal int EndAt(int index) => _ranges[_capacity + index];

    internal int GroupAt(int index) => _ranges[(2 * _capacity) + index];

    internal void Clear() => Count = 0;

    /// <summary>Writes the group of each row of the ranges in <paramref name="rows"/>.</summary>
    internal void Spread(Span<int> rows)
    {
        for (int range = 0; range < Count; range++)
        {
            rows[StartAt(range)..EndAt(range)].Fill(GroupAt(range));
        }
    }

    internal void Add(int start, int end, int group)
    {
        int capacity = _capacity;
        int count = Count;
        if (count > 0 && _ranges[(2 * capacity) + count - 1] == group && _ranges[capacity + count - 1] == start)
        {
            _ranges[capacity + count - 1] = end;
            return;
        }

        if (count == capacity)
        {
            Grow();
            capacity = _capacity;
        }

        _ranges[count] = start;
        _ranges[capacity + count] = end;
        _ranges[(2 * capacity) + count] = group;
        Count = count + 1;
    }

    /// <summary>
    /// Gives the block back to the pool, its partition done with it, for the next query's ranges: grown by doubling at
    /// every query, a batch of many runs made the arrays anew, 7 % of what the services under 5xx allocated
    /// (2026-11-08).
    /// </summary>
    internal void Release()
    {
        Buffers.Blocks.Return(_ranges);
        _ranges = default;
        _capacity = 0;
        Count = 0;
    }

    /// <summary>The block twice as long at least, from the pool, each third's ranges copied and the old one given back.</summary>
    private void Grow()
    {
        int length = Scratch.Capacity(Math.Max(16, Count + 1), _capacity);
        Block<int> grown = Blocks.Rent<int>(3 * length);
        for (int third = 0; third < 3; third++)
        {
            _ranges.AsSpan(third * _capacity, Count).CopyTo(grown.AsSpan(third * length, Count));
        }

        Blocks.Return(_ranges);
        _ranges = grown;
        _capacity = length;
    }
}

/// <summary>
/// The groups of one partition of a grouped scan: the distinct keys numbered in the order they are
/// first seen, and how each batch's rows map to them.
/// </summary>
internal abstract class GroupKeys
{
    /// <summary>The longest array a table of groups doubles from: twice as long, an int no longer counts it.</summary>
    private const int MostDoubled = 1 << 30;

    // The key blocks grouped by their runs, by their dictionary's codes, and row by row.
    private long _rangeBlocks;
    private long _dictionaryBlocks;
    private long _hashedBlocks;
    private ScratchBlock<int> _codeGroups;
    private CanonicalOrigin _codeOrigin;

    internal int Count { get; private protected set; }

    /// <summary>
    /// The length an array of a table of groups, or of a distinct count's pairs, doubles to. Groups and
    /// pairs are numbered by 32-bit integers, and their
    /// tables double: an open table, twice its entries long, holds 2^29 of them at most, a list 2^30.
    /// Past that, the query fails with a typed exception that says so, never an overflow.
    /// </summary>
    /// <exception cref="VortexUnsupportedException">The array cannot double.</exception>
    internal static int Doubled(int length) => length < MostDoubled ? length * 2 : throw TooMany();

    private static VortexUnsupportedException TooMany() => new VortexUnsupportedException(
        "group by of more than 2^29 groups",
        ComponentKind.Feature,
        "A group by numbers its groups, and a distinct count its pairs, by 32-bit integers, and its tables double: an open table holds "
        + "536,870,912 of them at most, a list 1,073,741,824. Group by fewer keys at once, or filter the rows first.");

    /// <summary>Whether every key block was dictionary-encoded, which makes the key source ordered.</summary>
    internal bool OnlyDictionaries => _dictionaryBlocks > 0 && _rangeBlocks == 0 && _hashedBlocks == 0;

    /// <summary>The key blocks the index grouped, by how: by their runs, constant or run-end; by their dictionary's codes; row by row.</summary>
    internal (long ByRange, long ByCode, long Hashed) Blocks => (_rangeBlocks, _dictionaryBlocks, _hashedBlocks);

    /// <summary>
    /// Maps the selected rows of a batch to groups, creating the groups of keys not seen before: as
    /// ranges of one group each when the key's form yields them, a group per row otherwise.
    /// </summary>
    /// <returns>True when <paramref name="ranges"/> holds the answer, false when <paramref name="rowGroups"/> does.</returns>
    internal abstract bool Assign(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups, GroupRanges ranges);

    /// <summary>
    /// Creates the groups <see cref="Assign"/> would of the selected rows of a batch, in the same order, for a question that
    /// asks the group of no row: a block of codes is read no further than its dictionary's last entry with no group yet, and
    /// not at all once every entry has one. False, nothing created, for a block of another form.
    /// </summary>
    internal virtual bool TryMeet(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection) => false;

    /// <summary>
    /// The next selected row of a block of codes whose code has no group yet, or, with <paramref name="nulls"/>, whose value
    /// is null; -1 past the last.
    /// </summary>
    /// <param name="codes">The code of each row; a null row's says nothing.</param>
    /// <param name="codeGroups">The group of each code, -1 for none yet.</param>
    /// <param name="present">The rows' validity, empty when none is null.</param>
    /// <param name="nulls">Whether the null has no group yet.</param>
    /// <param name="selection">The rows selected, empty for all.</param>
    /// <param name="start">The first row to read.</param>
    /// <param name="rows">The rows of the block.</param>
    private protected static int NextUnmet(
        ReadOnlySpan<uint> codes, ReadOnlySpan<int> codeGroups, ReadOnlySpan<ulong> present, bool nulls, ReadOnlySpan<ulong> selection, int start, int rows)
    {
        if (present.IsEmpty && selection.IsEmpty)
        {
            for (int row = start; row < rows; row++)
            {
                if (codeGroups[(int)codes[row]] < 0)
                {
                    return row;
                }
            }

            return -1;
        }

        RowCursor cursor = new RowCursor(selection, start, rows);
        while (cursor.Next(out int row))
        {
            if (StorageValues.IsValid(present, row) ? codeGroups[(int)codes[row]] < 0 : nulls)
            {
                return row;
            }
        }

        return -1;
    }

    /// <summary>An empty index of the same kind, for another partition.</summary>
    internal abstract GroupKeys Fresh();

    /// <summary>The bytes the index holds, its tables and its keys at their capacity.</summary>
    internal abstract long Footprint { get; }

    /// <summary>Adds this partition's keys to <paramref name="target"/>; group <c>g</c> here is <c>map[g]</c> there.</summary>
    internal void MergeInto(GroupKeys target, Span<int> map) => MergeInto(target, Numbers.Upto(Count), map);

    /// <summary>
    /// Adds the keys of <paramref name="groups"/> to <paramref name="target"/>; group
    /// <c>groups[i]</c> here is <c>map[i]</c> there: the part of a partition a task of a parallel
    /// merge takes.
    /// </summary>
    internal abstract void MergeInto(GroupKeys target, ReadOnlySpan<int> groups, Span<int> map);

    /// <summary>
    /// The span of values the index numbers its groups by, its least value and its width; null when it
    /// hashes them. Partitions that number one span by value merge by value.
    /// </summary>
    internal virtual (long Least, ulong Span)? ValueSpan => null;

    /// <summary>
    /// For an index that numbers its groups by value, before a row is assigned: each value of the span a
    /// group from the start, its number, when the span's groups at <paramref name="groupBytes"/> of
    /// states each fit the private cache (<see cref="FixedKeys{TValue}.NumberWhole"/>); false otherwise.
    /// </summary>
    internal virtual bool NumberWhole(long groupBytes) => false;

    /// <summary>
    /// For an index that numbers its groups by value as they come, between two batches: numbers its span
    /// whole from then on, as <see cref="NumberWhole"/> does from the start. Each group's new number is in
    /// <paramref name="numbers"/>, a block of the pool the caller gives back once it moved the groups'
    /// states. False, nothing changed, for any other index.
    /// </summary>
    internal virtual bool TryNumberDense(GroupRecords? records, out Block<int> numbers)
    {
        numbers = default;
        return false;
    }

    /// <summary>
    /// The groups an index that numbered its span whole keeps once the rows are folded, the values no
    /// row met left out: the first <paramref name="count"/> of a block of the pool, which the caller
    /// gives back (<see cref="Blocks.Return{T}(Block{T})"/>); the default when it keeps them all. It
    /// numbers values as they first come from then on.
    /// </summary>
    internal virtual Block<int> Met(out int count)
    {
        count = 0;
        return default;
    }

    /// <summary>The groups some row met: <see cref="Count"/>, less the values of a span numbered whole that none did yet.</summary>
    internal virtual int MetGroups => Count;

    /// <summary>Gives the index's arrays back to its account, if it has one: a sub-table split, whose groups another holds. The index is empty after.</summary>
    internal virtual void Release()
    {
    }

    /// <summary>
    /// The bytes a key takes beside its group's record in an entry of a part's batch, a power of two; 0
    /// for a key that does not travel in batches, whose
    /// query keeps a table on each lane and merges them at the end.
    /// </summary>
    internal virtual int EntryBytes => 0;

    /// <summary>
    /// Whether the keys go to a lane's spill and come back (<see cref="WriteKeys"/>, <see cref="ReadKeys"/>):
    /// every index a lane folds rows into; not one that appends, nor the parts of a merge read as one.
    /// </summary>
    internal virtual bool Spills => false;

    /// <summary>
    /// The hash of the key of each of <paramref name="groups"/> under <see cref="MergeHash.Seed"/>, 0 for the null group: what
    /// a key of several columns takes its sections from, its columns' combined. Asked a few groups at a time, into a span of
    /// the stack: a table lets its keys go, or goes to the scratch, when no memory is left for as many hashes as it has groups.
    /// </summary>
    internal virtual void Hashes(ReadOnlySpan<int> groups, Span<ulong> hashes) => throw NotSpilled();

    /// <summary>The groups whose packets a caller of <see cref="PacketsOf"/> has room for on its stack.</summary>
    internal const int HashedAtOnce = 256;

    /// <summary>Makes the index hold <paramref name="groups"/> groups before it grows again, if there is room to spare for that now.</summary>
    internal virtual void TryReserve(int groups)
    {
    }

    /// <summary>
    /// The packet of <paramref name="into"/> each of <paramref name="groups"/> falls in, as many as <see cref="HashedAtOnce"/>:
    /// by its key's hash, or by its value where the packets are runs of values (<see cref="ValueRuns"/>).
    /// </summary>
    internal virtual void PacketsOf(ReadOnlySpan<int> groups, Packets into, Span<int> packets)
    {
        Span<ulong> hashes = stackalloc ulong[HashedAtOnce];
        Hashes(groups, hashes);
        for (int i = 0; i < groups.Length; i++)
        {
            packets[i] = into.PacketOf(hashes[i]);
        }
    }

    /// <summary>
    /// The groups of a span numbered whole that lie in run <paramref name="packet"/> of <paramref name="runs"/>, those some row
    /// met, into <paramref name="groups"/>; -1 for keys that number their groups as they come, which are to be listed.
    /// </summary>
    internal virtual int MetIn(ValueRuns runs, int packet, ref ScratchBlock<int> groups) => -1;

    /// <summary>
    /// The column of a composite key that has the most values, when it has <paramref name="least"/> at least: packets cut by it
    /// hold each of its values once among them all. -1 for none, or a key of one column.
    /// </summary>
    internal virtual int WidestPart(int least) => -1;

    /// <summary>The groups are to be merged packet by packet, each of the values of column <paramref name="part"/> in one of them alone (<see cref="WidestPart"/>).</summary>
    /// <exception cref="Paging.NoRoomException">There is no room for what tells the numbers its values have there: nothing changed.</exception>
    internal virtual void CutBy(int part)
    {
    }

    /// <summary>An empty index for run <paramref name="packet"/> of <paramref name="runs"/>, which numbers its values by value.</summary>
    internal virtual GroupKeys ForRun(ValueRuns runs, int packet, TableArrays? account) => ForSpill(account);

    /// <summary>
    /// Writes the keys of <paramref name="groups"/>, in order: what <see cref="ReadKeys"/> reads back. Each group once at most:
    /// an index of one column writes its null group's place once, and a second null would be read as the next key (the engine
    /// places each group of a section once; a packed key's parts write their distinct values).
    /// </summary>
    internal virtual void WriteKeys(ReadOnlySpan<int> groups, SpillBuffer buffer) => throw NotSpilled();

    /// <summary>Reads as many keys as <paramref name="groups"/> holds, written by <see cref="WriteKeys"/>, each one's group here into it, added when new.</summary>
    internal virtual void ReadKeys(ref SpillReader reader, Span<int> groups) => throw NotSpilled();

    /// <summary>
    /// The run of <paramref name="into"/> the key of each row of node <paramref name="node"/> is in, a null's the last, into
    /// <paramref name="runs"/>: of a key whose <see cref="ValueSpan"/> it cuts.
    /// </summary>
    internal virtual void RunsOf(CanonicalArena arena, int node, ValueRuns into, Span<ushort> runs) => throw new NotSupportedException("These keys are in no runs of values.");

    /// <summary>An empty index a part of a spill is read back into: hashed, never by value, its arrays from <paramref name="account"/>.</summary>
    internal virtual GroupKeys ForSpill(TableArrays? account) => Fresh();

    private static NotSupportedException NotSpilled() => new NotSupportedException("These keys do not go to a spill.");

    /// <summary>
    /// Group <paramref name="a"/> here and group <paramref name="b"/> of <paramref name="other"/>, an
    /// index of the same kind and the same merge, by component <paramref name="component"/> of their
    /// keys, as <see cref="CompareKeys(int, int, int)"/> orders them: what orders the parts of a
    /// parallel merge read as one.
    /// </summary>
    /// <exception cref="NotSupportedException">The keys are not ordered here (<see cref="Orders"/>).</exception>
    internal virtual int CompareKeys(GroupKeys other, int a, int b, int component) =>
        throw new NotSupportedException("These keys are ordered by the column of their values.");

    /// <summary>Reads component <paramref name="component"/> of a group's key as <typeparamref name="T"/>.</summary>
    internal abstract Func<int, T> Reader<T>(int component);

    /// <summary>
    /// Appends component <paramref name="component"/> of the keys of <paramref name="groups"/>, in
    /// order, to a store of the key column's own type: the values as the index holds them, a null
    /// group as a null.
    /// </summary>
    internal abstract void Append(int component, ColumnStore store, ReadOnlySpan<int> groups);

    /// <summary>
    /// Keeps the keys of <paramref name="groups"/> alone, group <c>groups[i]</c> becoming group
    /// <c>i</c>, the index keeping its size: a top's best groups, or none, a lane's table emptied under its
    /// budget or the core's cache once flushed. <paramref name="groups"/> ascend.
    /// </summary>
    internal abstract void Keep(ReadOnlySpan<int> groups);

    /// <summary>
    /// <see cref="Keep"/> for a stream, the groups it has not closed, whose next batch brings about as many
    /// groups as the one it closed: an index makes room for them now, beside the kept ones, rather than
    /// grow in the middle of that batch.
    /// </summary>
    internal virtual void Carry(ReadOnlySpan<int> groups) => Keep(groups);

    /// <summary>
    /// The rows of <paramref name="selection"/> whose key does not lie past the key of group
    /// <paramref name="frontier"/> in an order on it, into <paramref name="narrowed"/>, or false when
    /// these keys do not tell: the rows a top that holds its best groups need not group. A null lies
    /// past every value, and the frontier's own key is kept.
    /// </summary>
    internal virtual bool Narrow(
        CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, int frontier, bool descending, Span<ulong> narrowed) => false;

    /// <summary>The key of <paramref name="group"/> as a filter compares it: of one column of integers; null for any other, and for the null's group.</summary>
    internal virtual FilterLiteral? LiteralOf(int group) => null;

    /// <summary>
    /// Whether the groups are numbered by the key's value, in a table the statistics bound: such a key
    /// takes the core from what its zones say, before the pass, and a hashed one from what its first
    /// rows show.
    /// </summary>
    internal virtual bool NumberedByValue => false;

    /// <summary>
    /// Whether the keys of groups <paramref name="from"/> to <paramref name="to"/>, as they were met, rise:
    /// a key in the order of the rows, whose every batch is new groups that the core would take no better.
    /// False where the keys cannot tell.
    /// </summary>
    internal virtual bool Ascending(int from, int to) => false;

    /// <summary>
    /// Whether group <paramref name="group"/>'s key, an integer, lies below <paramref name="bound"/>:
    /// the groups a floor the zones give proves final. False for the null group, and for keys these
    /// do not read as integers.
    /// </summary>
    internal virtual bool Below(int group, long bound) => false;

    /// <summary>Sorts <paramref name="groups"/>, the null group not among them, by their keys, compared as <see cref="CompareKeys(GroupKeys, int, int, int)"/> compares them.</summary>
    internal virtual void SortByKey(Span<int> groups) => groups.Sort(new KeyComparer(this));

    /// <summary>Groups of one index by their keys, a call to the index a comparison.</summary>
    private sealed class KeyComparer(GroupKeys keys) : IComparer<int>
    {
        public int Compare(int x, int y) => keys.CompareKeys(keys, x, y, 0);
    }

    /// <summary>The group of the null key, or -1 when there is none: of a key of one column.</summary>
    internal virtual int NullNumber => -1;

    /// <summary>Whether component <paramref name="component"/> of group <paramref name="group"/>'s key is null.</summary>
    internal virtual bool IsNullKey(int group, int component) => group == NullNumber;

    /// <summary>
    /// Whether <see cref="CompareKeys(int, int, int)"/> orders the groups by component
    /// <paramref name="component"/> of their keys as the column of those keys would, so that an order
    /// breaks its ties without the keys built: an integer's, a decimal's, a text's, a boolean's, a
    /// composite's part of one of those; not a float's, whose NaN and zeros the column orders apart
    /// from their values' comparison.
    /// </summary>
    internal virtual bool Orders(int component) => false;

    /// <summary>Two groups by component <paramref name="component"/> of their keys, ascending, the null group last.</summary>
    /// <exception cref="NotSupportedException">The keys are not ordered here (<see cref="Orders"/>).</exception>
    internal virtual int CompareKeys(int a, int b, int component) =>
        throw new NotSupportedException("These keys are ordered by the column of their values.");

    /// <summary>
    /// Writes into <paramref name="into"/>, for each group of <paramref name="groups"/>, a key of 64 bits whose unsigned order
    /// is <see cref="CompareKeys(int, int, int)"/>'s for component <paramref name="component"/>, the nulls last; false
    /// when the keys give none, <paramref name="into"/> then holding nothing to read, written in part or not at all: a sort by
    /// them then compares.
    /// </summary>
    /// <param name="groups">The groups.</param>
    /// <param name="component">The component of their keys.</param>
    /// <param name="into">A key a group.</param>
    /// <param name="nulls">
    /// Whether one of the groups is null of the component, its key any: values of 64 bits leave none past them, and the
    /// caller puts the nulls (<see cref="IsNullKey"/>) after the values.
    /// </param>
    internal virtual bool TryOrderKeys(ReadOnlySpan<int> groups, int component, Span<ulong> into, out bool nulls)
    {
        nulls = false;
        return false;
    }

    /// <summary>
    /// Whether component <paramref name="component"/> of the keys is a text or bytes that <see cref="TextOf"/> reads, or a value
    /// it writes as bytes, which <see cref="CompareKeys(int, int, int)"/> orders bytewise.
    /// </summary>
    internal virtual bool Texts(int component) => false;

    /// <summary>The bytes of component <paramref name="component"/> of <paramref name="group"/>'s key, not a null, in <paramref name="buffer"/> when they lie in no memory of their own.</summary>
    /// <exception cref="NotSupportedException">The component is no text read here (<see cref="Texts"/>).</exception>
    internal virtual ReadOnlySpan<byte> TextOf(int group, int component, Span<byte> buffer) =>
        throw new NotSupportedException("These keys hold no text of this component.");

    /// <summary>Forgets the groups the codes of the last dictionary were given: they were numbered again.</summary>
    private protected void Renumbered() => _codeOrigin = default;

    private protected void Saw(ColumnEncoding encoding)
    {
        switch (encoding)
        {
            case ColumnEncoding.Dictionary:
                _dictionaryBlocks++;
                break;
            case ColumnEncoding.Constant or ColumnEncoding.RunEnd:
                _rangeBlocks++;
                break;
            default:
                _hashedBlocks++;
                break;
        }
    }

    private protected void MergeSeen(GroupKeys target)
    {
        target._rangeBlocks += _rangeBlocks;
        target._dictionaryBlocks += _dictionaryBlocks;
        target._hashedBlocks += _hashedBlocks;
    }

    /// <summary>
    /// The group of each code of a dictionary whose values are node <paramref name="values"/>, -1 for
    /// a code not met yet: the table of the batch before when both view the same retained values,
    /// since a key keeps its group, and a cleared one otherwise.
    /// </summary>
    /// <param name="arena">The batch's arena.</param>
    /// <param name="values">The dictionary's values node.</param>
    /// <param name="entries">How many values the dictionary has.</param>
    private protected Span<int> CodeGroups(CanonicalArena arena, int values, int entries)
    {
        CanonicalOrigin origin = arena.OriginOf(values);
        if (!origin.IsKnown || origin != _codeOrigin)
        {
            Scratch.Grow(ref _codeGroups, entries);
            _codeGroups.AsSpan(0, entries).Fill(-1);
            _codeOrigin = origin;
        }

        return _codeGroups.AsSpan(0, entries);
    }

    /// <summary>
    /// The table of <see cref="CodeGroups"/> back to the pool, for a release of the keys' arrays: kept by the
    /// keys, a query that grouped a dictionary's codes took one new, with every lane.
    /// </summary>
    private protected void ReleaseCodes()
    {
        Scratch.Return(ref _codeGroups);
        _codeOrigin = default;
    }
}

/// <summary>The smallest and the largest value of an integer key, as the file statistics hold them exactly.</summary>
internal readonly record struct KeyBounds(long Min, long Max);

/// <summary>
/// The hash a parallel merge cuts the keys by: a mix of 64 bits under <see cref="Seed"/>, the same in
/// every partition, apart from each table's own hash, which a table may draw again alone: a key
/// hashed by its table could fall in two parts. The default hash of an integer is its value, whose
/// high bits cut nothing.
/// </summary>
internal static class MergeHash
{
    /// <summary>
    /// The seed, drawn once a process: a text key is hashed once, by its
    /// table under this seed, and the merge cuts by that hash while the table has no seed of its own;
    /// two runs of a query cut their groups alike.
    /// </summary>
    internal static readonly ulong Seed = ((ulong)Random.Shared.NextInt64() << 1) | 1;

    /// <summary>A key's hash under <see cref="Seed"/>, the one its packet is told by: a mix of one word, or of two for a wider key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong OfKey<TKey>(TKey key)
        where TKey : unmanaged
    {
        (ulong low, ulong high) = KeyWords.Of(key);
        return Unsafe.SizeOf<TKey>() <= sizeof(ulong) ? Of(low, Seed) : Of(low, high, Seed);
    }

    /// <summary>
    /// A key of one word: one round of the mix, a bijection whose every input bit reaches every bit
    /// of the hash, where the key of two words takes two.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of(ulong word, ulong seed) => Mix(word ^ seed);

    /// <summary>A key of two words, every bit of each reaching every bit of the hash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of(ulong low, ulong high, ulong seed) => Mix(Mix(low ^ seed) ^ high);

    /// <summary>A key of bytes: XXH3 of 64 bits under <paramref name="seed"/>, the same bits as <see cref="System.IO.Hashing.XxHash3"/>.</summary>
    /// <remarks>
    /// Up to 16 bytes, XXH3's own short paths, inlined here: the library's dispatch and its two calls
    /// took a fifth of a group by of short names. Longer keys go to
    /// the library.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Of(ReadOnlySpan<byte> bytes, ulong seed) =>
        bytes.Length <= 16 ? Short(bytes, seed) : System.IO.Hashing.XxHash3.HashToUInt64(bytes, unchecked((long)seed));

    // XXH3's default secret, the words its paths of 16 bytes and less read, folded two by two: its
    // first two of 32 bits, then its words of 64 bits from byte 8, 24, 40 and 56.
    private const uint OneToThree = 0x396CFEB8U ^ 0xBE4BA423U;
    private const ulong FourToEight = 0x1CAD21F7_2C81017CUL ^ 0xDB979083_E96DD4DEUL;
    private const ulong NineToSixteenLow = 0x1F67B3B7_A4A44072UL ^ 0x78E5C0CC_4EE679CBUL;
    private const ulong NineToSixteenHigh = 0x2172FFCC_7DD05A82UL ^ 0x8E2443F7_744608B8UL;
    private const ulong Empty = 0x4C263A81_E69035E0UL ^ 0xCB00C391_BB52283CUL;

    /// <summary>XXH3 of at most 16 bytes, as its reference writes it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Short(ReadOnlySpan<byte> bytes, ulong seed)
    {
        int length = bytes.Length;
        ref byte first = ref MemoryMarshal.GetReference(bytes);
        if (length > 8)
        {
            ulong low = Unsafe.ReadUnaligned<ulong>(ref first) ^ (NineToSixteenLow + seed);
            ulong high = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref first, length - 8)) ^ (NineToSixteenHigh - seed);
            ulong upper = Math.BigMul(low, high, out ulong lower);
            ulong acc = (ulong)length + BinaryPrimitives.ReverseEndianness(low) + high + (upper ^ lower);
            acc ^= acc >> 37;
            acc *= 0x165667919E3779F9UL;
            return acc ^ (acc >> 32);
        }

        if (length >= 4)
        {
            ulong mixed = seed ^ ((ulong)BinaryPrimitives.ReverseEndianness((uint)seed) << 32);
            ulong word = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref first, length - 4))
                + ((ulong)Unsafe.ReadUnaligned<uint>(ref first) << 32);
            ulong h = word ^ (FourToEight - mixed);
            h ^= BitOperations.RotateLeft(h, 49) ^ BitOperations.RotateLeft(h, 24);
            h *= 0x9FB21C651E98DF25UL;
            h ^= (h >> 35) + (ulong)length;
            h *= 0x9FB21C651E98DF25UL;
            return h ^ (h >> 28);
        }

        if (length > 0)
        {
            uint combined = ((uint)first << 16) | ((uint)Unsafe.Add(ref first, length >> 1) << 24)
                | Unsafe.Add(ref first, length - 1) | ((uint)length << 8);
            return Avalanche(combined ^ (OneToThree + seed));
        }

        return Avalanche(seed ^ Empty);
    }

    /// <summary>XXH64's avalanche, which XXH3's shortest keys end with.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Avalanche(ulong h)
    {
        h ^= h >> 33;
        h *= 0xC2B2AE3D27D4EB4FUL;
        h ^= h >> 29;
        h *= 0x165667B19E3779F9UL;
        return h ^ (h >> 32);
    }

    /// <remarks>Inlined: the native compiler left it a call a group where a merge cuts its keys into parts.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Mix(ulong x)
    {
        x ^= x >> 33;
        x *= 0xFF51_AFD7_ED55_8CCDUL;
        x ^= x >> 33;
        x *= 0xC4CE_B9FE_1A85_EC53UL;
        return x ^ (x >> 33);
    }
}

/// <summary>
/// A key of one fixed-width column: a table of its own from the storage value to its group
/// (<see cref="KeyTable{TValue}"/>; for a key wider than a word past a few thousand groups,
/// <see cref="WideKeyTable{TValue}"/>, whose slots hold no key), and a group for null. An integer key the statistics bound to a
/// span of <see cref="DirectValues"/> values, or of up to <see cref="DirectPerRow"/> values a row of
/// the source, is numbered by its value less the least instead: a table
/// from the number to its group, in pages allocated as values meet them, so that no row is hashed and
/// the memory follows the pages the values touch.
/// </summary>
internal sealed class FixedKeys<TValue> : GroupKeys
    where TValue : unmanaged, IEquatable<TValue>, IComparable<TValue>
{
    /// <summary>The span of values a table of groups covers whatever the rows: 2^16, a quarter of a megabyte.</summary>
    internal const long DirectValues = 1 << 16;

    /// <summary>The keys the keys' first array holds, made at the first group.</summary>
    private const int FirstKeys = 16;

    /// <summary>The values a row of the source a table of groups may span past <see cref="DirectValues"/>: four, the budget of a numbering by value.</summary>
    internal const long DirectPerRow = 4;

    /// <summary>The values of a page of the table of groups, as a power of two: 4 096, 16 KiB.</summary>
    private const int PageBits = 12;

    private const int PageMask = (1 << PageBits) - 1;

    private readonly ColumnShape _shape;
    private readonly bool _sorted;
    private readonly KeyBounds? _bounds;

    // The index: a table whose slots hold their keys, and for a key wider than a word past CompactFrom
    // groups one whose slots hold a hash and a group (Condense), the other then left empty.
    private KeyTable<TValue> _index = new KeyTable<TValue>();
    private WideKeyTable<TValue> _wide = new WideKeyTable<TValue>();
    private bool _compact = CompactAlways;

    // The keys, by group: none until the first group, then from the account when there is one. Each of a
    // core's sub-tables made its first array of sixteen at once, outside any account: 3 885 arrays a query
    // of six keys over 4M rows at fourteen lanes, 4 MB on the small object heap.
    private Block<TValue> _keys;
    private int _null = -1;
    private ScratchBlock<TValue> _values;
    private ValuesCache<TValue> _entries;

    // The hashed path in two passes (AggregationPlan.ProbeAhead): each row's home slot, then the rows
    // the first pass left; what its reads ahead found, written so that they stay. Left at its default,
    // the slots read ahead once the table outgrew its lane's share of a cache (AggregationPlan.ReadAheadBytes):
    // its bytes, and its groups by a key and a slot each.
    private readonly int _probeAhead;
    private readonly long _aheadBytes;
    private readonly int _aheadFrom;
    private ScratchBlock<uint> _homes;
    private ScratchBlock<int> _left;
    private int _sink;

    // The group of each value by its number, the value less the statistics' smallest, in pages of
    // 2^PageBits numbers allocated as values meet them, -1 for a value not met yet, every page Unmet
    // until then; a value past the bounds, which exact statistics never leave, goes to the index alone.
    // A page lies in a slab of pages at its start (Page): the slab of each page, and where it starts. A slab is the bytes
    // of a block of numbers (Numbers reads them as such), rented its whole class long.
    private byte[][]? _pages;
    private int[]? _pageStarts;
    private readonly long _directMin;
    private readonly ulong _span;
    private readonly long _rows;

    // The slab the next pages come from, its pages handed out, the pages of the next slab, and the
    // numbers every slab holds.
    private byte[]? _slab;
    private int _slabUsed;
    private int _slabPages = 1;
    private long _slabsHeld;

    // Whether the last chunk of rows met mostly values for the first time: the next goes by the lookup alone (DirectTwoPasses).
    private bool _directNew;

    // Numbering the span whole (NumberWhole): the values of the span no row met yet, the group of each
    // value its number; -1 when the keys number values as they first come.
    private int _unmet = -1;

    // A span numbered whole with no table of groups (TryNumberDense): a bit a number, set once a row met its value, where a
    // value's number is its group; null before, and once the unmet values are dropped.
    private Block<ulong> _metBits;

    // The groups a lane's span numbered whole kept, in the order of their values, ahead of any other: the pages of
    // the table of groups they had none of are made from them, each at the first value looked up in it (Page).
    private int _ranked;

    // On a sorted column, whose values come ascending: whether the groups from _run to _runEnd, whose keys ascend, are in no
    // index, a greater value being a group none holds and any other found among them by bisection; and the groups apart from
    // them, in the index, but the null's: those of values that came out of order, a range's after a later one's.
    private bool _follows;
    private int _run;
    private int _runEnd;
    private int _apart;

    // The account the blocks are rented under.
    private readonly TableArrays _account;

    internal FixedKeys(
        ColumnShape shape, bool sorted, KeyBounds? bounds = null, int probeAhead = AggregationPlan.DefaultProbeAhead, long rows = -1,
        TableArrays? account = null, long aheadBytes = long.MaxValue)
    {
        _shape = shape;
        _sorted = sorted;
        _bounds = bounds;
        _probeAhead = probeAhead;
        _aheadBytes = aheadBytes;
        _aheadFrom = aheadBytes == long.MaxValue ? int.MaxValue : (int)Math.Clamp(aheadBytes / (Unsafe.SizeOf<TValue>() + sizeof(ulong)), 1, int.MaxValue);
        _rows = rows;
        _account = account ?? TableArrays.Uncounted;
        if (account is not null)
        {
            _index = new KeyTable<TValue>(account);
            if (Wide)
            {
                _wide = new WideKeyTable<TValue>(account);
            }
        }

        if (Integers && bounds is { } known && known.Max >= known.Min)
        {
            // The span counts both ends; a span of every long wraps to none.
            ulong span = (ulong)(known.Max - known.Min) + 1;
            if (span != 0 && (span <= DirectValues || (rows > 0 && span <= (ulong)(DirectPerRow * rows))))
            {
                _pages = new byte[(int)((span + PageMask) >> PageBits)][];
                _pages.AsSpan().Fill(Unmet);
                _pageStarts = new int[_pages.Length];
                _directMin = known.Min;
                _span = span;
            }
        }

        _follows = CanFollow;
    }

    /// <summary>Whether the values come ascending, a word each at most, numbered as they come: their groups need no index (<see cref="Follow"/>).</summary>
    private bool CanFollow => _sorted && !Wide && _pages is null;

    /// <summary>The value numbered <paramref name="number"/> in the span.</summary>
    private long ValueOf(ulong number) => _directMin + (long)number;

    /// <summary>
    /// The page of the table of groups every number reads until its own is allocated: no value met, -1
    /// throughout, and never written. A first pass reads it as any other, with no branch on the keys.
    /// </summary>
    private static readonly byte[] Unmet = NewUnmet();

    private static byte[] NewUnmet()
    {
        byte[] page = new byte[(1 << PageBits) * sizeof(int)];
        SlabNumbers(page).Fill(-1);
        return page;
    }

    /// <summary>The numbers of a slab, its bytes read as the groups they hold.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Span<int> SlabNumbers(byte[] slab) => MemoryMarshal.Cast<byte, int>(slab);

    /// <summary>A reference to number <paramref name="at"/> of a slab, unchecked: for a loop that reckons its bounds itself.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ref int NumberAt(byte[] slab, int at) => ref Unsafe.Add(ref Unsafe.As<byte, int>(ref MemoryMarshal.GetArrayDataReference(slab)), at);

    /// <summary>Whether the key is wider than a word, a decimal, a UUID or a short text's word: a constant once compiled.</summary>
    private static bool Wide
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Unsafe.SizeOf<TValue>() > sizeof(ulong);
    }

    /// <summary>
    /// The groups past which a key wider than a word leaves slots that hold it for slots of its hash and
    /// its group (<see cref="WideKeyTable{TValue}"/>): 4 096, a table of a few hundred kilobytes. Measured
    /// against slots that hold the key: a hundred short texts took ×1.10 the time in slots of a
    /// hash and a group, a second read every row; a million UUIDs took a quarter of the memory (38.5 MB
    /// against 139.7), ≈ ×0.91 the time at one lane and ×0.93 at fourteen once the first pass read slots
    /// and keys in two loops. The value itself is not swept.
    /// </summary>
    private const int CompactFrom = 1 << 12;

    /// <summary>Whether the groups are in the table of a hash and a group: a key wider than a word, past <see cref="CompactFrom"/> groups.</summary>
    private bool Compact
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Wide && _compact;
    }

    /// <summary>
    /// Whether the groups are in the table of a hash and a group from the first: a key wider than 16 bytes,
    /// a tuple of values (<see cref="TupleKeys"/>). In slots that held it, more than a line each, the core's
    /// sub-tables, a few thousand groups each, compared whole keys at every probe: 22 % of db-benchmark's
    /// q10's cycles at fourteen lanes, which took ×0.80 the time without them.
    /// </summary>
    private static bool CompactAlways
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Unsafe.SizeOf<TValue>() > 2 * sizeof(ulong);
    }

    /// <summary>The first pass of the index the groups are in (<see cref="KeyTable{TValue}.FindAtHome"/>).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int FindAtHome(ReadOnlySpan<TValue> keys, Span<int> groups, Span<uint> homes, int ahead, out bool missed, bool given = false) =>
        Compact ? _wide.FindAtHome(keys, groups, homes, ahead, given, _keys.AsSpan(0, Count), out missed) : _index.FindAtHome(keys, groups, homes, ahead, out missed);

    /// <summary>The group of <paramref name="value"/> in the index the groups are in, <paramref name="next"/> when it is new.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int GetOrAdd(TValue value, int next) => Compact ? _wide.GetOrAdd(value, next, _keys) : _index.GetOrAdd(value, next);

    /// <summary>
    /// The groups moved to slots of a hash and a group, past <see cref="CompactFrom"/>: every key placed
    /// again from the groups' keys, room made for as many again, the table that held them given back.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Condense()
    {
        _wide.Reserve(2 * Count);
        for (int g = 0; g < Count; g++)
        {
            if (g != _null)
            {
                _wide.GetOrAdd(_keys[g], g, _keys);
            }
        }

        _index.Release();
        _compact = true;
    }

    /// <summary>Whether the values are integers, which a table of groups can be indexed by.</summary>
    private static readonly bool Integers =
        typeof(TValue) == typeof(sbyte) || typeof(TValue) == typeof(short) || typeof(TValue) == typeof(int) || typeof(TValue) == typeof(long)
        || typeof(TValue) == typeof(byte) || typeof(TValue) == typeof(ushort) || typeof(TValue) == typeof(uint) || typeof(TValue) == typeof(ulong);

    /// <summary>
    /// Integers within a span of four times as many as there are groups placed at their value less the
    /// least, one key a group, and read back in order; any other keys copied beside the groups and
    /// sorted with them, by the values' own order: no call to an index a comparison.
    /// </summary>
    internal override void SortByKey(Span<int> groups)
    {
        if (Integers && typeof(TValue) != typeof(ulong) && TryPlace(groups))
        {
            return;
        }

        Block<TValue> keys = Buffers.Blocks.Rent<TValue>(groups.Length);
        try
        {
            Span<TValue> values = keys.AsSpan();
            for (int i = 0; i < groups.Length; i++)
            {
                values[i] = _keys[groups[i]];
            }

            values.Sort(groups);
        }
        finally
        {
            Buffers.Blocks.Return(keys);
        }
    }

    /// <summary>The groups placed by their key less the least, when the keys' span is narrow enough to pay; false otherwise.</summary>
    private bool TryPlace(Span<int> groups)
    {
        long least = long.MaxValue;
        long most = long.MinValue;
        foreach (int group in groups)
        {
            long key = AsLong(_keys[group]);
            least = Math.Min(least, key);
            most = Math.Max(most, key);
        }

        if ((ulong)(most - least) >= 4UL * (ulong)groups.Length)
        {
            return false;
        }

        int span = (int)(most - least) + 1;
        Block<int> places = Buffers.Blocks.Rent<int>(span);
        try
        {
            Span<int> at = places.AsSpan();
            at.Fill(-1);
            foreach (int group in groups)
            {
                at[(int)(AsLong(_keys[group]) - least)] = group;
            }

            int next = 0;
            foreach (int group in at)
            {
                if (group >= 0)
                {
                    groups[next++] = group;
                }
            }
        }
        finally
        {
            Buffers.Blocks.Return(places);
        }

        return true;
    }

    /// <summary>An integer key of any type but <see cref="ulong"/> as a long, which holds every one of them.</summary>
    private static long AsLong(TValue key) =>
        typeof(TValue) == typeof(long) ? Unsafe.As<TValue, long>(ref key)
        : typeof(TValue) == typeof(int) ? Unsafe.As<TValue, int>(ref key)
        : typeof(TValue) == typeof(short) ? Unsafe.As<TValue, short>(ref key)
        : typeof(TValue) == typeof(sbyte) ? Unsafe.As<TValue, sbyte>(ref key)
        : typeof(TValue) == typeof(uint) ? Unsafe.As<TValue, uint>(ref key)
        : typeof(TValue) == typeof(ushort) ? Unsafe.As<TValue, ushort>(ref key)
        : Unsafe.As<TValue, byte>(ref key);

    internal override bool Below(int group, long bound)
    {
        if (group == _null)
        {
            return false;
        }

        TValue key = _keys[group];
        return typeof(TValue) == typeof(long) ? Unsafe.As<TValue, long>(ref key) < bound
            : typeof(TValue) == typeof(int) ? Unsafe.As<TValue, int>(ref key) < bound
            : typeof(TValue) == typeof(short) ? Unsafe.As<TValue, short>(ref key) < bound
            : typeof(TValue) == typeof(sbyte) ? Unsafe.As<TValue, sbyte>(ref key) < bound
            : typeof(TValue) == typeof(uint) ? Unsafe.As<TValue, uint>(ref key) < bound
            : typeof(TValue) == typeof(ushort) ? Unsafe.As<TValue, ushort>(ref key) < bound
            : typeof(TValue) == typeof(byte) && Unsafe.As<TValue, byte>(ref key) < bound;
    }

    /// <summary>
    /// A column of integers read as it is, whose order is their values': the encoded forms, which
    /// group per run or per code, and the floats, whose NaN and zeros an order places apart from
    /// their values, are left whole.
    /// </summary>
    internal override FilterLiteral? LiteralOf(int group) =>
        !Integers || group == _null || _shape.Kind != StorageKind.Primitive ? null
        : _shape.PType.IsUnsignedInteger() ? FilterLiteral.From(unchecked((ulong)Integer(_keys[group]))) : FilterLiteral.From(Integer(_keys[group]));

    internal override bool Narrow(
        CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, int frontier, bool descending, Span<ulong> narrowed)
    {
        int node = nodes[0];
        StorageKind kind = _shape.Kind;
        if (!Integers || frontier == _null || FixedReader.EncodingOf(arena, node, kind) != ColumnEncoding.Canonical)
        {
            return false;
        }

        ReadOnlySpan<TValue> values = FixedReader.Values(arena, node, kind, ref _values, out ReadOnlySpan<ulong> validity);
        TValue edge = _keys[frontier];
        int words = (rows + 63) >> 6;
        for (int w = 0; w < words; w++)
        {
            ulong word = selection.IsEmpty ? (w < words - 1 || (rows & 63) == 0 ? ulong.MaxValue : (1UL << (rows & 63)) - 1) : selection[w];
            if (!validity.IsEmpty)
            {
                word &= validity[w];
            }

            if (word == ulong.MaxValue)
            {
                narrowed[w] = Reached(values.Slice(w << 6, 64), edge, descending);
                continue;
            }

            ulong kept = 0;
            while (word != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(word);
                int order = values[(w << 6) + bit].CompareTo(edge);
                kept |= (descending ? order >= 0 : order <= 0) ? 1UL << bit : 0;
                word &= word - 1;
            }

            narrowed[w] = kept;
        }

        return true;
    }

    /// <summary>
    /// The bits of the 64 integer <paramref name="values"/> of a word every row of which is kept that
    /// reach the edge, compared over vectors as <see cref="ValueFrontier"/> compares its values: built
    /// a row at a time, each row waited on the one before it.
    /// </summary>
    private static ulong Reached(ReadOnlySpan<TValue> values, TValue edge, bool descending) =>
        ComparisonKernels.Bounded(values, edge, atMost: !descending);

    internal override bool Assign(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups, GroupRanges ranges)
    {
        int node = nodes[0];
        StorageKind kind = _shape.Kind;
        ColumnEncoding encoding = FixedReader.EncodingOf(arena, node, kind);
        Saw(encoding);
        switch (encoding)
        {
            case ColumnEncoding.Constant:
            {
                ValidityKind uniform = arena.RecordRef(node).Validity.Kind;
                if (uniform is ValidityKind.NonNullable or ValidityKind.AllValid or ValidityKind.AllInvalid)
                {
                    ranges.Add(0, rows, uniform == ValidityKind.AllInvalid ? NullGroup() : Lookup(FixedReader.Constant<TValue>(arena, node, kind)));
                    return true;
                }

                break;
            }

            case ColumnEncoding.RunEnd:
            {
                if (ArenaWords.NullCount(arena, node) > 0)
                {
                    break;
                }

                int runs = EncodedForms.RunEnd(arena, node, out ReadOnlySpan<uint> ends);
                ReadOnlySpan<TValue> values = FixedReader.Values(arena, runs, kind, ref _values, out ReadOnlySpan<ulong> valid);
                int runStart = 0;
                for (int r = 0; r < ends.Length && runStart < rows; r++)
                {
                    int runEnd = Math.Min((int)ends[r], rows);
                    if (RowMasks.Count(selection, runStart, runEnd) > 0)
                    {
                        ranges.Add(runStart, runEnd, StorageValues.IsValid(valid, r) ? Lookup(values[r]) : NullGroup());
                    }

                    runStart = runEnd;
                }

                return true;
            }

            case ColumnEncoding.Dictionary:
            {
                int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
                ReadOnlySpan<TValue> dictionary = _entries.Of(arena, 0, entries, kind, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> present = ArenaWords.Validity(arena, node);
                Span<int> codeGroups = CodeGroups(arena, entries, dictionary.Length);
                CodeWalk walk = new CodeWalk(codes, codeGroups, present, selection, rows, rowGroups);
                while (walk.Next(_null, out int start, out int end))
                {
                    RowCursor cursor = new RowCursor(selection, start, end);
                    while (cursor.Next(out int row))
                    {
                        if (!StorageValues.IsValid(present, row))
                        {
                            rowGroups[row] = NullGroup();
                            continue;
                        }

                        int code = (int)codes[row];
                        int group = codeGroups[code];
                        if (group < 0)
                        {
                            group = codeGroups[code] = StorageValues.IsValid(valid, code) ? Lookup(dictionary[code]) : NullGroup();
                        }

                        rowGroups[row] = group;
                    }
                }

                return false;
            }

            default:
                break;
        }

        ReadOnlySpan<TValue> canonical = FixedReader.Values(arena, node, kind, ref _values, out ReadOnlySpan<ulong> validity);
        return AssignValues(canonical, validity, rows, selection, rowGroups, ranges);
    }

    internal override bool TryMeet(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection)
    {
        int node = nodes[0];
        if (FixedReader.EncodingOf(arena, node, _shape.Kind) != ColumnEncoding.Dictionary)
        {
            return false;
        }

        Saw(ColumnEncoding.Dictionary);
        int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
        ReadOnlySpan<TValue> dictionary = _entries.Of(arena, 0, entries, _shape.Kind, out ReadOnlySpan<ulong> valid);
        ReadOnlySpan<ulong> present = ArenaWords.Validity(arena, node);
        Span<int> codeGroups = CodeGroups(arena, entries, dictionary.Length);
        int left = codeGroups.Count(-1);
        int row = -1;
        while ((left > 0 || (_null < 0 && !present.IsEmpty)) && (row = NextUnmet(codes, codeGroups, present, _null < 0, selection, row + 1, rows)) >= 0)
        {
            if (!StorageValues.IsValid(present, row))
            {
                NullGroup();
                continue;
            }

            int code = (int)codes[row];
            codeGroups[code] = StorageValues.IsValid(valid, code) ? Lookup(dictionary[code]) : NullGroup();
            left--;
        }

        return true;
    }

    /// <summary>
    /// <see cref="Assign"/> over a block's values in canonical form, which a caller may have made: a short
    /// text key's words (<see cref="ShortTextKeys"/>).
    /// </summary>
    internal bool AssignValues(ReadOnlySpan<TValue> canonical, ReadOnlySpan<ulong> validity, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups, GroupRanges ranges)
    {
        if (_sorted)
        {
            if (_follows && validity.IsEmpty && selection.IsEmpty && ShortRuns(canonical[..rows]))
            {
                FollowAll(canonical[..rows], rowGroups.AsSpan(0, rows));
                return false;
            }

            Runs(canonical, validity, rows, selection, ranges);
            return true;
        }

        if (_pages is not null)
        {
            if (_probeAhead >= 0 && selection.IsEmpty)
            {
                DirectTwoPasses(canonical, validity, rows, rowGroups);
            }
            else
            {
                Direct(canonical, validity, rows, selection, rowGroups);
            }

            return false;
        }

        if (_probeAhead >= 0 && selection.IsEmpty)
        {
            TwoPasses(canonical[..rows], validity, 0, rowGroups);
            return false;
        }

        RowCursor selected = new RowCursor(selection, 0, rows);
        bool hasLast = false;
        TValue last = default;
        int lastGroup = -1;
        while (selected.Next(out int row))
        {
            if (!StorageValues.IsValid(validity, row))
            {
                rowGroups[row] = NullGroup();
                continue;
            }

            TValue value = canonical[row];
            if (!hasLast || !value.Equals(last))
            {
                last = value;
                lastGroup = Lookup(value);
                hasLast = true;
            }

            rowGroups[row] = lastGroup;
        }

        return false;
    }

    /// <summary>
    /// The groups of the rows of a block from <paramref name="start"/> that <paramref name="selection"/>
    /// selects, <paramref name="values"/> theirs, none null: a block made a chunk at a time
    /// (<see cref="TupleKeys"/>), each found as <see cref="AssignValues"/> finds a block whole.
    /// </summary>
    internal void AssignChunk(ReadOnlySpan<TValue> values, int start, ReadOnlySpan<ulong> selection, Block<int> rowGroups)
    {
        if (selection.IsEmpty && _probeAhead >= 0)
        {
            TwoPasses(values, default, start, rowGroups);
            return;
        }

        RowCursor selected = new RowCursor(selection, start, start + values.Length);
        bool hasLast = false;
        TValue last = default;
        int lastGroup = -1;
        while (selected.Next(out int row))
        {
            TValue value = values[row - start];
            if (!hasLast || !value.Equals(last))
            {
                last = value;
                lastGroup = Lookup(value);
                hasLast = true;
            }

            rowGroups[row] = lastGroup;
        }
    }

    /// <summary>
    /// The group of each row from <paramref name="start"/> of a block, <paramref name="values"/> theirs,
    /// every row selected, in two passes: the group of each key that sits in its home slot, with no branch
    /// on the keys; then, in their order, the rows that pass left (keys past their home, new keys, nulls)
    /// through the whole lookup, which numbers a new key as it first comes. The rows left are gathered
    /// without a branch either. A block whole, or a short text's words a few thousand rows at a time
    /// (<see cref="ShortTextKeys"/>); never keys in runs, numbered by value or appended.
    /// </summary>
    internal void TwoPasses(ReadOnlySpan<TValue> values, ReadOnlySpan<ulong> validity, int start, Block<int> rowGroups)
    {
        int rows = values.Length;
        int ahead = _probeAhead > 0 ? _probeAhead : Count >= _aheadFrom ? AggregationPlan.ReadAhead : 0;
        if (ahead > 0)
        {
            Scratch.Grow(ref _homes, rows);
        }

        Span<int> groups = rowGroups.AsSpan(start, rows);
        _sink ^= FindAtHome(values, groups, _homes, ahead, out bool missed);

        // Every row found its group, none null: the usual batch once the keys are known.
        if (!missed && validity.IsEmpty)
        {
            return;
        }

        Scratch.Grow(ref _left, rows);
        Span<int> left = _left.AsSpan();
        int count = 0;
        if (validity.IsEmpty)
        {
            for (int i = 0; i < rows; i++)
            {
                left[count] = i;
                count += groups[i] >>> 31;
            }
        }
        else
        {
            for (int i = 0; i < rows; i++)
            {
                int row = start + i;
                left[count] = i;
                count += (groups[i] >>> 31) | (int)(~(validity[row >> 6] >> (row & 63)) & 1);
            }
        }

        for (int k = 0; k < count; k++)
        {
            int i = left[k];
            groups[i] = StorageValues.IsValid(validity, start + i) ? Lookup(values[i]) : NullGroup();
        }
    }

    /// <summary>
    /// Each selected row's group read from the table of groups by the value's number, a value not met
    /// yet numbered there; a value past the statistics' bounds, which exact statistics never leave, in
    /// the index alone.
    /// </summary>
    private void Direct(ReadOnlySpan<TValue> canonical, ReadOnlySpan<ulong> validity, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups)
    {
        long min = _directMin;
        ulong span = _span;
        RowCursor selected = new RowCursor(selection, 0, rows);
        while (selected.Next(out int row))
        {
            if (!StorageValues.IsValid(validity, row))
            {
                rowGroups[row] = NullGroup();
                continue;
            }

            TValue value = canonical[row];
            ulong number = (ulong)(Integer(value) - min);
            rowGroups[row] = number < span ? Numbered(value, number) : Lookup(value);
        }
    }

    /// <summary>The rows <see cref="DirectTwoPasses"/> takes at a time: its rows left on the stack, and the lines its first pass read still in the first level of cache when the second comes.</summary>
    private const int DirectChunk = 4096;

    /// <summary>
    /// Every row's group read from the table of groups in two passes,
    /// <see cref="DirectChunk"/> rows at a time: the group at each row's number, with no branch on the
    /// keys, a page not allocated yet read as <see cref="Unmet"/> and a value past the bounds as none;
    /// then, in their order, the rows the first pass left (values met for the first time, values past
    /// the bounds, nulls) through the whole lookup, which numbers a value as it first comes. At a
    /// million keys in no order, a row in four meets its value for the first time: a branch on it, a row
    /// at a time, missed as often.
    /// </summary>
    /// <remarks>
    /// A chunk whose first pass leaves more than seven rows in eight sends the next through the lookup
    /// alone, a row at a time, until one makes fewer new groups than that: values met for the first
    /// time one after the other, ten million keys in the order of the rows, made the first pass read
    /// every page for nothing, 14 % of the scan.
    /// </remarks>
    [SkipLocalsInit]
    private void DirectTwoPasses(ReadOnlySpan<TValue> canonical, ReadOnlySpan<ulong> validity, int rows, Block<int> rowGroups)
    {
        long min = _directMin;
        ulong span = _span;
        byte[][] pages = _pages!;
        int[] starts = _pageStarts!;
        Span<int> left = stackalloc int[DirectChunk];
        for (int start = 0; start < rows; start += DirectChunk)
        {
            int end = Math.Min(rows, start + DirectChunk);
            ReadOnlySpan<TValue> values = canonical[start..end];
            Span<int> groups = rowGroups.AsSpan(start, end - start);
            if (_directNew)
            {
                int before = Count;
                for (int i = 0; i < values.Length; i++)
                {
                    if (!StorageValues.IsValid(validity, start + i))
                    {
                        groups[i] = NullGroup();
                        continue;
                    }

                    TValue value = values[i];
                    ulong number = (ulong)(Integer(value) - min);
                    groups[i] = number < span ? Numbered(value, number) : Lookup(value);
                }

                _directNew = Count - before > values.Length - (values.Length >> 3);
                continue;
            }

            int missed = 0;
            if (!_metBits.IsDefault)
            {
                missed = Numbers(values, groups, min, span);
                if (_unmet > 0)
                {
                    MeetBits(groups, validity, start);
                }
            }
            else if (_unmet == 0)
            {
                missed = Numbers(values, groups, min, span);
            }
            else if (pages.Length == 1)
            {
                // A span of one page, a few thousand values: its numbers read from the page itself, taken once
                // a chunk, where the page and its start read again at every row made a chain of three loads.
                ref int numbers = ref NumberAt(pages[0], starts[0]);
                int i = 0;
                if (Avx2.IsSupported)
                {
                    i = Gathered(values, groups, ref numbers, min, span, out missed);
                }

                for (; i < values.Length; i++)
                {
                    ulong number = (ulong)(Integer(values[i]) - min);
                    bool inside = number < span;
                    int group = Unsafe.Add(ref numbers, (nint)(inside ? number : 0));
                    group = inside ? group : -1;
                    groups[i] = group;
                    missed |= group;
                }
            }
            else
            {
                for (int i = 0; i < values.Length; i++)
                {
                    ulong number = (ulong)(Integer(values[i]) - min);
                    bool inside = number < span;
                    ulong at = inside ? number : 0;
                    int page = (int)(at >> PageBits);
                    int group = NumberAt(pages[page], starts[page] + ((int)at & PageMask));
                    group = inside ? group : -1;
                    groups[i] = group;
                    missed |= group;
                }
            }

            // Every row found its group, none null: the usual chunk once the values are known.
            if (missed >= 0 && validity.IsEmpty)
            {
                _directNew = false;
                continue;
            }

            // The rows left, gathered without a branch: no group, or a null.
            int count = 0;
            if (validity.IsEmpty)
            {
                for (int i = 0; i < groups.Length; i++)
                {
                    left[count] = i;
                    count += groups[i] >>> 31;
                }
            }
            else
            {
                for (int i = 0; i < groups.Length; i++)
                {
                    int row = start + i;
                    left[count] = i;
                    count += (groups[i] >>> 31) | (int)(~(validity[row >> 6] >> (row & 63)) & 1);
                }
            }

            for (int l = 0; l < count; l++)
            {
                int i = left[l];
                if (!StorageValues.IsValid(validity, start + i))
                {
                    groups[i] = NullGroup();
                    continue;
                }

                TValue value = values[i];
                ulong number = (ulong)(Integer(value) - min);
                groups[i] = number < span ? Numbered(value, number) : Lookup(value);
            }

            _directNew = count > values.Length - (values.Length >> 3);
        }
    }

    /// <summary>
    /// The group of a value within the bounds, by its number: added when it is new, its page allocated at
    /// the first value it holds; numbering the span whole, the number itself, the value met.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int Numbered(TValue value, ulong number)
    {
        if (!_metBits.IsDefault)
        {
            return MeetBit(number);
        }

        int at = (int)(number >> PageBits);
        byte[] slab = _pages![at];
        if (slab == Unmet)
        {
            slab = Page(at);
        }

        ref int group = ref SlabNumbers(slab)[_pageStarts![at] + ((int)number & PageMask)];
        if (group < 0)
        {
            group = _unmet >= 0 ? Meet(number) : Add(value);
        }

        return group;
    }

    /// <summary>A value of the span met for the first time while the keys number it whole: its group is its number.</summary>
    private int Meet(ulong number)
    {
        _unmet--;
        return (int)number;
    }

    /// <summary>
    /// The bytes a span numbered whole may take at most, its groups' states, keys and numbers: 1 MiB, the
    /// private second level of cache of a current core, which <see cref="AggregationPartition"/>'s windows
    /// take as the line past which records leave it.
    /// </summary>
    internal const long WholeBytes = 1 << 20;

    /// <summary>
    /// Numbers the span whole before a row is assigned, when its groups, at
    /// <paramref name="groupBytes"/> of states each, fit <see cref="WholeBytes"/>: each value of the span
    /// is a group from the start, its number, whether a row holds it or not, a null's group and the
    /// values past the bounds after them. The pages tell the values met from the others; once every one
    /// is met, a row's group is its number, read with no page (<see cref="Numbers"/>). The groups no row
    /// met are dropped once the rows are folded (<see cref="Met"/>).
    /// </summary>
    /// <returns>Whether the keys number the span whole.</returns>
    internal override bool NumberWhole(long groupBytes)
    {
        if (_pages is null || _sorted || Count != 0
            || (long)_span * (groupBytes + Unsafe.SizeOf<TValue>() + sizeof(int)) > WholeBytes)
        {
            return false;
        }

        int span = (int)_span;
        if (_keys.Length < span)
        {
            Grow(span);
        }

        for (int number = 0; number < span; number++)
        {
            _keys[number] = FromInteger(ValueOf((ulong)number));
        }

        Count = span;
        _unmet = span;
        return true;
    }

    /// <summary>
    /// Numbers the span whole once groups are made: each value its number, met when a group holds it, then
    /// the null's group and the values past the bounds in the order they came. From then on a row's group is
    /// its value less the least, and a bit set tells its value met: the table of groups, a miss of the cache
    /// a row before the record's own, goes back to the pool, no key is appended, and no table of states
    /// grows and is copied.
    /// </summary>
    internal override bool TryNumberDense(GroupRecords? records, out Block<int> numbers)
    {
        numbers = default;
        if (_pages is null || _sorted || _unmet >= 0 || !_metBits.IsDefault || _span >= int.MaxValue / 2)
        {
            return false;
        }

        int span = (int)_span;
        int groups = Count;
        numbers = Buffers.Blocks.Rent<int>(Math.Max(1, groups));
        int next = span;
        for (int g = 0; g < groups; g++)
        {
            numbers[g] = g != _null && DirectSlot(_keys[g], out ulong number) ? (int)number : next++;
        }

        // Room for one group past the span at least: a null's would double the array for itself. All there is to take is there
        // before the first block goes, the states' with it, or nothing is done.
        int count = Math.Max(next, span + 1);
        if (!_account.TryAhead(Buffers.Blocks.BytesFor<TValue>(count) + Buffers.Blocks.BytesFor<ulong>((span + 63) >> 6) + (records?.BytesFor(next) ?? 0)))
        {
            Buffers.Blocks.Return(numbers);
            numbers = default;
            return false;
        }

        // The pages next, which nothing reads any more.
        ReleasePages();
        Block<TValue> keys = _account.Rent<TValue>(count, zeroed: false);
        for (int number = 0; number < span; number++)
        {
            keys[number] = FromInteger(ValueOf((ulong)number));
        }

        // The groups past the span are in the index, unless the null's: placed again under their new numbers.
        if (Compact)
        {
            _wide.Clear();
        }
        else
        {
            _index.Clear();
        }

        _ranked = 0;
        _metBits = _account.Rent<ulong>((span + 63) >> 6, zeroed: true);
        for (int g = 0; g < groups; g++)
        {
            int number = numbers[g];
            if (number < span)
            {
                _metBits[number >> 6] |= 1UL << number;
                continue;
            }

            keys[number] = _keys[g];
            if (g != _null)
            {
                Put(_keys[g], number);
            }
        }

        _null = _null < 0 ? -1 : numbers[_null];
        _account.Return(_keys);
        _keys = keys;
        Count = next;
        _unmet = span - (groups - (next - span));
        Renumbered();
        return true;
    }

    /// <summary>
    /// The groups a span numbered whole keeps once its rows are folded: the values a row met, in their
    /// order, then a null's group and the values past the bounds; null when every value was met, or the
    /// span is not numbered whole. The keys number values as they first come from then on.
    /// </summary>
    internal override Block<int> Met(out int count)
    {
        int unmet = _unmet;
        _unmet = -1;
        count = 0;
        if (unmet <= 0)
        {
            return default;
        }

        // The groups are still the span's numbers in order, which the keep that follows reads once (KeepNumbered).
        _numbered = true;

        // Rented from the pool: read once by the keep that follows, a new list a sub-table was a quarter
        // of what a core of 20M rows allocated at 32 lanes.
        Block<int> met = Buffers.Blocks.Rent<int>(Count - unmet);
        int kept = 0;
        int span = (int)_span;
        if (!_metBits.IsDefault)
        {
            // No table of groups: its bits, a word at a time.
            Block<ulong> bits = _metBits;
            for (int w = 0; w < bits.Length; w++)
            {
                for (ulong word = bits[w]; word != 0; word &= word - 1)
                {
                    met[kept++] = (w << 6) + BitOperations.TrailingZeroCount(word);
                }
            }
        }
        else
        {
            for (int at = 0; at < _pages!.Length; at++)
            {
                byte[] slab = _pages[at];
                if (slab == Unmet)
                {
                    continue;
                }

                int first = at << PageBits;
                ReadOnlySpan<int> numbers = SlabNumbers(slab).Slice(_pageStarts![at], Math.Min(1 << PageBits, span - first));
                for (int n = 0; n < numbers.Length; n++)
                {
                    if (numbers[n] >= 0)
                    {
                        met[kept++] = first + n;
                    }
                }
            }
        }

        for (int group = span; group < Count; group++)
        {
            met[kept++] = group;
        }

        count = kept;
        return met;
    }

    /// <summary>The first pass of a chunk once every value of a span numbered whole is met: a row's group is its number, -1 past the bounds.</summary>
    /// <returns>The groups or-ed together: negative when a row is left for the lookup.</returns>
    /// <remarks>
    /// Compiled fully optimized at once, without the tiers and their profile. Called once a batch, tiered, it stayed
    /// in its first, unoptimized code for the first ten to forty questions of a process, a tenth of the time of a
    /// count and sum by 10³ keys.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal static int Numbers(ReadOnlySpan<TValue> values, Span<int> groups, long min, ulong span)
    {
        int left = 0;
        int i = 0;
        ref int group = ref MemoryMarshal.GetReference(groups);
        int size = Unsafe.SizeOf<TValue>();
        if (Vector.IsHardwareAccelerated && values.Length >= Vector<int>.Count)
        {
            // The number less the least wraps as the value does, and the span, which a group number holds,
            // never does, so that one comparison of the difference as unsigned tells a value within it.
            Vector<int> least = new Vector<int>((int)min);
            Vector<uint> width = new Vector<uint>((uint)span);
            Vector<int> lefts = Vector<int>.Zero;
            if (size == sizeof(int))
            {
                ref int value = ref Unsafe.As<TValue, int>(ref MemoryMarshal.GetReference(values));
                for (; i <= values.Length - Vector<int>.Count; i += Vector<int>.Count)
                {
                    Vector<int> numbered = Numbered(Vector.LoadUnsafe(ref value, (nuint)i), least, width);
                    numbered.StoreUnsafe(ref group, (nuint)i);
                    lefts |= numbered;
                }
            }
            else if (size == sizeof(long))
            {
                // Eight bytes: the difference taken and weighed in 64 bits, a number or -1 kept in 32.
                ref long value = ref Unsafe.As<TValue, long>(ref MemoryMarshal.GetReference(values));
                Vector<long> least64 = new Vector<long>(min);
                Vector<ulong> width64 = new Vector<ulong>(span);
                for (; i <= values.Length - Vector<int>.Count; i += Vector<int>.Count)
                {
                    Vector<long> a = Vector.LoadUnsafe(ref value, (nuint)i) - least64;
                    Vector<long> b = Vector.LoadUnsafe(ref value, (nuint)(i + Vector<long>.Count)) - least64;
                    a |= Vector.AsVectorInt64(Vector.GreaterThanOrEqual(Vector.AsVectorUInt64(a), width64));
                    b |= Vector.AsVectorInt64(Vector.GreaterThanOrEqual(Vector.AsVectorUInt64(b), width64));
                    Vector<int> numbered = Vector.Narrow(a, b);
                    numbered.StoreUnsafe(ref group, (nuint)i);
                    lefts |= numbered;
                }
            }
            else if (size == sizeof(short))
            {
                // Two bytes, widened to 32 bits as the type extends them, then weighed as four.
                ref short value = ref Unsafe.As<TValue, short>(ref MemoryMarshal.GetReference(values));
                for (; i <= values.Length - Vector<short>.Count; i += Vector<short>.Count)
                {
                    (Vector<int> low, Vector<int> high) = Widened(Vector.LoadUnsafe(ref value, (nuint)i));
                    Vector<int> a = Numbered(low, least, width);
                    Vector<int> b = Numbered(high, least, width);
                    a.StoreUnsafe(ref group, (nuint)i);
                    b.StoreUnsafe(ref group, (nuint)(i + Vector<int>.Count));
                    lefts |= a | b;
                }
            }
            else
            {
                // One byte, widened twice.
                ref sbyte value = ref Unsafe.As<TValue, sbyte>(ref MemoryMarshal.GetReference(values));
                int quarter = Vector<int>.Count;
                for (; i <= values.Length - Vector<sbyte>.Count; i += Vector<sbyte>.Count)
                {
                    Vector<sbyte> bytes = Vector.LoadUnsafe(ref value, (nuint)i);
                    Vector<short> lowHalf;
                    Vector<short> highHalf;
                    if (typeof(TValue) == typeof(sbyte))
                    {
                        Vector.Widen(bytes, out lowHalf, out highHalf);
                    }
                    else
                    {
                        Vector.Widen(Vector.AsVectorByte(bytes), out Vector<ushort> l, out Vector<ushort> h);
                        lowHalf = Vector.AsVectorInt16(l);
                        highHalf = Vector.AsVectorInt16(h);
                    }

                    (Vector<int> a, Vector<int> b) = Widened(lowHalf);
                    (Vector<int> c, Vector<int> d) = Widened(highHalf);
                    a = Numbered(a, least, width);
                    b = Numbered(b, least, width);
                    c = Numbered(c, least, width);
                    d = Numbered(d, least, width);
                    a.StoreUnsafe(ref group, (nuint)i);
                    b.StoreUnsafe(ref group, (nuint)(i + quarter));
                    c.StoreUnsafe(ref group, (nuint)(i + (2 * quarter)));
                    d.StoreUnsafe(ref group, (nuint)(i + (3 * quarter)));
                    lefts |= (a | b) | (c | d);
                }
            }

            left = Vector.LessThanAny(lefts, Vector<int>.Zero) ? -1 : 0;
        }

        for (; i < values.Length; i++)
        {
            ulong number = (ulong)(Integer(values[i]) - min);
            int numbered = number < span ? (int)number : -1;
            Unsafe.Add(ref group, i) = numbered;
            left |= numbered;
        }

        return left;
    }

    /// <summary>
    /// The first pass of a chunk over a span of one page not numbered whole, eight rows a step with AVX2: each row's
    /// group gathered from the page at its number, -1 past the span (a value not met yet reads the page's own -1).
    /// </summary>
    /// <remarks>
    /// A row at a time, the number, its bound and the page's load took 0.9 to 1.0 ns a row, nine tenths of a key of two
    /// bounded columns, whose columns are never numbered whole.
    /// </remarks>
    /// <returns>The rows taken, a multiple of eight; <paramref name="missed"/> negative when one is left for the lookup.</returns>
    internal static unsafe int Gathered(ReadOnlySpan<TValue> values, Span<int> groups, ref int numbers, long min, ulong span, out int missed)
    {
        int i = 0;
        Vector256<int> lefts = Vector256<int>.Zero;
        ref int group = ref MemoryMarshal.GetReference(groups);
        int size = Unsafe.SizeOf<TValue>();
        fixed (int* table = &numbers)
        {
            if (size == sizeof(long))
            {
                // The difference taken and weighed in 64 bits, as the numbering whole does, then narrowed to the index.
                ref long value = ref Unsafe.As<TValue, long>(ref MemoryMarshal.GetReference(values));
                Vector256<long> least = Vector256.Create(min);
                Vector256<ulong> width = Vector256.Create(span);
                for (; i <= values.Length - 8; i += 8)
                {
                    Vector256<long> a = Vector256.LoadUnsafe(ref value, (nuint)i) - least;
                    Vector256<long> b = Vector256.LoadUnsafe(ref value, (nuint)(i + 4)) - least;
                    Vector256<int> outside = Vector256.Narrow(
                        Vector256.GreaterThanOrEqual(a.AsUInt64(), width).AsInt64(),
                        Vector256.GreaterThanOrEqual(b.AsUInt64(), width).AsInt64());
                    Vector256<int> found = Avx2.GatherVector256(table, Vector256.AndNot(Vector256.Narrow(a, b), outside), 4) | outside;
                    found.StoreUnsafe(ref group, (nuint)i);
                    lefts |= found;
                }
            }
            else
            {
                // Four bytes or fewer, widened to 32 bits as the type extends them: the difference wraps as the value
                // does, and the span never does.
                Vector256<int> least = Vector256.Create((int)min);
                Vector256<uint> width = Vector256.Create((uint)span);
                for (; i <= values.Length - 8; i += 8)
                {
                    Vector256<int> number = Eight(values, i) - least;
                    Vector256<int> outside = Vector256.GreaterThanOrEqual(number.AsUInt32(), width).AsInt32();
                    Vector256<int> found = Avx2.GatherVector256(table, Vector256.AndNot(number, outside), 4) | outside;
                    found.StoreUnsafe(ref group, (nuint)i);
                    lefts |= found;
                }
            }
        }

        missed = Vector256.LessThanAny(lefts, Vector256<int>.Zero) ? -1 : 0;
        return i;
    }

    /// <summary>Eight values of four bytes or fewer from <paramref name="at"/>, widened to 32 bits as their type extends them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> Eight(ReadOnlySpan<TValue> values, int at)
    {
        ref TValue first = ref Unsafe.Add(ref MemoryMarshal.GetReference(values), at);
        if (Unsafe.SizeOf<TValue>() == sizeof(int))
        {
            return Vector256.LoadUnsafe(ref Unsafe.As<TValue, int>(ref first));
        }

        if (Unsafe.SizeOf<TValue>() == sizeof(short))
        {
            Vector128<short> words = Vector128.LoadUnsafe(ref Unsafe.As<TValue, short>(ref first));
            return typeof(TValue) == typeof(ushort) ? Avx2.ConvertToVector256Int32(words.AsUInt16()) : Avx2.ConvertToVector256Int32(words);
        }

        Vector128<byte> bytes = Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<TValue, byte>(ref first))).AsByte();
        return typeof(TValue) == typeof(byte) ? Avx2.ConvertToVector256Int32(bytes) : Avx2.ConvertToVector256Int32(bytes.AsSByte());
    }

    /// <summary>Each value's number, the value less the least, or -1 past the span.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<int> Numbered(Vector<int> values, Vector<int> least, Vector<uint> width)
    {
        Vector<int> number = values - least;
        return number | Vector.AsVectorInt32(Vector.GreaterThanOrEqual(Vector.AsVectorUInt32(number), width));
    }

    /// <summary>Two-byte values widened to 32 bits as the key's type extends them (a byte's, already widened, are never negative).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector<int> Low, Vector<int> High) Widened(Vector<short> values)
    {
        if (typeof(TValue) == typeof(ushort))
        {
            Vector.Widen(Vector.AsVectorUInt16(values), out Vector<uint> l, out Vector<uint> h);
            return (Vector.AsVectorInt32(l), Vector.AsVectorInt32(h));
        }

        Vector.Widen(values, out Vector<int> low, out Vector<int> high);
        return (low, high);
    }

    /// <summary>The value of <paramref name="integer"/> as a key, the inverse of <see cref="Integer"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static TValue FromInteger(long integer) =>
        typeof(TValue) == typeof(sbyte) ? Unsafe.BitCast<sbyte, TValue>((sbyte)integer)
        : typeof(TValue) == typeof(short) ? Unsafe.BitCast<short, TValue>((short)integer)
        : typeof(TValue) == typeof(int) ? Unsafe.BitCast<int, TValue>((int)integer)
        : typeof(TValue) == typeof(long) ? Unsafe.BitCast<long, TValue>(integer)
        : typeof(TValue) == typeof(byte) ? Unsafe.BitCast<byte, TValue>((byte)integer)
        : typeof(TValue) == typeof(ushort) ? Unsafe.BitCast<ushort, TValue>((ushort)integer)
        : typeof(TValue) == typeof(uint) ? Unsafe.BitCast<uint, TValue>((uint)integer)
        : Unsafe.BitCast<ulong, TValue>((ulong)integer);

    /// <summary>The most pages a slab holds: 256 KiB.</summary>
    private const int MostSlabPages = 16;

    /// <summary>
    /// The page of the table of groups at <paramref name="at"/>, allocated, every number in it not met
    /// yet; the slab it lies in. Pages come from slabs of one page, then two, four, up to sixteen: a
    /// table whose values are many takes its pages sixteen at a time, one that meets a few keeps them
    /// a page each. Measured on an M4 Pro at fourteen lanes, a million keys in no order
    /// made 3 400 pages of 16 KiB, each through the lock the runtime allocates by: 14 % of the cycles,
    /// most of them waiting on it.
    /// </summary>
    /// <returns>The slab the page lies in, where <see cref="_pageStarts"/> says.</returns>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private byte[] Page(int at)
    {
        if (_slab is null || _slabUsed == _slab.Length >> (PageBits + 2))
        {
            // A power of two of pages of a power of two of numbers: the block is its class's whole.
            int length = _slabPages << PageBits;
            _slab = _account.Rent<int>(length, zeroed: false).Bytes!;
            _slabUsed = 0;
            _slabsHeld += length;
            _slabPages = Math.Min(MostSlabPages, _slabPages * 2);
        }

        int start = _slabUsed++ << PageBits;
        Span<int> numbers = SlabNumbers(_slab).Slice(start, 1 << PageBits);
        numbers.Fill(-1);
        if (_ranked > 0)
        {
            Rank(at, numbers);
        }

        _pageStarts![at] = start;
        return _pages![at] = _slab;
    }

    /// <summary>Writes into <paramref name="numbers"/>, page <paramref name="at"/>, the groups of its values among those kept in order (<see cref="_ranked"/>).</summary>
    private void Rank(int at, Span<int> numbers)
    {
        long first = (long)at << PageBits;
        int low = 0;
        int high = _ranked;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (Integer(_keys[middle]) - _directMin < first)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        for (; low < _ranked && Integer(_keys[low]) - _directMin - first is long number && number < numbers.Length; low++)
        {
            numbers[(int)number] = low;
        }
    }

    /// <summary>An integer value as a long; an unsigned one past the longs as a negative, which no table holds.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Integer(TValue value) =>
        typeof(TValue) == typeof(sbyte) ? Unsafe.BitCast<TValue, sbyte>(value)
        : typeof(TValue) == typeof(short) ? Unsafe.BitCast<TValue, short>(value)
        : typeof(TValue) == typeof(int) ? Unsafe.BitCast<TValue, int>(value)
        : typeof(TValue) == typeof(long) ? Unsafe.BitCast<TValue, long>(value)
        : typeof(TValue) == typeof(byte) ? Unsafe.BitCast<TValue, byte>(value)
        : typeof(TValue) == typeof(ushort) ? Unsafe.BitCast<TValue, ushort>(value)
        : typeof(TValue) == typeof(uint) ? Unsafe.BitCast<TValue, uint>(value)
        : (long)Unsafe.BitCast<TValue, ulong>(value);

    /// <summary>The number <paramref name="value"/>'s group is held at in the table of groups; false past its bounds, or with no such table.</summary>
    private bool DirectSlot(TValue value, out ulong number)
    {
        // Only an integer key has the table: no other value is read as a long.
        if (_pages is null)
        {
            number = 0;
            return false;
        }

        number = (ulong)(Integer(value) - _directMin);
        return number < _span;
    }

    internal override GroupKeys Fresh() => new FixedKeys<TValue>(_shape, _sorted, _bounds, _probeAhead, _rows, aheadBytes: _aheadBytes);

    /// <summary>Whether the groups are numbered by value, in the pages of a table of groups, rather than hashed.</summary>
    internal bool ByValue => _pages is not null;

    internal override bool NumberedByValue => ByValue;

    /// <summary>The index, the keys of the groups, the pages of the table of groups, the values a batch reads and its homes and rows left.</summary>
    internal override long Footprint =>
        _index.Footprint + _wide.Footprint + ((long)(_keys.Length + _values.Length) * Unsafe.SizeOf<TValue>())
        + (_slabsHeld * sizeof(int)) + ((long)(_pages?.Length ?? 0) * (IntPtr.Size + sizeof(int)))
        + ((long)(_homes.Length + _left.Length) * sizeof(int)) + ((long)_metBits.Length * sizeof(ulong));

    internal override (long Least, ulong Span)? ValueSpan => _pages is null ? null : (_directMin, _span);

    /// <summary>The keys' array grown to <paramref name="length"/>: from the account of a sub-table, the old one given back.</summary>
    private void Grow(int length)
    {
        Block<TValue> grown = _account.Rent<TValue>(length, zeroed: false);
        _keys.AsSpan(0, Count).CopyTo(grown);
        _account.Return(_keys);
        _keys = grown;
    }

    internal override void Release()
    {
        _index.Release();
        if (Wide)
        {
            _wide.Release();
            _compact = CompactAlways;
        }

        _account.Return(_keys);
        _keys = default;
        Count = 0;
        Forget();
        _follows = CanFollow;
        _null = -1;
        _unmet = -1;
        _account.Return(_metBits);
        _metBits = default;

        // The scratch of the two passes and of the values widened, from the pool, back to it.
        Scratch.Return(ref _homes);
        Scratch.Return(ref _left);
        Scratch.Return(ref _values);
        _entries.Release();
        ReleaseCodes();
        ReleasePages();
        _ranked = 0;
    }

    /// <summary>The slabs of the pages of a key numbered by value given back, each once, by the page that starts it: every page unmet.</summary>
    private void ReleasePages()
    {
        if (_pages is not null)
        {
            for (int at = 0; at < _pages.Length; at++)
            {
                if (_pages[at] != Unmet && _pageStarts![at] == 0)
                {
                    _account.Return(Block<int>.Over(_pages[at], _pages[at].Length / sizeof(int)));
                }

                // The page every number reads until its own is made starts at its array's first number.
                (_pages[at], _pageStarts![at]) = (Unmet, 0);
            }

            _slab = null;
            _slabUsed = 0;
            _slabsHeld = 0;
            _slabPages = 1;
        }
    }

    internal override int NullNumber => _null;

    /// <summary>A float orders its NaN last and its zeros together, which its comparison does not.</summary>
    private static readonly bool Floats = typeof(TValue) == typeof(double) || typeof(TValue) == typeof(float) || typeof(TValue) == typeof(Half);

    internal override bool Orders(int component) => !Floats;

    internal override int CompareKeys(int a, int b, int component)
    {
        if (a == _null || b == _null)
        {
            return a == b ? 0 : a == _null ? 1 : -1;
        }

        return _keys[a].CompareTo(_keys[b]);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// An integer's value, its sign bit flipped when it has one, so that its unsigned order is its order; a decimal's too
    /// while each fits 64 bits, as nearly every amount does. The null group past every value, which a value of 64 bits
    /// leaves no room for.
    /// </remarks>
    internal override bool TryOrderKeys(ReadOnlySpan<int> groups, int component, Span<ulong> into, out bool nulls)
    {
        nulls = false;
        if (!Integers && typeof(TValue) != typeof(Int128))
        {
            return false;
        }

        bool wide = Unsafe.SizeOf<TValue>() >= sizeof(ulong);
        Block<TValue> keys = _keys;
        int none = _null;
        for (int i = 0; i < groups.Length; i++)
        {
            int group = groups[i];
            if (group == none)
            {
                nulls = wide;
                into[i] = ulong.MaxValue;
                continue;
            }

            TValue value = keys[group];
            if (typeof(TValue) == typeof(Int128))
            {
                Int128 unscaled = Unsafe.As<TValue, Int128>(ref value);
                long narrow = (long)unscaled;
                if (narrow != unscaled)
                {
                    return false;
                }

                into[i] = (ulong)narrow ^ (1UL << 63);
                continue;
            }

            into[i] = OrderKey(value);
        }

        return true;
    }

    /// <summary>Whether the values are of 128 bits, a decimal's or a uuid's, which an order past 64 bits ranks by their bytes.</summary>
    internal override bool Texts(int component) => typeof(TValue) == typeof(Int128) || typeof(TValue) == typeof(UInt128);

    /// <summary>A value of 128 bits, the highest byte first, a decimal's sign bit flipped: its order is its bytes'.</summary>
    internal override ReadOnlySpan<byte> TextOf(int group, int component, Span<byte> buffer)
    {
        TValue value = _keys[group];
        UInt128 bits = typeof(TValue) == typeof(Int128)
            ? (UInt128)Unsafe.As<TValue, Int128>(ref value) ^ (UInt128.One << 127)
            : typeof(TValue) == typeof(UInt128) ? Unsafe.As<TValue, UInt128>(ref value) : throw new NotSupportedException("These keys hold no value of 128 bits.");
        BinaryPrimitives.WriteUInt128BigEndian(buffer, bits);
        return buffer[..Unsafe.SizeOf<UInt128>()];
    }

    /// <summary>An integer as a key whose unsigned order is its order: its sign bit flipped, or its value when it has none.</summary>
    internal static ulong OrderKey(TValue value)
    {
        if (typeof(TValue) == typeof(long))
        {
            return (ulong)Unsafe.As<TValue, long>(ref value) ^ (1UL << 63);
        }

        if (typeof(TValue) == typeof(int))
        {
            return (uint)(Unsafe.As<TValue, int>(ref value) ^ int.MinValue);
        }

        if (typeof(TValue) == typeof(short))
        {
            return (ushort)(Unsafe.As<TValue, short>(ref value) ^ short.MinValue);
        }

        if (typeof(TValue) == typeof(sbyte))
        {
            return (byte)(Unsafe.As<TValue, sbyte>(ref value) ^ sbyte.MinValue);
        }

        if (typeof(TValue) == typeof(ulong))
        {
            return Unsafe.As<TValue, ulong>(ref value);
        }

        if (typeof(TValue) == typeof(uint))
        {
            return Unsafe.As<TValue, uint>(ref value);
        }

        return typeof(TValue) == typeof(ushort) ? Unsafe.As<TValue, ushort>(ref value) : Unsafe.As<TValue, byte>(ref value);
    }

    internal override void Keep(ReadOnlySpan<int> groups) => Keep(groups, room: 0);

    // Room for as many groups as the batch closed brought, beside those kept, and an eighth: a batch a few
    // groups fuller than the last grew the table in its middle, past the stream's first read. The same room
    // for every keep doubled a lane's table as the lane emptied it under its budget, and each cache of the
    // core's at its first flush.
    internal override void Carry(ReadOnlySpan<int> groups) => Keep(groups, Count + groups.Length + (Count / 8));

    private void Keep(ReadOnlySpan<int> groups, int room)
    {
        if (_numbered)
        {
            KeepNumbered(groups, room);
            return;
        }

        // The table of groups forgets every group's number, then learns the kept ones' new ones; a
        // value it holds is in no index. A span numbered whole is numbered as values come from then on.
        _unmet = -1;
        _ranked = 0;
        _account.Return(_metBits);
        _metBits = default;
        for (int g = 0; g < Count; g++)
        {
            if (g == _null || !DirectSlot(_keys[g], out ulong number))
            {
                continue;
            }

            // A value of a span numbered whole that no row met may lie in a page never allocated.
            int page = (int)(number >> PageBits);
            if (_pages![page] != Unmet)
            {
                SlabNumbers(_pages[page])[_pageStarts![page] + ((int)number & PageMask)] = -1;
            }
        }

        int nullGroup = -1;
        for (int i = 0; i < groups.Length; i++)
        {
            nullGroup = groups[i] == _null ? i : nullGroup;
            _keys[i] = _keys[groups[i]];
        }

        if (CanFollow && FollowsKept(groups.Length, nullGroup))
        {
            _index.Clear();
            _null = nullGroup;
            Count = groups.Length;
            Renumbered();
            return;
        }

        if (Compact)
        {
            _wide.Clear();
        }
        else
        {
            _index.Clear();
        }

        for (int i = 0; i < groups.Length; i++)
        {
            if (i == nullGroup)
            {
                continue;
            }

            if (DirectSlot(_keys[i], out ulong number))
            {
                // A span numbered whole with no table of groups had none of its pages.
                int page = (int)(number >> PageBits);
                byte[] slab = _pages![page];
                if (slab == Unmet)
                {
                    slab = Page(page);
                }

                SlabNumbers(slab)[_pageStarts![page] + ((int)number & PageMask)] = i;
            }
            else
            {
                Put(_keys[i], i);
            }
        }

        _null = nullGroup;
        Count = groups.Length;
        Renumbered();
        TryReserve(room);
    }

    /// <summary>Puts back in the index, cleared, the key of a group kept, as group <paramref name="group"/>: it takes no room.</summary>
    private void Put(TValue value, int group)
    {
        if (Compact)
        {
            _wide.Put(value, group);
        }
        else
        {
            _index.Put(value, group);
        }
    }

    /// <summary>Room for <paramref name="groups"/> groups in the index, if there is memory for it now.</summary>
    internal override void TryReserve(int groups)
    {
        if (Compact)
        {
            _wide.TryReserve(groups);
        }
        else
        {
            _index.TryReserve(groups);
        }
    }

    // Whether the groups are the numbers of a span numbered whole, in order, the groups past it after them,
    // and Met just listed those some row met: the keep that follows reads the table of groups once.
    private bool _numbered;

    /// <summary>
    /// The keep that follows <see cref="Met"/>: the groups kept, the numbers met in order then the groups
    /// past the span. A met number's entry in the table of groups is its rank among them, read in order,
    /// with no lookup; the keys move down, and those past the span are found again in the index.
    /// </summary>
    private void KeepNumbered(ReadOnlySpan<int> groups, int room)
    {
        _numbered = false;
        int span = (int)_span;
        int rank = 0;
        bool paged = _metBits.IsDefault;
        if (!paged)
        {
            // No table of groups to follow the keep: its pages are made from the kept groups, whose keys ascend, should a
            // value be looked up again. The groups past the span are the last ones, few.
            rank = groups.Length;
            while (rank > 0 && groups[rank - 1] >= span)
            {
                rank--;
            }

            _account.Return(_metBits);
            _metBits = default;
            _ranked = rank;
        }

        for (int at = 0; paged && at < _pages!.Length; at++)
        {
            byte[] slab = _pages[at];
            if (slab == Unmet)
            {
                continue;
            }

            int first = at << PageBits;
            Span<int> numbers = SlabNumbers(slab).Slice(_pageStarts![at], Math.Min(1 << PageBits, span - first));
            for (int n = 0; n < numbers.Length; n++)
            {
                if (numbers[n] >= 0)
                {
                    numbers[n] = rank++;
                }
            }
        }

        for (int i = 0; i < groups.Length; i++)
        {
            _keys[i] = _keys[groups[i]];
        }

        if (Compact)
        {
            _wide.Clear();
        }
        else
        {
            _index.Clear();
        }

        int nullGroup = -1;
        for (int i = rank; i < groups.Length; i++)
        {
            if (groups[i] == _null)
            {
                nullGroup = i;
            }
            else
            {
                Put(_keys[i], i);
            }
        }

        _null = nullGroup;
        Count = groups.Length;
        Renumbered();
        TryReserve(room);
    }

    internal override void MergeInto(GroupKeys target, ReadOnlySpan<int> groups, Span<int> map)
    {
        FixedKeys<TValue> into = (FixedKeys<TValue>)target;
        for (int i = 0; i < groups.Length; i++)
        {
            // A packet's groups lie all over the table, a miss of the caches each.
            if (i + MergedAhead < groups.Length)
            {
                AskFor(in _keys[groups[i + MergedAhead]]);
            }

            int g = groups[i];
            map[i] = g == _null ? into.NullGroup() : into.Lookup(_keys[g]);
        }

        MergeSeen(target);
    }

    internal override int EntryBytes => Unsafe.SizeOf<TValue>();

    internal override bool Spills => true;

    internal override void Hashes(ReadOnlySpan<int> groups, Span<ulong> hashes)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            hashes[i] = groups[i] == _null ? 0 : MergeHash.OfKey(_keys[groups[i]]);
        }
    }

    /// <summary>The null group's place among <paramref name="groups"/>, -1 for none, then every key, the null group's as the default value.</summary>
    internal override void WriteKeys(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        buffer.Write(_null < 0 ? -1 : groups.IndexOf(_null));
        Span<byte> keys = buffer.Take(groups.Length * Unsafe.SizeOf<TValue>());
        for (int i = 0; i < groups.Length; i++)
        {
            MemoryMarshal.Write(keys[(i * Unsafe.SizeOf<TValue>())..], in _keys[groups[i]]);
        }
    }

    internal override void ReadKeys(ref SpillReader reader, Span<int> groups)
    {
        int nullAt = reader.Read<int>();
        for (int i = 0; i < groups.Length; i++)
        {
            TValue key = reader.Read<TValue>();
            groups[i] = i == nullAt ? NullGroup() : Lookup(key);
        }
    }

    internal override GroupKeys ForSpill(TableArrays? account) => new FixedKeys<TValue>(_shape, sorted: false, probeAhead: _probeAhead, account: account);

    /// <summary>How far ahead of the group being merged a merge asks the caches for a key.</summary>
    private const int MergedAhead = 24;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe void AskFor(ref readonly TValue key)
    {
        if (Sse.IsSupported)
        {
            Sse.Prefetch0(Unsafe.AsPointer(ref Unsafe.AsRef(in key)));
        }
    }

    internal override int MetGroups => _unmet >= 0 ? Count - _unmet : Count;

    internal override void PacketsOf(ReadOnlySpan<int> groups, Packets into, Span<int> packets)
    {
        if (into.Runs is not { } runs)
        {
            base.PacketsOf(groups, into, packets);
            return;
        }

        for (int i = 0; i < groups.Length; i++)
        {
            ulong number = groups[i] == _null ? ulong.MaxValue : (ulong)(Integer(_keys[groups[i]]) - runs.Least);
            packets[i] = runs.RunOf(number);
        }
    }

    internal override int MetIn(ValueRuns runs, int packet, ref ScratchBlock<int> groups)
    {
        if (_unmet < 0)
        {
            return -1;
        }

        // The numbers are the values less the least, the runs' too; past the span, whatever came as it came.
        int span = (int)_span;
        (int from, int to) = packet == runs.Count - 1 ? (span, Count) : (packet << runs.Shift, (int)Math.Min(span, (packet + 1L) << runs.Shift));
        Scratch.Grow(ref groups, Math.Max(1, to - from));
        Span<int> met = groups.AsSpan(0, to - from);
        int count = 0;
        if (from >= span)
        {
            for (int group = from; group < to; group++)
            {
                met[count++] = group;
            }
        }
        else if (!_metBits.IsDefault)
        {
            for (int w = from >> 6; w < (to + 63) >> 6; w++)
            {
                for (ulong word = _metBits[w]; word != 0; word &= word - 1)
                {
                    met[count++] = (w << 6) + BitOperations.TrailingZeroCount(word);
                }
            }
        }
        else
        {
            for (int number = from; number < to; number++)
            {
                byte[] slab = _pages![number >> PageBits];
                if (slab == Unmet)
                {
                    number |= PageMask;
                    continue;
                }

                if (SlabNumbers(slab)[_pageStarts![number >> PageBits] + (number & PageMask)] >= 0)
                {
                    met[count++] = number;
                }
            }
        }

        return count;
    }

    internal override void RunsOf(CanonicalArena arena, int node, ValueRuns into, Span<ushort> runs)
    {
        ReadOnlySpan<TValue> values = FixedReader.Values(arena, node, _shape.Kind, ref _values, out ReadOnlySpan<ulong> valid);
        values = values[..runs.Length];
        long least = into.Least;
        ulong span = into.Span;
        int shift = into.Shift;
        ushort past = (ushort)(into.Count - 1);
        for (int row = 0; row < values.Length; row++)
        {
            ulong number = (ulong)(Integer(values[row]) - least);
            runs[row] = number < span ? (ushort)(number >> shift) : past;
        }

        for (int row = 0; !valid.IsEmpty && row < runs.Length; row++)
        {
            runs[row] = StorageValues.IsValid(valid, row) ? runs[row] : past;
        }
    }

    internal override GroupKeys ForRun(ValueRuns runs, int packet, TableArrays? account)
    {
        if (packet == runs.Count - 1)
        {
            return ForSpill(account);
        }

        long least = runs.Least + ((long)packet << runs.Shift);
        KeyBounds bounds = new KeyBounds(least, least + (long)Math.Min((1UL << runs.Shift) - 1, runs.Span - 1 - ((ulong)packet << runs.Shift)));
        return new FixedKeys<TValue>(_shape, sorted: false, bounds, _probeAhead, rows: 1L << runs.Shift, account: account);
    }

    /// <summary>The group of a number in a span numbered whole with no table of groups: the number itself, its bit set, counted met the first time.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int MeetBit(ulong number)
    {
        ref ulong word = ref _metBits[(int)(number >> 6)];
        _unmet -= (int)((~word >> (int)number) & 1);
        word |= 1UL << (int)number;
        return (int)number;
    }

    /// <summary>Sets the bits of a chunk's groups, from row <paramref name="start"/>: a null's and a value's past the bounds are left to the lookup.</summary>
    private void MeetBits(ReadOnlySpan<int> groups, ReadOnlySpan<ulong> validity, int start)
    {
        ref ulong bits = ref _metBits.GetReference();
        int met = 0;
        for (int i = 0; i < groups.Length; i++)
        {
            int number = groups[i];
            if (number < 0 || !StorageValues.IsValid(validity, start + i))
            {
                continue;
            }

            ref ulong word = ref Unsafe.Add(ref bits, (nint)((uint)number >> 6));
            met += (int)((~word >> number) & 1);
            word |= 1UL << number;
        }

        _unmet -= met;
    }

    internal override int CompareKeys(GroupKeys other, int a, int b, int component)
    {
        FixedKeys<TValue> right = (FixedKeys<TValue>)other;
        bool leftNull = a == _null;
        bool rightNull = b == right._null;
        if (leftNull || rightNull)
        {
            return leftNull == rightNull ? 0 : leftNull ? 1 : -1;
        }

        return _keys[a].CompareTo(right._keys[b]);
    }

    internal override Func<int, T> Reader<T>(int component)
    {
        ColumnShape shape = _shape;
        return group => group == _null ? default! : StorageValues.ToClr<TValue, T>(_keys[group], shape);
    }

    internal override void Append(int component, ColumnStore store, ReadOnlySpan<int> groups)
    {
        Block<TValue> keys = _keys;
        int nullGroup = _null;
        StorageKind kind = _shape.Kind;
        if (kind is StorageKind.Primitive or StorageKind.ShortDecimal && store.Leaf is FixedStore leaf && leaf.Width == Unsafe.SizeOf<TValue>())
        {
            // Into the values at once up to the null group, then one at a time from it: a call a value
            // took a group by's output six cycles a key (db-benchmark's q10, its tuples).
            Span<TValue> into = leaf.GetSpan<TValue>(groups.Length);
            int done = 0;
            for (; done < groups.Length; done++)
            {
                int group = groups[done];
                if (group == nullGroup)
                {
                    break;
                }

                into[done] = keys[group];
            }

            leaf.Advance(done);
            foreach (int group in groups[done..])
            {
                if (group == nullGroup)
                {
                    KeyStores.AppendNull(store);
                }
                else
                {
                    leaf.Append(keys[group]);
                }
            }

            return;
        }

        foreach (int group in groups)
        {
            if (group == nullGroup)
            {
                KeyStores.AppendNull(store);
            }
            else
            {
                KeyStores.AppendFixed(store, keys[group], kind);
            }
        }
    }

    /// <summary>The rows of a sorted column as runs of one key: one comparison per row, one lookup per run.</summary>
    private void Runs(ReadOnlySpan<TValue> values, ReadOnlySpan<ulong> validity, int rows, ReadOnlySpan<ulong> selection, GroupRanges ranges)
    {
        int start = 0;
        for (int row = 1; row <= rows; row++)
        {
            if (row < rows && SameKey(values, validity, start, row))
            {
                continue;
            }

            if (RowMasks.Count(selection, start, row) > 0)
            {
                ranges.Add(start, row, StorageValues.IsValid(validity, start) ? Lookup(values[start]) : NullGroup());
            }

            start = row;
        }
    }

    /// <summary>The rows whose values tell whether the runs of a block are short, and the runs among them from which they are.</summary>
    private const int JudgedRun = 64;

    private const int ManyRuns = 16;

    /// <summary>The rows whose groups are found together: their values and their groups in the first level of cache.</summary>
    private const int Followed = 1_024;

    /// <summary>Whether <paramref name="values"/>, of a sorted column, start with runs of four rows or fewer: a group a row then costs less than a range a run.</summary>
    private static bool ShortRuns(ReadOnlySpan<TValue> values)
    {
        int judged = Math.Min(values.Length, JudgedRun);
        int runs = 1;
        for (int i = 1; i < judged; i++)
        {
            runs += values[i].Equals(values[i - 1]) ? 0 : 1;
        }

        return runs >= ManyRuns;
    }

    /// <summary>
    /// The group of each of <paramref name="values"/>, a sorted column's, none of them null: those of a window each greater
    /// than the one before it, the first than every key, are groups in their order, their keys copied at once.
    /// </summary>
    private void FollowAll(ReadOnlySpan<TValue> values, Span<int> groups)
    {
        for (int start = 0; start < values.Length; start += Followed)
        {
            ReadOnlySpan<TValue> window = values[start..Math.Min(values.Length, start + Followed)];
            Span<int> into = groups.Slice(start, window.Length);
            if (Extends(window[0]) && Rises(window))
            {
                Append(window, into);
                continue;
            }

            int group = Lookup(window[0]);
            into[0] = group;
            for (int i = 1; i < window.Length; i++)
            {
                group = window[i].Equals(window[i - 1]) ? group : Lookup(window[i]);
                into[i] = group;
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="value"/> is greater than every key, the run's groups being the last ones, or none made: its
    /// group is the next. No key is apart from the run then, which would be numbered after it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool Extends(TValue value) =>
        _follows && (_runEnd == _run || (_runEnd == Count && value.CompareTo(_keys[_runEnd - 1]) > 0));

    /// <summary>Whether each of <paramref name="values"/> is greater than the one before it.</summary>
    private static bool Rises(ReadOnlySpan<TValue> values)
    {
        int i = 1;
        if (Vector.IsHardwareAccelerated && Vector<TValue>.IsSupported)
        {
            ref TValue first = ref MemoryMarshal.GetReference(values);
            for (; i <= values.Length - Vector<TValue>.Count; i += Vector<TValue>.Count)
            {
                if (!Vector.GreaterThanAll(Vector.LoadUnsafe(ref first, (nuint)i), Vector.LoadUnsafe(ref first, (nuint)(i - 1))))
                {
                    return false;
                }
            }
        }

        for (; i < values.Length; i++)
        {
            if (values[i].CompareTo(values[i - 1]) <= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Makes a group of each of <paramref name="values"/>, which extend the run, in their order.</summary>
    private void Append(ReadOnlySpan<TValue> values, Span<int> groups)
    {
        while (_keys.Length - Count < values.Length)
        {
            Grow(_keys.IsDefault ? Math.Max(FirstKeys, (int)BitOperations.RoundUpToPowerOf2((uint)values.Length)) : Doubled(_keys.Length));
        }

        _run = _runEnd == _run ? Count : _run;
        values.CopyTo(_keys.AsSpan(Count));
        Compute.Progression.Fill(groups, Count, 1);
        Count += values.Length;
        _runEnd = Count;
    }

    /// <summary>
    /// The group of <paramref name="value"/> on a sorted column: the run's last, the next when it is greater, and any other
    /// found in the run by bisection, or in the index of those apart. The keys apart past a few, as a merge of ranges in no
    /// order brings, every group goes to the index, where a bisection a value would cost more.
    /// </summary>
    private int Follow(TValue value)
    {
        // Room for the key first: refused, neither the run nor the index has it.
        Fit();
        if (Extends(value))
        {
            _run = _runEnd == _run ? Count : _run;
            _runEnd = Count + 1;
            return Add(value);
        }

        if (_runEnd > _run)
        {
            if (value.Equals(_keys[_runEnd - 1]))
            {
                return _runEnd - 1;
            }

            int at = _keys.AsSpan(_run, _runEnd - _run).BinarySearch(value);
            if (at >= 0)
            {
                return _run + at;
            }
        }

        int group = GetOrAdd(value, Count);
        if (group == Count)
        {
            Add(value);
            if (++_apart > MostApart)
            {
                Place();
            }
        }

        return group;
    }

    /// <summary>The groups apart from the run past which every group goes to the index.</summary>
    private const int MostApart = 64;

    /// <summary>Puts the run's groups in the index, which finds every group from now on.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Place()
    {
        // Refused room halfway, the run goes on being followed, and those of its keys the index has are found in the run.
        _index.Reserve(Count);
        for (int g = _run; g < _runEnd; g++)
        {
            GetOrAdd(_keys[g], g);
        }

        _follows = false;
        Forget();
    }

    /// <summary>No run, nor group apart from one.</summary>
    private void Forget() => (_run, _runEnd, _apart) = (0, 0, 0);

    /// <summary>
    /// Takes up following the <paramref name="count"/> groups a keep left, the null's <paramref name="nullGroup"/> or -1:
    /// whether their keys ascend, the null first or last, and stay out of the index.
    /// </summary>
    private bool FollowsKept(int count, int nullGroup)
    {
        Forget();
        int from = nullGroup == 0 ? 1 : 0;
        int to = nullGroup > 0 && nullGroup == count - 1 ? count - 1 : count;
        _follows = CanFollow && (nullGroup < from || nullGroup >= to) && (to - from < 2 || Rises(_keys.AsSpan(from, to - from)));
        if (_follows)
        {
            (_run, _runEnd) = (from, Math.Max(from, to));
        }

        return _follows;
    }

    private static bool SameKey(ReadOnlySpan<TValue> values, ReadOnlySpan<ulong> validity, int left, int right)
    {
        if (validity.IsEmpty)
        {
            return values[left].Equals(values[right]);
        }

        bool leftValid = StorageValues.IsValid(validity, left);
        return leftValid == StorageValues.IsValid(validity, right) && (!leftValid || values[left].Equals(values[right]));
    }

    /// <summary>The group of <paramref name="value"/>, numbered as it first comes.</summary>
    internal int Lookup(TValue value)
    {
        if (_follows)
        {
            return Follow(value);
        }

        if (DirectSlot(value, out ulong number))
        {
            return Numbered(value, number);
        }

        // Room for the key before the index learns it: refused, it would find a group that is not.
        Fit();
        int group = GetOrAdd(value, Count);
        if (group == Count)
        {
            Add(value);
            if (Wide && !_compact && Count > CompactFrom)
            {
                Condense();
            }
        }

        return group;
    }

    /// <summary>The group of the null key, numbered as it first comes.</summary>
    internal int NullGroup()
    {
        if (_null < 0)
        {
            _null = Add(default);
        }

        return _null;
    }

    /// <summary>The key of group <paramref name="group"/>; the null group's is the default value.</summary>
    internal TValue KeyAt(int group) => _keys[group];

    /// <summary>The key of <paramref name="group"/> where it lies: a wide one read in place rather than copied.</summary>
    internal ref readonly TValue KeyRef(int group) => ref _keys[group];

    internal override bool Ascending(int from, int to)
    {
        if (to - from < 2)
        {
            return false;
        }

        for (int g = from + 1; g < to; g++)
        {
            if (_keys[g].CompareTo(_keys[g - 1]) <= 0)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Room for one key more.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Fit()
    {
        if (Count == _keys.Length)
        {
            Grow(Count == 0 ? FirstKeys : Doubled(Count));
        }
    }

    private int Add(TValue value)
    {
        Fit();
        _keys[Count] = value;
        return Count++;
    }
}

/// <summary>A key of one text or binary column, in a byte table, and a group for null.</summary>
internal sealed class BytesKeys : GroupKeys
{
    private readonly ColumnShape _shape;
    private readonly bool _sorted;

    // A group is the table's entry of its key; the null group an entry no key finds.
    private readonly ByteKeyTable _table;
    private int _null = -1;

    /// <param name="shape">The key's column.</param>
    /// <param name="sorted">Whether the statistics say the column is sorted.</param>
    /// <param name="account">The lane's account the table grows from, under its query's memory; null for a table nothing counts.</param>
    internal BytesKeys(ColumnShape shape, bool sorted, TableArrays? account = null)
    {
        _shape = shape;
        _sorted = sorted;
        _table = new ByteKeyTable(account);
    }

    internal override bool Assign(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups, GroupRanges ranges)
    {
        int node = nodes[0];
        ColumnEncoding encoding = EncodedForms.EncodingOf(arena, node);
        Saw(encoding);
        switch (encoding)
        {
            case ColumnEncoding.Constant:
            {
                ValidityKind uniform = arena.RecordRef(node).Validity.Kind;
                if (uniform is ValidityKind.NonNullable or ValidityKind.AllValid or ValidityKind.AllInvalid)
                {
                    ranges.Add(0, rows, uniform == ValidityKind.AllInvalid ? NullGroup() : Lookup(BytesBlock.Constant(arena, node)));
                    return true;
                }

                break;
            }

            case ColumnEncoding.RunEnd:
            {
                if (ArenaWords.NullCount(arena, node) > 0)
                {
                    break;
                }

                int runs = EncodedForms.RunEnd(arena, node, out ReadOnlySpan<uint> ends);
                BytesBlock values = BytesBlock.Canonical(arena, runs, out ReadOnlySpan<ulong> valid);
                int runStart = 0;
                for (int r = 0; r < ends.Length && runStart < rows; r++)
                {
                    int runEnd = Math.Min((int)ends[r], rows);
                    if (RowMasks.Count(selection, runStart, runEnd) > 0)
                    {
                        ranges.Add(runStart, runEnd, StorageValues.IsValid(valid, r) ? Lookup(values[r]) : NullGroup());
                    }

                    runStart = runEnd;
                }

                return true;
            }

            case ColumnEncoding.Dictionary:
            {
                int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
                BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
                ReadOnlySpan<ulong> present = ArenaWords.Validity(arena, node);
                Span<int> codeGroups = CodeGroups(arena, entries, dictionary.Length);
                CodeWalk walk = new CodeWalk(codes, codeGroups, present, selection, rows, rowGroups);
                while (walk.Next(_null, out int start, out int end))
                {
                    RowCursor cursor = new RowCursor(selection, start, end);
                    while (cursor.Next(out int row))
                    {
                        if (!StorageValues.IsValid(present, row))
                        {
                            rowGroups[row] = NullGroup();
                            continue;
                        }

                        int code = (int)codes[row];
                        int group = codeGroups[code];
                        if (group < 0)
                        {
                            group = codeGroups[code] = StorageValues.IsValid(valid, code) ? Lookup(dictionary[code]) : NullGroup();
                        }

                        rowGroups[row] = group;
                    }
                }

                return false;
            }

            default:
                break;
        }

        BytesBlock canonical = BytesBlock.Canonical(arena, node, out ReadOnlySpan<ulong> validity);
        if (_sorted)
        {
            int start = 0;
            for (int row = 1; row <= rows; row++)
            {
                if (row < rows && SameKey(canonical, validity, start, row))
                {
                    continue;
                }

                if (RowMasks.Count(selection, start, row) > 0)
                {
                    ranges.Add(start, row, StorageValues.IsValid(validity, start) ? Lookup(canonical[start]) : NullGroup());
                }

                start = row;
            }

            return true;
        }

        if (selection.IsEmpty && !_table.Reseeded)
        {
            Chunked(canonical, validity, rows, rowGroups);
            return false;
        }

        if (!_table.Reseeded)
        {
            Gathered(canonical, validity, selection, rows, rowGroups);
            return false;
        }

        RowCursor selected = new RowCursor(selection, 0, rows);
        int lastRow = -1;
        int lastGroup = -1;
        while (selected.Next(out int row))
        {
            if (!StorageValues.IsValid(validity, row))
            {
                rowGroups[row] = NullGroup();
                continue;
            }

            ReadOnlySpan<byte> value = canonical[row];
            if (lastRow < 0 || !value.SequenceEqual(canonical[lastRow]))
            {
                lastGroup = Lookup(value);
            }

            lastRow = row;
            rowGroups[row] = lastGroup;
        }

        return false;
    }

    internal override bool TryMeet(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection)
    {
        int node = nodes[0];
        if (EncodedForms.EncodingOf(arena, node) != ColumnEncoding.Dictionary)
        {
            return false;
        }

        Saw(ColumnEncoding.Dictionary);
        int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
        BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> valid);
        ReadOnlySpan<ulong> present = ArenaWords.Validity(arena, node);
        Span<int> codeGroups = CodeGroups(arena, entries, dictionary.Length);
        int left = codeGroups.Count(-1);
        int row = -1;
        while ((left > 0 || (_null < 0 && !present.IsEmpty)) && (row = NextUnmet(codes, codeGroups, present, _null < 0, selection, row + 1, rows)) >= 0)
        {
            if (!StorageValues.IsValid(present, row))
            {
                NullGroup();
                continue;
            }

            int code = (int)codes[row];
            codeGroups[code] = StorageValues.IsValid(valid, code) ? Lookup(dictionary[code]) : NullGroup();
            left--;
        }

        return true;
    }

    internal override GroupKeys Fresh() => new BytesKeys(_shape, _sorted);

    internal override long Footprint => _table.Footprint;

    /// <summary>The table's pages and arrays back to the account: left to the collector, every query took a lane's keys new.</summary>
    internal override void Release()
    {
        _table.Release();
        _null = -1;
        Count = 0;
        ReleaseCodes();
    }

    internal override int NullNumber => _null;

    internal override bool Orders(int component) => true;

    internal override int CompareKeys(int a, int b, int component) => Compare(a, b);

    internal override bool Texts(int component) => true;

    internal override ReadOnlySpan<byte> TextOf(int group, int component, Span<byte> buffer) => _table.KeyOf(group);

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        // The kept groups ascend, and are the entries the table keeps, the null group's with them.
        int nullGroup = groups.IndexOf(_null);
        _table.Retain(groups);
        _null = _null < 0 ? -1 : nullGroup;
        Count = groups.Length;
        Renumbered();
    }

    internal override void MergeInto(GroupKeys target, ReadOnlySpan<int> groups, Span<int> map)
    {
        // The null group in its turn, the keys before it and after it by their table's.
        BytesKeys into = (BytesKeys)target;
        int nullAt = _null < 0 ? -1 : groups.IndexOf(_null);
        if (nullAt >= 0)
        {
            into._table.GetOrAddMany(_table, groups[..nullAt], map);
            map[nullAt] = into.NullGroup();
        }

        into._table.GetOrAddMany(_table, groups[(nullAt + 1)..], map[(nullAt + 1)..]);
        into.Count = into._table.Count;
        MergeSeen(target);
    }

    /// <summary>The hash of group <paramref name="group"/>'s key under <see cref="MergeHash.Seed"/>: the table's, unless it took a seed of its own.</summary>
    private ulong HashOf(int group) => _table.Reseeded ? MergeHash.Of(_table.KeyOf(group), MergeHash.Seed) : _table.HashOf(group);

    internal override bool Spills => true;

    internal override GroupKeys ForSpill(TableArrays? account) => new BytesKeys(_shape, sorted: false, account);

    internal override void Hashes(ReadOnlySpan<int> groups, Span<ulong> hashes)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            hashes[i] = groups[i] == _null ? 0 : HashOf(groups[i]);
        }
    }

    /// <summary>The null group's place among <paramref name="groups"/>, -1 for none, then each other key's hash and bytes: read back, no text is hashed again.</summary>
    internal override void WriteKeys(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        buffer.Write(_null < 0 ? -1 : groups.IndexOf(_null));
        foreach (int group in groups)
        {
            if (group != _null)
            {
                buffer.Write(HashOf(group));
                buffer.WriteBytes(_table.KeyOf(group));
            }
        }
    }

    internal override void ReadKeys(ref SpillReader reader, Span<int> groups)
    {
        int nullAt = reader.Read<int>();
        for (int i = 0; i < groups.Length; i++)
        {
            if (i == nullAt)
            {
                groups[i] = NullGroup();
                continue;
            }

            ulong hash = reader.Read<ulong>();
            groups[i] = Lookup(reader.Bytes(), hash);
        }
    }

    internal override int CompareKeys(GroupKeys other, int a, int b, int component)
    {
        BytesKeys right = (BytesKeys)other;
        bool leftNull = a == _null;
        bool rightNull = b == right._null;
        if (leftNull || rightNull)
        {
            return leftNull == rightNull ? 0 : leftNull ? 1 : -1;
        }

        return _table.KeyOf(a).SequenceCompareTo(right._table.KeyOf(b));
    }

    internal override Func<int, T> Reader<T>(int component)
    {
        ColumnShape shape = _shape;
        return group => group == _null ? default! : StorageValues.BytesToClr<T>(_table.KeyOf(group), shape);
    }

    internal override void Append(int component, ColumnStore store, ReadOnlySpan<int> groups)
    {
        // The keys came from the column the reader checked as it decoded it: no text function makes a key
        // yet (16-queries.md §3), and one that would must check what it makes.
        VarBinStore leaf = (VarBinStore)store.Leaf;
        foreach (int group in groups)
        {
            if (group == _null)
            {
                KeyStores.AppendNull(store);
            }
            else
            {
                leaf.AppendValidated(_table.KeyOf(group));
            }
        }
    }

    private int Compare(int a, int b)
    {
        if (a == _null || b == _null)
        {
            return a == b ? 0 : a == _null ? 1 : -1;
        }

        return _table.KeyOf(a).SequenceCompareTo(_table.KeyOf(b));
    }

    private static bool SameKey(BytesBlock values, ReadOnlySpan<ulong> validity, int left, int right)
    {
        bool leftValid = StorageValues.IsValid(validity, left);
        return leftValid == StorageValues.IsValid(validity, right) && (!leftValid || values[left].SequenceEqual(values[right]));
    }

    /// <summary>The group of <paramref name="value"/>, its entry in the table, numbered as it first comes.</summary>
    internal int Lookup(ReadOnlySpan<byte> value) => Lookup(value, MergeHash.Of(value, MergeHash.Seed));

    /// <summary>The bytes of group <paramref name="group"/>'s key; none for the null group.</summary>
    internal ReadOnlySpan<byte> KeyOf(int group) => _table.KeyOf(group);

    /// <summary>As <see cref="Lookup(ReadOnlySpan{byte})"/>, the value's hash under <see cref="MergeHash.Seed"/> known.</summary>
    internal int Lookup(ReadOnlySpan<byte> value, ulong hash)
    {
        int group = _table.GetOrAdd(value, hash, out bool added);
        if (added)
        {
            Count = _table.Count;
        }

        return group;
    }

    /// <summary>The rows <see cref="Chunked"/> takes at a time: their hashes and numbers on the stack.</summary>
    private const int TextChunk = 256;

    /// <summary>
    /// Every row's group, <see cref="TextChunk"/> rows at a time: their
    /// hashes, then each found where its home slot holds it, the table read with no row waiting on
    /// another (<see cref="ByteKeyTable.FindAtHome(ReadOnlySpan{ulong}, BytesBlock, int, ReadOnlySpan{ulong}, Span{int})"/>); then, in their order, the rows left through the
    /// whole lookup, their hashes known, which numbers a key as it first comes.
    /// </summary>
    [SkipLocalsInit]
    private void Chunked(BytesBlock canonical, ReadOnlySpan<ulong> validity, int rows, Block<int> rowGroups)
    {
        Span<ulong> hashes = stackalloc ulong[TextChunk];
        Span<int> found = stackalloc int[TextChunk];
        ulong seed = MergeHash.Seed;
        for (int start = 0; start < rows; start += TextChunk)
        {
            int count = Math.Min(TextChunk, rows - start);
            Span<ulong> chunk = hashes[..count];
            for (int i = 0; i < count; i++)
            {
                int row = start + i;
                chunk[i] = StorageValues.IsValid(validity, row) ? MergeHash.Of(canonical[row], seed) : 0;
            }

            _table.FindAtHome(chunk, canonical, start, validity, found);
            for (int i = 0; i < count; i++)
            {
                int row = start + i;
                rowGroups[row] = found[i] >= 0 ? found[i]
                    : StorageValues.IsValid(validity, row) ? Lookup(canonical[row], chunk[i])
                    : NullGroup();
            }
        }
    }

    /// <summary>
    /// <see cref="Chunked"/> of the rows <paramref name="selection"/> keeps: their indices gathered a chunk at a time, a
    /// null's group given at once, the others hashed and their homes probed together, where each kept row was hashed and
    /// probed alone, its slot a miss its lookup waited on.
    /// </summary>
    [SkipLocalsInit]
    private void Gathered(BytesBlock canonical, ReadOnlySpan<ulong> validity, ReadOnlySpan<ulong> selection, int rows, Block<int> rowGroups)
    {
        Span<int> gathered = stackalloc int[TextChunk];
        Span<ulong> hashes = stackalloc ulong[TextChunk];
        Span<int> found = stackalloc int[TextChunk];
        ulong seed = MergeHash.Seed;
        RowCursor selected = new RowCursor(selection, 0, rows);
        bool more = true;
        while (more)
        {
            int count = 0;
            while (count < TextChunk && (more = selected.Next(out int row)))
            {
                if (!StorageValues.IsValid(validity, row))
                {
                    rowGroups[row] = NullGroup();
                    continue;
                }

                gathered[count] = row;
                hashes[count] = MergeHash.Of(canonical[row], seed);
                count++;
            }

            if (count == 0)
            {
                continue;
            }

            _table.FindAtHome(hashes[..count], canonical, gathered[..count], found);
            for (int i = 0; i < count; i++)
            {
                int row = gathered[i];
                rowGroups[row] = found[i] >= 0 ? found[i] : Lookup(canonical[row], hashes[i]);
            }
        }
    }

    /// <summary>The group of the null key, numbered as it first comes.</summary>
    internal int NullGroup()
    {
        if (_null < 0)
        {
            _null = _table.AddDetached();
            Count = _table.Count;
        }

        return _null;
    }
}

/// <summary>A key of one boolean column: at most false, true and null.</summary>
internal sealed class BoolKeys : GroupKeys
{
    private readonly ColumnShape _shape;
    private readonly int[] _groups = [-1, -1, -1];
    private readonly byte[] _keyOf = new byte[3];
    private ScratchBlock<ulong> _bits;
    private ScratchBlock<ulong> _validity;

    internal BoolKeys(ColumnShape shape) => _shape = shape;

    /// <summary>The words a batch read, back to the pool.</summary>
    internal override void Release()
    {
        Scratch.Return(ref _bits);
        Scratch.Return(ref _validity);
    }

    internal override bool Assign(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups, GroupRanges ranges)
    {
        int node = nodes[0];
        Saw(EncodedForms.EncodingOf(arena, node));
        ReadOnlySpan<ulong> bits = BoolWords.Values(arena, ref node, ref _bits);
        ReadOnlySpan<ulong> validity = BoolWords.Validity(arena, node, ref _validity);
        RowCursor cursor = new RowCursor(selection, 0, rows);
        while (cursor.Next(out int row))
        {
            int key = !StorageValues.IsValid(validity, row) ? 2 : ((bits[row >> 6] >> (row & 63)) & 1) != 0 ? 1 : 0;
            rowGroups[row] = GroupOf(key);
        }

        return false;
    }

    internal override GroupKeys Fresh() => new BoolKeys(_shape);

    /// <summary>Three groups at most; the words a batch reads.</summary>
    internal override long Footprint => (long)(_bits.Length + _validity.Length) * sizeof(ulong);

    internal override int NullNumber => _groups[2];

    internal override bool Orders(int component) => true;

    /// <summary>False, true, then null: the order of their codes.</summary>
    internal override int CompareKeys(int a, int b, int component) => _keyOf[a].CompareTo(_keyOf[b]);

    /// <summary>The codes themselves.</summary>
    internal override bool TryOrderKeys(ReadOnlySpan<int> groups, int component, Span<ulong> into, out bool nulls)
    {
        nulls = false;
        for (int i = 0; i < groups.Length; i++)
        {
            into[i] = _keyOf[groups[i]];
        }

        return true;
    }

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        _groups.AsSpan().Fill(-1);
        for (int i = 0; i < groups.Length; i++)
        {
            _keyOf[i] = _keyOf[groups[i]];
            _groups[_keyOf[i]] = i;
        }

        Count = groups.Length;
    }

    internal override void MergeInto(GroupKeys target, ReadOnlySpan<int> groups, Span<int> map)
    {
        BoolKeys into = (BoolKeys)target;
        for (int i = 0; i < groups.Length; i++)
        {
            map[i] = into.GroupOf(_keyOf[groups[i]]);
        }

        MergeSeen(target);
    }

    internal override bool Spills => true;

    internal override void Hashes(ReadOnlySpan<int> groups, Span<ulong> hashes)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            int key = _keyOf[groups[i]];
            hashes[i] = key == 2 ? 0 : MergeHash.Of((ulong)key + 1UL, MergeHash.Seed);
        }
    }

    /// <summary>Each key's code: 0 for false, 1 for true, 2 for null.</summary>
    internal override void WriteKeys(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        foreach (int group in groups)
        {
            buffer.Write(_keyOf[group]);
        }
    }

    internal override void ReadKeys(ref SpillReader reader, Span<int> groups)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            groups[i] = GroupOf(reader.Read<byte>());
        }
    }

    internal override int CompareKeys(GroupKeys other, int a, int b, int component) => _keyOf[a].CompareTo(((BoolKeys)other)._keyOf[b]);

    internal override Func<int, T> Reader<T>(int component)
    {
        ColumnShape shape = _shape;
        return group => _keyOf[group] == 2 ? default! : StorageValues.BoolToClr<T>(_keyOf[group] == 1, shape);
    }

    internal override void Append(int component, ColumnStore store, ReadOnlySpan<int> groups)
    {
        BoolStore leaf = (BoolStore)store.Leaf;
        foreach (int group in groups)
        {
            byte key = _keyOf[group];
            if (key == 2)
            {
                KeyStores.AppendNull(store);
            }
            else
            {
                leaf.Append(key == 1);
            }
        }
    }

    /// <summary>The group of false (0), true (1) or null (2).</summary>
    private int GroupOf(int key)
    {
        if (_groups[key] < 0)
        {
            _groups[key] = Count;
            _keyOf[Count] = (byte)key;
            Count++;
        }

        return _groups[key];
    }
}
