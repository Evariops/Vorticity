using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Paging;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>One column of one batch, as an aggregate is handed it.</summary>
internal readonly ref struct BatchInput
{
    internal BatchInput(
        long batch, CanonicalArena arena, int node, int rows, ReadOnlySpan<ulong> selection, long startRow = 0, bool settled = true, int orderNode = -1, int piece = 0)
        : this(batch, arena, node, rows, selection, startRow, 0, rows, settled, orderNode, piece)
    {
    }

    private BatchInput(
        long batch, CanonicalArena arena, int node, int rows, ReadOnlySpan<ulong> selection, long startRow, int start, int end, bool settled, int orderNode, int piece)
    {
        Batch = batch;
        Arena = arena;
        Node = node;
        Rows = rows;
        Selection = selection;
        StartRow = startRow;
        Start = start;
        End = end;
        Settled = settled;
        OrderNode = orderNode;
        Piece = piece;
    }

    /// <summary>The node of the column an aggregate over an order takes its points in the order of; -1 for any other aggregate.</summary>
    internal int OrderNode { get; }

    /// <summary>
    /// The piece of the source the batch belongs to: the number of the range its lane took from the queue, the same for
    /// every batch of one range, 0 for a pass read as one stream. A lane takes its ranges in order, so that two batches of
    /// pieces that follow each other lie side by side in the source, with no row read elsewhere between them.
    /// </summary>
    internal int Piece { get; }

    /// <summary>
    /// Whether the partition's groups have each seen many rows, their extremes moved rarely: a slot then
    /// folds with a branch on the value, which predicts, rather than <see cref="IValueOp{TValue,TState}.AddSelected"/>.
    /// </summary>
    internal bool Settled { get; }

    /// <summary>
    /// The first row of the window <see cref="AggregateSlot.StepRows"/> folds, 0 for the batch: a
    /// window of rows whose states, keys and values every slot reads while they are in the first
    /// level of cache.
    /// </summary>
    internal int Start { get; }

    /// <summary>The row past the window <see cref="AggregateSlot.StepRows"/> folds, <see cref="Rows"/> for the batch.</summary>
    internal int End { get; }

    /// <summary>The same column, the rows of [<paramref name="start"/>, <paramref name="end"/>) folded alone.</summary>
    internal BatchInput Window(int start, int end) => new BatchInput(Batch, Arena, Node, Rows, Selection, StartRow, start, end, Settled, OrderNode, Piece);

    /// <summary>The source's row the batch's first row is: what a chosen row is kept as, its position.</summary>
    internal long StartRow { get; }

    /// <summary>The batch's number in its partition, from 1: what a slot keys its per-batch work on.</summary>
    internal long Batch { get; }

    internal CanonicalArena Arena { get; }

    /// <summary>The column's node, its storage when it is an extension; -1 for an aggregate that reads no column.</summary>
    internal int Node { get; }

    internal int Rows { get; }

    /// <summary>The rows the scan kept; empty when it kept every row.</summary>
    internal ReadOnlySpan<ulong> Selection { get; }
}

/// <summary>
/// One aggregate of one partition of a scan: a state per group, stepped a block at a time, merged
/// with the same aggregate of the other partitions at the end.
/// </summary>
internal abstract class AggregateSlot
{
    /// <summary>Makes room for groups up to <paramref name="groups"/>, each seeded.</summary>
    internal abstract void EnsureGroups(int groups);

    /// <summary>Folds the selected rows of [<paramref name="start"/>, <paramref name="end"/>) into one group.</summary>
    internal abstract void StepRange(in BatchInput input, int start, int end, int group);

    /// <summary>Folds each selected row of the window [<see cref="BatchInput.Start"/>, <see cref="BatchInput.End"/>) into the group <paramref name="groups"/> gives it.</summary>
    internal abstract void StepRows(in BatchInput input, ReadOnlySpan<int> groups);

    /// <summary>
    /// As <see cref="StepRows"/>, the rows counted into <paramref name="count"/>'s groups in the same
    /// pass, the record of a row's group reached once for both: when every
    /// row of the window is selected and none is null. False when it cannot, nothing folded nor counted.
    /// </summary>
    internal virtual bool StepRowsCounted(in BatchInput input, ReadOnlySpan<int> groups, AggregateSlot count) => false;

    /// <summary>Whether the slot can count rows in its own pass (<see cref="StepRowsCounted"/>).</summary>
    internal virtual bool CarriesCount => false;

    /// <summary>
    /// As <see cref="StepRows"/>, <paramref name="twin"/>'s rows folded in the same pass, a slot of the
    /// same aggregate over another column, its states in the same records: a row's group read and its
    /// record reached once for both, when every row of the window is selected and none is null on either
    /// side. False when it cannot, nothing folded.
    /// </summary>
    internal virtual bool StepRowsPaired(in BatchInput input, ReadOnlySpan<int> groups, AggregateSlot twin, in BatchInput twinInput) => false;

    /// <summary>
    /// Whether <see cref="StepRanges"/> folds ranges of a few rows of <paramref name="input"/> for
    /// less than a group per row: in one call, its column's form read once, and in less work per
    /// range than its rows would cost. Otherwise ranges that short are folded row by row.
    /// </summary>
    internal virtual bool FoldsRanges(in BatchInput input) => false;

    /// <summary>Folds the selected rows of each range into its group, the ranges ascending.</summary>
    internal virtual void StepRanges(in BatchInput input, GroupRanges ranges)
    {
        for (int r = 0; r < ranges.Count; r++)
        {
            StepRange(input, ranges.StartAt(r), ranges.EndAt(r), ranges.GroupAt(r));
        }
    }

    /// <summary>
    /// Folds a batch of states (<see cref="StateInput"/>): each row <paramref name="selection"/> keeps,
    /// every row when it is empty, into the group <paramref name="groups"/> gives it, as the rows the
    /// states hold would have folded, to the same bits. False for a slot no persisted state feeds, which
    /// a source asked for states never sends them to.
    /// </summary>
    internal virtual bool StepStates(in StateInput input, ReadOnlySpan<ulong> selection, ReadOnlySpan<int> groups) => false;

    /// <summary>
    /// Writes the states of <paramref name="groups"/>, in order, as rows of states hold them (<see cref="StateExport"/>),
    /// a row a group: what <see cref="StepStates"/> folds back to the same states, in another partition or another process.
    /// </summary>
    /// <exception cref="NotSupportedException">The slot's states have no form a row of states holds.</exception>
    internal virtual void ExportStates(ReadOnlySpan<int> groups, in StateExport into) =>
        throw new NotSupportedException($"The states of {GetType().Name} have no form a row of states holds.");

    /// <summary>Merges the same aggregate of another partition, whose group <c>g</c> is this one's <c>map[g]</c>.</summary>
    internal void MergeFrom(AggregateSlot other, ReadOnlySpan<int> map) => MergeFrom(other, Numbers.Upto(map.Length), map);

    /// <summary>
    /// Merges groups <paramref name="from"/> of the same aggregate of another partition into this
    /// one's groups <paramref name="into"/>, pair by pair: the part of a partition a parallel merge
    /// hands one of its tasks.
    /// </summary>
    internal abstract void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into);

    /// <summary>
    /// Keeps the states of <paramref name="groups"/> alone, group <c>groups[i]</c> becoming group
    /// <c>i</c>: the groups a streaming group by has not closed. <paramref name="groups"/> ascend.
    /// </summary>
    internal abstract void Keep(ReadOnlySpan<int> groups);

    /// <summary>
    /// Forgets every group's state, the arrays kept at their length: a lane's table emptied into a spill,
    /// which the next fills to the same size. <see cref="Keep"/> with no group, unless the slot keeps its
    /// arrays twice over for it.
    /// </summary>
    internal virtual void Clear() => Keep([]);

    /// <summary>The bytes of a group's state when it lies in the group's record (<see cref="GroupRecords"/>); 0 for a slot that keeps its states apart.</summary>
    internal virtual int StateBytes => 0;

    /// <summary>Writes the state a group starts from into <paramref name="state"/>, <see cref="StateBytes"/> long: a record of seeds.</summary>
    internal virtual void WriteSeed(Span<byte> state)
    {
    }

    /// <summary>Keeps the slot's states at byte <paramref name="offset"/> of <paramref name="records"/>, which its partition shares among its slots.</summary>
    internal virtual void Bind(GroupRecords records, int offset)
    {
    }

    /// <summary>The records the slot's states lie in, which its partition shares among its slots; null for a slot that keeps its states apart.</summary>
    internal virtual GroupRecords? Bound => null;

    /// <summary>
    /// The account the slot's own arrays grow from from now on: a lane's, under its query's memory, or a
    /// core's. Called once, as its partition makes the
    /// slot. Nothing for a slot whose states all lie in records its partition shares.
    /// </summary>
    internal virtual void Govern(TableArrays account)
    {
    }

    /// <summary>
    /// Gives the slot's own arrays back to the account they grew from (<see cref="Govern"/>), which gives
    /// them back to the pool for the next query: the partition's groups delivered, or held by another.
    /// The slot is read no more. Nothing for a slot whose states all lie in records its partition shares.
    /// </summary>
    internal virtual void Release()
    {
    }

    /// <summary>
    /// Tells the slot, as its partition makes it and before it steps a row, that it holds group 0
    /// alone: an aggregate over the whole scan, with no key. Nothing for a slot whose states take no
    /// shape of their own for one group.
    /// </summary>
    internal virtual void Ungrouped()
    {
    }

    /// <summary>
    /// Tells the slot, as its partition makes it and before it steps a row, that its group by streams
    /// and the statistics bound its key to few groups (<see cref="AggregationPartition.FewGroups"/>).
    /// Nothing for a slot whose states take no other shape for them.
    /// </summary>
    internal virtual void FewGroups()
    {
    }

    /// <summary>
    /// The bytes the slot holds apart from the records it shares (<see cref="Bound"/>): its arrays at
    /// their capacity and, for a state of a variable size, the bytes it counts as it takes them. Zero for
    /// a slot whose states all lie in records.
    /// </summary>
    internal virtual long Footprint => 0;

    /// <summary>
    /// Whether the slot's states go to a lane's spill with its keys and come back: in the records, as
    /// their bytes, or written apart (<see cref="WriteStates(ReadOnlySpan{int}, SpillBuffer)"/>). Not a state with references, a caller's
    /// aggregator's, which no byte holds.
    /// </summary>
    internal virtual bool SpillsStates => StateBytes > 0;

    /// <summary>
    /// Writes the states of <paramref name="groups"/>, in order, that the slot keeps apart from the
    /// records: what <see cref="ReadStates(ref SpillReader, int)"/> reads back. Nothing for a slot whose states lie in records.
    /// </summary>
    internal virtual void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
    }

    /// <summary>
    /// Reads <paramref name="count"/> states written by <see cref="WriteStates(ReadOnlySpan{int}, SpillBuffer)"/> into groups 0 to
    /// <paramref name="count"/> − 1 of the slot, a new one, which then merges them into a part's slot as
    /// a lane's would. Nothing for a slot whose states lie in records, which its partition reads.
    /// </summary>
    internal virtual void ReadStates(ref SpillReader reader, int count)
    {
    }

    /// <summary>
    /// Whether the states grow with the values they meet, and may lack room in the middle of a batch: folding one, or a merge,
    /// is then done again, and gives what it would have the first time. The others take all their room with their groups
    /// (<see cref="EnsureGroups"/>).
    /// </summary>
    /// <remarks>
    /// Either what a state holds already is not new to it, a set's values, an extreme; or it counts how far it went
    /// (<see cref="Folded"/>), and goes on from there.
    /// </remarks>
    internal virtual bool Grows => false;

    /// <summary>
    /// The rows of the batch, or the groups of the merge, that a state which does not fold twice took before it was refused room;
    /// its partition sets it back to 0 once the batch is folded.
    /// </summary>
    internal int Folded { get; set; }

    /// <summary>
    /// Whether the states merged into the slot's are to stay as they are in the other's, which others read beside it. Refused
    /// room halfway, such a merge is not gone on with: the slot is let go of, and it begins again.
    /// </summary>
    internal bool LeavesOther { get; set; }

    /// <summary>
    /// Goes on from where <paramref name="gone"/> stopped, the slot of the same aggregate that went to pages in the middle of a
    /// batch or of a merge: what it took of it went with it.
    /// </summary>
    internal virtual void GoOn(AggregateSlot gone) => Folded = gone.Folded;

    /// <summary>
    /// Whether the slot counts distinct values, each group's of which are counted a share at a time when no memory holds them
    /// all at once (<see cref="HashShare"/>): its count is the sum of the shares'.
    /// </summary>
    internal virtual bool CountsPairs => false;

    /// <summary>The bytes <paramref name="group"/>'s distinct values take in a page, or nearly; nothing for a slot that counts none.</summary>
    internal virtual long PairBytes(int group) => 0;

    /// <summary>The distinct values <paramref name="group"/> has here, of a slot that <see cref="CountsPairs"/>.</summary>
    internal virtual long ValuesOf(int group) => 0;

    /// <summary>
    /// Writes the distinct values of <paramref name="group"/> that <paramref name="share"/> holds, from where
    /// <paramref name="cursor"/> left them, <paramref name="most"/> bytes of them or a little more: 0 to begin, -1 once the last
    /// is written. Read back as any state is (<see cref="ReadStates"/>).
    /// </summary>
    internal virtual void WriteSome(int group, SpillBuffer buffer, HashShare share, int most, ref long cursor) =>
        throw new NotSupportedException("This aggregate counts no distinct value.");

    /// <summary>
    /// Whether the values are laid by part, as the rows gave them (<see cref="LaidPairs{TValue}"/>): no group has its count
    /// before the shares of all the lanes are counted.
    /// </summary>
    internal virtual bool IsLaid => false;

    /// <summary>
    /// Lets the slot lay its values by part once nearly every row brings a new one: when <paramref name="takes"/>, asked then,
    /// says that the lanes' values are to be counted a share at a time. Null once it may no more.
    /// </summary>
    internal virtual void MayLay(Func<bool>? takes)
    {
    }

    /// <summary>Lists what the slot holds by part of the values' hash, for its shares to be taken where they are (<see cref="MergeShare"/>).</summary>
    /// <exception cref="Paging.NoRoomException">There is no room for the list: nothing changed.</exception>
    internal virtual void CutByPart()
    {
    }

    /// <summary>The slot counts shares, one after the other: the values of one are held apart from the counts until it is done (<see cref="PassDone"/>).</summary>
    /// <param name="isOne">Whether they are of the one group of no key.</param>
    internal virtual void CountShares(bool isOne)
    {
    }

    /// <summary>
    /// Adds the values of <paramref name="other"/> that <paramref name="share"/> holds, a lane's slot listed by part
    /// (<see cref="CutByPart"/>), its group <c>g</c> as <c>map[g]</c>.
    /// </summary>
    /// <exception cref="Paging.NoRoomException">The share is let go of (<see cref="DropShare"/>), and taken again.</exception>
    internal virtual void MergeShare(AggregateSlot other, ReadOnlySpan<int> map, HashShare share) =>
        throw new NotSupportedException("This aggregate counts no distinct value.");

    /// <summary>Lets go of the values of the share being counted.</summary>
    internal virtual void DropShare()
    {
    }

    /// <summary>What comes next is written a share at a time, this one now (<see cref="WriteSome"/>), group after group.</summary>
    internal virtual void BeginShare(HashShare share)
    {
    }

    /// <summary>The values to come are of one share, <paramref name="bits"/> bits of their hash the same. Of a slot that holds none.</summary>
    internal virtual void ShareFrom(int bits)
    {
    }

    /// <summary>
    /// A share of the values is counted (<see cref="CountsPairs"/>): they are forgotten and their count kept, for the next share
    /// to add its own. After the <paramref name="last"/> the counts are all there is, and all the slot reads, writes and merges.
    /// </summary>
    internal virtual void PassDone(bool last)
    {
    }

    /// <summary>The bytes <paramref name="slots"/> hold, the records they share counted once.</summary>
    internal static long FootprintOf(ReadOnlySpan<AggregateSlot> slots)
    {
        long bytes = 0;
        GroupRecords? counted = null;
        foreach (AggregateSlot slot in slots)
        {
            bytes += slot.Footprint;
            if (slot.Bound is { } records && !ReferenceEquals(records, counted))
            {
                bytes += records.Footprint;
                counted = records;
            }
        }

        return bytes;
    }
}

/// <summary>An aggregate whose answer per group is a <typeparamref name="TResult"/>.</summary>
internal abstract class AggregateSlot<TResult> : AggregateSlot
{
    internal abstract TResult Result(int group);

    /// <summary>The answers of <paramref name="groups"/>, in order: a batch of a result column.</summary>
    internal virtual void Results(ReadOnlySpan<int> groups, Span<TResult> into)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            into[i] = Result(groups[i]);
        }
    }
}

/// <summary>
/// The numbers 0, 1, 2 and on: the groups of a whole partition, for a merge that takes them all. The
/// numbers every thread shares stop at <see cref="Shared"/>; past them a merge numbers an array of its
/// own, which goes with it: no array the size of the largest
/// merge a process ever ran stays for its life.
/// </summary>
internal static class Numbers
{
    /// <summary>The most numbers every thread shares: 256 KiB of them.</summary>
    internal const int Shared = 1 << 16;

    private static int[] s_numbers = [];

    /// <summary>The numbers every thread shares now, at most <see cref="Shared"/>.</summary>
    internal static int SharedCount => s_numbers.Length;

    /// <summary>
    /// Whether <paramref name="groups"/> are 0, 1, 2 and on: a merge's every group taken in order, which a slot merges whole
    /// rather than group by group. Checked, not assumed from the count alone: one pass, less than the merge it allows.
    /// </summary>
    internal static bool AreUpto(ReadOnlySpan<int> groups)
    {
        for (int i = 0; i < groups.Length; i++)
        {
            if (groups[i] != i)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The first <paramref name="count"/> numbers: shared, or past <see cref="Shared"/> in an array of the call's own.</summary>
    internal static ReadOnlySpan<int> Upto(int count)
    {
        int[]? own = null;
        return Upto(count, ref own);
    }

    /// <summary>The first <paramref name="count"/> numbers: shared, or past <see cref="Shared"/> in <paramref name="own"/>, made or grown as they need.</summary>
    internal static ReadOnlySpan<int> Upto(int count, scoped ref int[]? own)
    {
        if (count <= Shared)
        {
            int[] numbers = s_numbers;
            if (numbers.Length < count)
            {
                // A wider array replaces the field whole: a reader holds one long enough, whichever.
                numbers = Numbered(Math.Min(Shared, Scratch.Capacity(count, numbers.Length)));
                s_numbers = numbers;
            }

            return numbers.AsSpan(0, count);
        }

        if (own is null || own.Length < count)
        {
            own = Numbered(Scratch.Capacity(count, own?.Length ?? 0));
        }

        return own.AsSpan(0, count);
    }

    private static int[] Numbered(int length)
    {
        int[] numbers = new int[length];
        for (int i = 0; i < numbers.Length; i++)
        {
            numbers[i] = i;
        }

        return numbers;
    }
}

/// <summary>A slot whose states are a sum's, which hold a mean as well.</summary>
internal interface IMeanSlot
{
    /// <summary>The mean of <paramref name="group"/>: its total over its count, null with no value.</summary>
    double? Mean(int group);

    /// <summary>The means of <paramref name="groups"/>, in order: a batch of a result column.</summary>
    void Means(ReadOnlySpan<int> groups, Span<double?> into);
}

/// <summary>
/// A mean read from the slot of the sum of the same column and the same rows: the sum's states hold
/// its total and its count, so the column is folded once for both.
/// </summary>
internal sealed class MeanView(IMeanSlot sum) : AggregateSlot<double?>
{
    internal override void EnsureGroups(int groups)
    {
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
    }

    internal override void Keep(ReadOnlySpan<int> groups)
    {
    }

    internal override double? Result(int group) => sum.Mean(group);

    internal override void Results(ReadOnlySpan<int> groups, Span<double?> into) => sum.Means(groups, into);

    /// <summary>The sum's states, which hold the mean's.</summary>
    internal override void ExportStates(ReadOnlySpan<int> groups, in StateExport into) => ((AggregateSlot)sum).ExportStates(groups, into);
}

/// <summary>An aggregate answered before the scan, from the file statistics or a count: nothing to step.</summary>
internal sealed class SettledSlot<TResult> : AggregateSlot<TResult>
{
    private readonly TResult _value;

    internal SettledSlot(TResult value) => _value = value;

    /// <summary>Whether the answer is a count of rows, which a row of states holds as its rows; the other answers hold no state.</summary>
    internal bool CountsRows { get; init; }

    internal override void EnsureGroups(int groups)
    {
    }

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
    }

    internal override void Keep(ReadOnlySpan<int> groups)
    {
    }

    internal override TResult Result(int group) => _value;

    /// <summary>A count of rows as the rows of each group, the one of a scalar aggregation.</summary>
    internal override void ExportStates(ReadOnlySpan<int> groups, in StateExport into)
    {
        if (!CountsRows || _value is not long rows)
        {
            base.ExportStates(groups, into);
            return;
        }

        into.Rows[..groups.Length].Fill(rows);
    }
}

/// <summary>The counts of a slot, which a table that forgets the groups of few rows takes some off (<see cref="AggregationPlan.KeepsFrequent"/>).</summary>
internal interface ICounts
{
    /// <summary>Takes <paramref name="by"/> rows off the count of each of <paramref name="groups"/>, which has more.</summary>
    void Lessen(ReadOnlySpan<int> groups, long by);
}

/// <summary>
/// The rows of each group, nulls included, counted in <typeparamref name="TCount"/>: 32 bits where the
/// source's rows stay below 2^32, which no group's count can then pass, 64 where they are not known.
/// </summary>
internal sealed class CountSlot<TCount> : RecordSlot<TCount, long>, ICounts
    where TCount : unmanaged, IBinaryInteger<TCount>
{
    /// <inheritdoc/>
    void ICounts.Lessen(ReadOnlySpan<int> groups, long by)
    {
        StateView<TCount> counts = States;
        TCount less = TCount.CreateChecked(by);
        foreach (int group in groups)
        {
            counts[group] -= less;
        }
    }

    internal override TCount Seed => TCount.Zero;

    /// <summary>The counts, for a slot that counts the rows it folds into them (<see cref="AggregateSlot.StepRowsCounted"/>).</summary>
    internal StateView<TCount> Counts => States;

    internal override void StepRange(in BatchInput input, int start, int end, int group) =>
        State(group) += TCount.CreateTruncating(RowMasks.Count(input.Selection, start, end));

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        StateView<TCount> counts = States;
        if (input.Selection.IsEmpty)
        {
            // Every row: a loop with nothing but the count, the cursor's test of its mask out of it.
            for (int row = input.Start; row < input.End; row++)
            {
                counts[groups[row]]++;
            }

            return;
        }

        RowCursor rows = new RowCursor(input.Selection, input.Start, input.End);
        while (rows.Next(out int row))
        {
            counts[groups[row]]++;
        }
    }

    /// <summary>A range's count is its length, or its selected rows: a word or two whatever its rows.</summary>
    internal override bool FoldsRanges(in BatchInput input) => true;

    internal override void StepRanges(in BatchInput input, GroupRanges ranges)
    {
        StateView<TCount> counts = States;
        ReadOnlySpan<int> starts = ranges.Starts;
        ReadOnlySpan<int> ends = ranges.Ends;
        ReadOnlySpan<int> groups = ranges.Groups;
        ReadOnlySpan<ulong> selection = input.Selection;
        if (selection.IsEmpty)
        {
            for (int r = 0; r < starts.Length; r++)
            {
                counts[groups[r]] += TCount.CreateTruncating(ends[r] - starts[r]);
            }

            return;
        }

        for (int r = 0; r < starts.Length; r++)
        {
            counts[groups[r]] += TCount.CreateTruncating(RowMasks.Count(selection, starts[r], ends[r]));
        }
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        StateView<TCount> counts = States;
        StateView<TCount> others = StatesOf(other);
        for (int i = 0; i < from.Length; i++)
        {
            counts[into[i]] += others[from[i]];
        }
    }

    /// <summary>A row of states counts the rows it stands for.</summary>
    internal override bool StepStates(in StateInput input, ReadOnlySpan<ulong> selection, ReadOnlySpan<int> groups)
    {
        StateView<TCount> counts = States;
        ReadOnlySpan<long> rows = input.Rows;
        if (selection.IsEmpty)
        {
            for (int row = 0; row < groups.Length; row++)
            {
                counts[groups[row]] += TCount.CreateChecked(rows[row]);
            }

            return true;
        }

        RowCursor cursor = new RowCursor(selection, 0, groups.Length);
        while (cursor.Next(out int row))
        {
            counts[groups[row]] += TCount.CreateChecked(rows[row]);
        }

        return true;
    }

    internal override long Result(int group) => long.CreateTruncating(State(group));

    internal override void Results(ReadOnlySpan<int> groups, Span<long> into)
    {
        StateView<TCount> counts = States;
        for (int i = 0; i < groups.Length; i++)
        {
            into[i] = long.CreateTruncating(counts[groups[i]]);
        }
    }

    internal override void ExportStates(ReadOnlySpan<int> groups, in StateExport into) => Results(groups, into.Rows);
}

/// <summary>
/// Whether a group holds a row of those its filter keeps: <c>Any(p)</c> over the rows where
/// <c>p</c> is true, and <c>All(p)</c>, which is no row where it is not.
/// </summary>
internal sealed class ExistsSlot(bool all) : RecordSlot<bool, bool>
{
    internal override bool Seed => false;

    internal override void StepRange(in BatchInput input, int start, int end, int group)
    {
        ref bool seen = ref State(group);
        if (!seen && RowMasks.Count(input.Selection, start, end) > 0)
        {
            seen = true;
        }
    }

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups)
    {
        StateView<bool> seen = States;
        RowCursor rows = new RowCursor(input.Selection, input.Start, input.End);
        while (rows.Next(out int row))
        {
            seen[groups[row]] = true;
        }
    }

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into)
    {
        StateView<bool> seen = States;
        StateView<bool> others = StatesOf(other);
        for (int i = 0; i < from.Length; i++)
        {
            seen[into[i]] |= others[from[i]];
        }
    }

    internal override bool Result(int group) => State(group) != all;
}

/// <summary>
/// The conjunction of two masks of one batch's column, worked out once and reused by every range
/// the batch is folded in; either mask when the other is every row.
/// </summary>
internal struct MaskCache
{
    private ScratchBlock<ulong> _words;
    private long _batch;
    private int _node;
    private byte _source;

    internal ReadOnlySpan<ulong> And(in BatchInput input, ReadOnlySpan<ulong> left, ReadOnlySpan<ulong> right)
    {
        if (_batch != input.Batch || _node != input.Node)
        {
            _batch = input.Batch;
            _node = input.Node;
            if (left.IsEmpty)
            {
                _source = right.IsEmpty ? (byte)0 : (byte)2;
            }
            else if (right.IsEmpty)
            {
                _source = 1;
            }
            else
            {
                RowMasks.And(left, right, input.Rows, ref _words);
                _source = 3;
            }
        }

        return _source switch
        {
            0 => default,
            1 => left,
            2 => right,
            _ => _words.AsSpan(0, (input.Rows + 63) >> 6),
        };
    }

    /// <summary>Gives the conjunction's words back to the pool they grew from, its slot done with them.</summary>
    internal void Release()
    {
        Scratch.Return(ref _words);
        this = default;
    }
}

/// <summary>
/// The distinct codes the rows of a range of a dictionary block name, for an aggregate that takes
/// each value once, marked in a table of the dictionary's size. A range of fewer rows than the
/// dictionary has codes lists its codes as it meets them and unmarks them from the list, so that it
/// pays for its rows and not for the dictionary; a longer one clears the table, marks it and sweeps
/// it, which costs the dictionary once and its rows no more than a store each.
/// </summary>
internal struct CodeSet
{
    private ScratchBlock<byte> _marked;
    private ScratchBlock<int> _met;

    // Whether the table may hold marks: left so by a long range, or by a short one that did not
    // finish unmarking.
    private bool _dirty;

    /// <summary>
    /// The codes of the rows of <paramref name="rows"/> in [<paramref name="start"/>,
    /// <paramref name="end"/>), each once, in the order they are met: for a range of fewer rows
    /// than <paramref name="entries"/>.
    /// </summary>
    /// <param name="codes">The block's codes, one per row.</param>
    /// <param name="rows">The rows to read, every row when empty.</param>
    /// <param name="start">The range's first row.</param>
    /// <param name="end">The row past the range.</param>
    /// <param name="entries">The dictionary's size, above every code.</param>
    internal ReadOnlySpan<int> Few(ReadOnlySpan<uint> codes, ReadOnlySpan<ulong> rows, int start, int end, int entries)
    {
        Span<byte> marked = Marks(entries);
        if (_dirty)
        {
            // Past the dictionary too: a longer one read before may have left marks there.
            _marked.AsSpan().Clear();
        }

        Scratch.Grow(ref _met, Math.Min(entries, Math.Max(end - start, 0)) + 1);
        Block<int> met = _met;
        _dirty = true;
        int count = 0;
        RowCursor cursor = new RowCursor(rows, start, end);
        while (cursor.Next(out int row))
        {
            // Every row writes its code at the end of the list and moves the end past it only the
            // first time: no branch on whether the code was met, which random codes would
            // mispredict at nearly every new one.
            int code = (int)codes[row];
            met[count] = code;
            count += 1 - marked[code];
            marked[code] = 1;
        }

        for (int i = 0; i < count; i++)
        {
            marked[met[i]] = 0;
        }

        _dirty = false;
        return met.AsSpan(0, count);
    }

    /// <summary>
    /// The table cleared, for a range as long as the dictionary or longer to mark with its codes and
    /// sweep: nonzero at a code the range names.
    /// </summary>
    /// <param name="entries">The dictionary's size.</param>
    internal Span<byte> Table(int entries)
    {
        Span<byte> marked = Marks(entries);
        marked.Clear();
        _dirty = true;
        return marked;
    }

    /// <summary>Gives the table and the list back to the pool they grew from, the slot done with them.</summary>
    internal void Release()
    {
        Scratch.Return(ref _marked);
        Scratch.Return(ref _met);
        this = default;
    }

    private Span<byte> Marks(int entries)
    {
        Scratch.Grow(ref _marked, entries);
        return _marked.AsSpan(0, entries);
    }
}

/// <summary>Run lookups over the exclusive run ends of a run-end block.</summary>
internal static class Runs
{
    /// <summary>The first run that ends after <paramref name="row"/>.</summary>
    internal static int FirstEndingAfter(ReadOnlySpan<uint> ends, int row)
    {
        int found = ends.BinarySearch((uint)row);
        return found >= 0 ? found + 1 : ~found;
    }
}

/// <summary>Walks the rows of a mask inside [start, end) by <see cref="BitOperations.TrailingZeroCount(ulong)"/>; every row when the mask is empty.</summary>
internal ref struct RowCursor
{
    private readonly ReadOnlySpan<ulong> _mask;
    private readonly int _end;
    private readonly int _lastWord;
    private int _row;
    private int _word;
    private ulong _bits;

    internal RowCursor(ReadOnlySpan<ulong> mask, int start, int end)
    {
        _mask = mask;
        _end = end;
        _row = start - 1;
        _lastWord = end <= start ? -1 : Math.Min((end - 1) >> 6, mask.Length - 1);
        _word = start >> 6;
        _bits = mask.IsEmpty || _word > _lastWord ? 0 : mask[_word] & (ulong.MaxValue << (start & 63));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool Next(out int row)
    {
        if (_mask.IsEmpty)
        {
            row = ++_row;
            return row < _end;
        }

        while (_bits == 0)
        {
            if (++_word > _lastWord)
            {
                row = -1;
                return false;
            }

            _bits = _mask[_word];
        }

        row = (_word << 6) + BitOperations.TrailingZeroCount(_bits);
        _bits &= _bits - 1;
        return row < _end;
    }
}
