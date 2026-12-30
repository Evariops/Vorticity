using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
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
    /// As <see cref="MergeFrom(AggregateSlot, ReadOnlySpan{int}, ReadOnlySpan{int})"/>, from a partition read no more once
    /// merged, its groups each merged into one table only: a group this one holds no state of yet may take the other's as
    /// it is, which the other then holds no more.
    /// </summary>
    internal virtual void MoveFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into) => MergeFrom(other, from, into);

    /// <summary>
    /// The groups of several partitions merged apart, read as one: group <c>g</c> is group
    /// <c>g - offsets[p]</c> of <c>parts[p]</c>, <c>p</c> the last whose offset is at or below it.
    /// </summary>
    internal abstract AggregateSlot Joined(AggregateSlot[] parts, int[] offsets);

    /// <summary>The slot that holds <paramref name="group"/>'s state, and its number there: this one, or the part of a joined slot.</summary>
    internal virtual AggregateSlot PartOf(int group, out int local)
    {
        local = group;
        return this;
    }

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
    /// Reserves, or chooses the form of, what its first <paramref name="rows"/> rows foretell for the
    /// <paramref name="expected"/> rows its partition expects, in <paramref name="groups"/> groups by then, as
    /// <paramref name="memory"/> grants it on each of <paramref name="lanes"/> lanes at once, which foretell together.
    /// Nothing for a slot whose state does not grow with the values it meets. With <paramref name="whole"/>, nothing reads
    /// the slot's states before the last row is folded: they may take a form that only the end of the pass makes an answer
    /// of (<see cref="Settle"/>, <see cref="IPairedSlot.Laid"/>).
    /// </summary>
    internal virtual void Foretell(long rows, long expected, long groups, QueryMemory? memory, int lanes, bool whole)
    {
    }

    /// <summary>
    /// Gives the states back the form every reader knows, when the end of the pass was to make an answer of them
    /// (<see cref="Foretell"/>); nothing for a slot whose states have no other. Lanes that merge a slot side by side read it
    /// settled.
    /// </summary>
    internal virtual void Settle()
    {
    }

    /// <summary>
    /// The bytes the slot holds apart from the records it shares (<see cref="Bound"/>): its arrays at
    /// their capacity and, for a state of a variable size, the bytes it counts as it takes them. Zero for
    /// a slot whose states all lie in records.
    /// </summary>
    internal virtual long Footprint => 0;

    /// <summary>
    /// The bytes the slot's arrays would take more were <paramref name="more"/> rows to come, a new group
    /// or a new value each at most: what a lane whose table spills asks the budget for before a batch.
    /// Nothing for a slot whose states lie in the records, which its partition asks.
    /// </summary>
    internal virtual long GrowthFor(int more) => 0;

    /// <summary>
    /// The bytes the slot's arrays would take more merging <paramref name="from"/>'s states, the same
    /// aggregate's of another lane, <paramref name="groups"/> of its groups new here: its growth for the
    /// new groups, unless its states hold more than a value a group.
    /// </summary>
    internal virtual long GrowthFor(AggregateSlot from, int groups) => GrowthFor(groups);

    /// <summary>Whether a group's state is a sketch, which a merge walks whole, where another's is a few words.</summary>
    internal virtual bool HoldsSketches => false;

    /// <summary>
    /// Whether the slot's states go to a lane's spill with its keys and come back: in the records, as
    /// their bytes, or written apart (<see cref="WriteStates(ReadOnlySpan{int}, SpillBuffer)"/>). Not a state with references, a caller's
    /// aggregator's, which no byte holds.
    /// </summary>
    internal virtual bool SpillsStates => StateBytes > 0;

    /// <summary>The slot's states are all there, and go to the scratch: after it, writing them (<see cref="WriteStates(ReadOnlySpan{int}, SpillBuffer)"/>) changes nothing, on any lane.</summary>
    internal virtual void WillWrite()
    {
    }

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
    /// Whether the slot counts distinct (group, value) pairs, which a merge of spilled parts can take in passes
    /// (<see cref="PairPass"/>): a group's pairs need not fit its budget at once, its count the sum of the passes'.
    /// </summary>
    internal virtual bool CountsPairs => false;

    /// <summary>The bytes <paramref name="group"/>'s distinct pairs take written to the scratch, or nearly; nothing for a slot that counts none.</summary>
    internal virtual long PairBytes(int group) => 0;

    /// <summary>
    /// <see cref="WriteStates(ReadOnlySpan{int}, SpillBuffer)"/> for one of the shares a table goes to the scratch in: a group
    /// whose pairs take more than <paramref name="most"/> bytes writes the values of <paramref name="share"/> alone, and any
    /// other goes whole with the first.
    /// </summary>
    internal virtual void WriteStates(ReadOnlySpan<int> groups, SpillBuffer buffer, PairPass share, long most) => WriteStates(groups, buffer);

    /// <summary>
    /// <see cref="ReadStates(ref SpillReader, int)"/>, a slot that counts pairs keeping the values of <paramref name="pass"/>
    /// alone, the others read past; any other slot reads its states whole.
    /// </summary>
    internal virtual void ReadStates(ref SpillReader reader, int count, PairPass pass) => ReadStates(ref reader, count);

    /// <summary>
    /// A pass of a merge in passes done (<see cref="CountsPairs"/>): the pairs forgotten and the counts kept, for the next
    /// pass to count its own; after the <paramref name="last"/>, the pairs' arrays given back, the counts all that answers.
    /// </summary>
    internal virtual void PassDone(bool last)
    {
    }

    /// <summary>
    /// Whether the slot spills on its own when its partition's budget holds it no more
    /// (<see cref="SpillAsync"/>): a distinct count over the whole scan, whose set is all that grows.
    /// </summary>
    internal virtual bool SpillsAlone => false;

    /// <summary>Whether the slot wrote a run on its own (<see cref="SpillsAlone"/>).</summary>
    internal virtual bool Spilled => false;

    /// <summary>The bytes the slot may take more folding <paramref name="rows"/> rows, a set that would double; 0 when it would not grow (<see cref="SpillsAlone"/>).</summary>
    internal virtual long GrowthAhead(int rows) => 0;

    /// <summary>The slot's values written to its lane's scratch as a run, the slot emptied and its arrays given back (<see cref="SpillsAlone"/>).</summary>
    internal virtual ValueTask SpillAsync(SpillScope scope, SpillBuffer buffer, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This aggregate does not spill on its own.");

    /// <summary>
    /// The answer over every lane's slot of <paramref name="lanes"/>, this one among them, once one of them
    /// spilled: their runs read back part by part with what each holds still, under
    /// <paramref name="memory"/>, the answer left in this slot and the others emptied.
    /// </summary>
    internal virtual Task MergeSpilledAsync(AggregateSlot[] lanes, SpillScope scope, Execution.Spread spread, QueryMemory memory, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This aggregate does not spill on its own.");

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

    internal override AggregateSlot Joined(AggregateSlot[] parts, int[] offsets) => new JoinedSlot<TResult>(parts, offsets);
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

/// <summary>
/// The answers of an aggregate merged in parts, read as one slot: each group's answer from the part
/// that holds it, a mean too where the parts hold one.
/// </summary>
internal sealed class JoinedSlot<TResult>(AggregateSlot[] parts, int[] offsets) : AggregateSlot<TResult>, IMeanSlot, IBytesResults
{
    public bool HoldsBytes => parts.Length > 0 && parts[0] is IBytesResults { HoldsBytes: true };

    /// <summary>The bytes of the groups' answers, a run at a time of one part, as <see cref="Results"/> reads them.</summary>
    public void AppendBytes(VarBinStore store, ReadOnlySpan<int> groups)
    {
        Block<int> local = Blocks.Rent<int>(groups.Length);
        try
        {
            int start = 0;
            while (start < groups.Length)
            {
                int part = JoinedParts.PartOf(offsets, groups[start]);
                int low = offsets[part];
                int high = part + 1 < offsets.Length ? offsets[part + 1] : int.MaxValue;
                int end = start;
                while (end < groups.Length && groups[end] >= low && groups[end] < high)
                {
                    local[end] = groups[end] - low;
                    end++;
                }

                ((IBytesResults)parts[part]).AppendBytes(store, local.AsSpan(start, end - start));
                start = end;
            }
        }
        finally
        {
            Blocks.Return(local);
        }
    }
    internal override TResult Result(int group)
    {
        int part = JoinedParts.PartOf(offsets, group);
        return ((AggregateSlot<TResult>)parts[part]).Result(group - offsets[part]);
    }

    internal override AggregateSlot PartOf(int group, out int local)
    {
        int part = JoinedParts.PartOf(offsets, group);
        return parts[part].PartOf(group - offsets[part], out local);
    }

    /// <summary>
    /// The groups a run at a time of one part, their numbers in it: a batch in delivery order comes in
    /// long runs. The numbers in a buffer of the read's own, which the chunks of a top-k read at once.
    /// </summary>
    internal override void Results(ReadOnlySpan<int> groups, Span<TResult> into)
    {
        Block<int> local = Blocks.Rent<int>(groups.Length);
        try
        {
            int start = 0;
            while (start < groups.Length)
            {
                int part = JoinedParts.PartOf(offsets, groups[start]);
                int low = offsets[part];
                int high = part + 1 < offsets.Length ? offsets[part + 1] : int.MaxValue;
                int end = start;
                while (end < groups.Length && groups[end] >= low && groups[end] < high)
                {
                    local[end] = groups[end] - low;
                    end++;
                }

                ((AggregateSlot<TResult>)parts[part]).Results(local.AsSpan(start, end - start), into[start..end]);
                start = end;
            }
        }
        finally
        {
            Blocks.Return(local);
        }
    }

    /// <summary>The groups' states a run at a time of one part, their numbers in it, as <see cref="Results"/> reads them.</summary>
    internal override void ExportStates(ReadOnlySpan<int> groups, in StateExport into)
    {
        Block<int> local = Blocks.Rent<int>(groups.Length);
        try
        {
            int start = 0;
            while (start < groups.Length)
            {
                int part = JoinedParts.PartOf(offsets, groups[start]);
                int low = offsets[part];
                int high = part + 1 < offsets.Length ? offsets[part + 1] : int.MaxValue;
                int end = start;
                while (end < groups.Length && groups[end] >= low && groups[end] < high)
                {
                    local[end] = groups[end] - low;
                    end++;
                }

                parts[part].ExportStates(local.AsSpan(start, end - start), into.Slice(start, end - start));
                start = end;
            }
        }
        finally
        {
            Blocks.Return(local);
        }
    }

    public double? Mean(int group)
    {
        int part = JoinedParts.PartOf(offsets, group);
        return ((IMeanSlot)parts[part]).Mean(group - offsets[part]);
    }

    /// <summary>The means a run at a time of one part, as <see cref="Results"/> reads the answers.</summary>
    public void Means(ReadOnlySpan<int> groups, Span<double?> into)
    {
        Block<int> local = Blocks.Rent<int>(groups.Length);
        try
        {
            int start = 0;
            while (start < groups.Length)
            {
                int part = JoinedParts.PartOf(offsets, groups[start]);
                int low = offsets[part];
                int high = part + 1 < offsets.Length ? offsets[part + 1] : int.MaxValue;
                int end = start;
                while (end < groups.Length && groups[end] >= low && groups[end] < high)
                {
                    local[end] = groups[end] - low;
                    end++;
                }

                ((IMeanSlot)parts[part]).Means(local.AsSpan(start, end - start), into[start..end]);
                start = end;
            }
        }
        finally
        {
            Blocks.Return(local);
        }
    }

    internal override void EnsureGroups(int groups) => throw JoinedParts.Read();

    internal override void StepRange(in BatchInput input, int start, int end, int group) => throw JoinedParts.Read();

    internal override void StepRows(in BatchInput input, ReadOnlySpan<int> groups) => throw JoinedParts.Read();

    internal override void MergeFrom(AggregateSlot other, ReadOnlySpan<int> from, ReadOnlySpan<int> into) => throw JoinedParts.Read();

    internal override void Keep(ReadOnlySpan<int> groups) => throw JoinedParts.Read();
}

/// <summary>
/// A slot whose states are (group, value) pairs, a distinct count's: merged in series, its pairs would
/// pour every lane's into one table, on one thread, however many lanes read them. It merges in parts of
/// its pairs instead, side by side.
/// </summary>
internal interface IPairedSlot
{
    /// <summary>The pairs the slot holds.</summary>
    long Pairs { get; }

    /// <summary>
    /// Whether the slot holds its pairs as their rows gave them (<see cref="LaidPairs{TValue}"/>), counted by
    /// <see cref="MergeInPartsAsync"/> alone, that of one lane too; or settled first (<see cref="AggregateSlot.Settle"/>).
    /// </summary>
    bool Laid { get; }

    /// <summary>
    /// Merges the slots of every lane, this one first, by parts of their pairs taken side by side: a
    /// pair's part the top bits of its hash under its group's target, so that equal pairs of every
    /// lane meet in one part, each part's pairs made distinct by a worker, and the counts of every part
    /// summed by group into this slot. Group <c>g</c> of <c>slots[p]</c> is group <c>maps[p][g]</c>
    /// here; the pairs, counted, are let go. A part's table is reserved in <paramref name="memory"/> for
    /// as long as it lives.
    /// </summary>
    Task MergeInPartsAsync(AggregateSlot[] slots, int[][] maps, int groups, int parts, Execution.Spread degree, QueryMemory? memory, CancellationToken cancellationToken);
}

/// <summary>How a distinct count's merge in parts (<see cref="IPairedSlot.MergeInPartsAsync"/>) cuts its pairs.</summary>
internal static class PairedParts
{
    /// <summary>A count read of pairs laid, before they were counted.</summary>
    internal static InvalidOperationException Uncounted() =>
        new InvalidOperationException("A distinct count is read once the pairs its rows gave are counted.");

    /// <summary>
    /// Runs <paramref name="work"/> on parts 0 to <paramref name="count"/> − 1 side by side, each once its query's turn came to
    /// hold the bytes <paramref name="bytesOf"/> tells, or a first few without it, which the account it is given draws its
    /// blocks from: a merge that holds every lane's pairs waits between two parts, and is refused in the middle of none, each
    /// counted to its end whatever its tables take.
    /// </summary>
    /// <remarks>
    /// A part goes on in its query's count until it is done, so that where nothing makes room for the parts they go past the
    /// budget one after another. Its turn over once it held its bytes, and those counted beside its tables, four parts went a
    /// mebibyte past a budget of four each.
    /// </remarks>
    internal static Task InTurnAsync(
        int count, Func<int, long>? bytesOf, Action<int, TableArrays> work, Execution.Spread degree, QueryMemory? memory, CancellationToken cancellationToken) =>
        memory is null
            ? SideBySide.RunAsync(count, part => work(part, TableArrays.Uncounted), degree, cancellationToken)
            : SideBySide.RunAsync(
                count,
                async (part, stop) =>
                {
                    using MemoryStep step = memory.Step();
                    long bytes = bytesOf?.Invoke(part) ?? Math.Min(QueryMemory.Chunk, memory.BatchBytes);
                    if (bytes > 0)
                    {
                        _ = await step.HoldAsync(bytes, stop).ConfigureAwait(false);
                    }

                    work(part, TableArrays.OfPart(memory, step));
                },
                degree,
                cancellationToken);

    /// <summary>The groups a part owns at least on average for the parts to be cut by group.</summary>
    internal const int GroupsPerPart = 16;

    /// <summary>
    /// Every lane's pairs placed by part: by group, a part owning its groups whole, when there are
    /// <see cref="GroupsPerPart"/> groups a part or more and that leaves the parts even (<see cref="Lopsided"/>); by the
    /// pairs' hash otherwise. <paramref name="partsOf"/> fills lane <c>p</c>'s array of each of its pairs' parts, of
    /// <c>pairs[p]</c> entries, cut by group or not, and returns where each part starts once placed.
    /// </summary>
    /// <returns>
    /// Each lane's pairs' numbers part after part and where each part starts, whether they are cut by group, and the bytes
    /// held in <paramref name="memory"/> for them, which the caller lets go once the parts are counted, the blocks given back
    /// (<see cref="Return"/>).
    /// </returns>
    internal static async Task<((Block<int> Placed, int[] Starts)[] Cuts, bool ByGroup, long Held)> CutAsync(
        int[] pairs, Func<int, bool, Block<int>, int[]> partsOf, int groups, int parts, Execution.Spread degree, QueryMemory? memory,
        CancellationToken cancellationToken)
    {
        int lanes = pairs.Length;

        // Two numbers a pair, each lane's parts and its pairs placed by them: held before they are made, once the query's turn
        // comes, where they were made past its memory.
        long held = 0;
        foreach (int count in pairs)
        {
            held += 2L * count * sizeof(int);
        }

        await HoldAsync(memory, held, cancellationToken).ConfigureAwait(false);
        try
        {
            bool byGroup = groups >= parts * GroupsPerPart;
            Block<int>[] partOf = new Block<int>[lanes];
            int[][] starts = new int[lanes][];
            await SideBySide.RunAsync(
                lanes, p => starts[p] = partsOf(p, byGroup, partOf[p] = Blocks.Rent<int>(pairs[p])), degree, cancellationToken)
                .ConfigureAwait(false);
            if (byGroup && Lopsided(starts, parts))
            {
                byGroup = false;
                await SideBySide.RunAsync(lanes, p => starts[p] = partsOf(p, false, partOf[p]), degree, cancellationToken).ConfigureAwait(false);
            }

            (Block<int> Placed, int[] Starts)[] cuts = new (Block<int>, int[])[lanes];
            await SideBySide.RunAsync(lanes, p => cuts[p] = (Place(partOf[p], starts[p]), starts[p]), degree, cancellationToken).ConfigureAwait(false);
            Array.ForEach(partOf, Blocks.Return);
            return (cuts, byGroup, memory is null ? 0 : held);
        }
        catch
        {
            memory?.LetGo(held);
            throw;
        }
    }

    /// <summary>Holds <paramref name="bytes"/> in <paramref name="memory"/> once the query's turn comes, until <see cref="QueryMemory.LetGo"/>; nothing without one.</summary>
    internal static async ValueTask HoldAsync(QueryMemory? memory, long bytes, CancellationToken cancellationToken)
    {
        if (memory is not null)
        {
            await memory.TakeInTurnAsync(bytes, cancellationToken).ConfigureAwait(false);
            memory.Measure(bytes);
        }
    }

    /// <summary>
    /// The distinct pairs of every lane counted by group into <paramref name="counts"/>, by parts side by side: by the parts
    /// a lane's rows laid theirs in, when one did (<see cref="LaidPairs{TValue}.CountAsync"/>); or groups a
    /// part, each one's values as bits, when the bits of every group weigh less than the pairs (<see cref="JoinedAsync"/>,
    /// <see cref="TogetherAsync"/>); or each lane's pairs placed by part (<see cref="CutAsync"/>), then each part's, from every lane, made distinct. Group
    /// <c>g</c> of <c>all[p]</c> is group <c>maps[p][g]</c>, and value <c>v</c>, an integer, is value <c>numbers[p][v]</c>
    /// below <paramref name="values"/> when <paramref name="numbers"/> is given.
    /// </summary>
    /// <remarks>
    /// With many more groups than parts, a part owns its groups whole, every lane's pairs of them, and counts them where the
    /// slot keeps them: no count of every group a part, a gigabyte at a million groups and 128 parts, nor a sum of them all.
    /// The parts' tables grow under one account of the query's memory, each block reserved as it is taken and given back as
    /// it is let go: they were built uncounted, and asked of the budget once released, after their peak.
    /// </remarks>
    internal static async Task CountAsync<TValue>(
        DistinctPairs<TValue>[] all, int[][]? numbers, int values, int[][] maps, int groups, int parts, Execution.Spread degree, QueryMemory? memory,
        Block<long> counts, CancellationToken cancellationToken)
        where TValue : unmanaged, IEquatable<TValue>
    {
        if (Array.Exists(all, static lane => lane.Laid is not null))
        {
            await LaidPairs<TValue>.CountAsync(all, numbers, maps, groups, degree, memory, counts, cancellationToken).ConfigureAwait(false);
            return;
        }

        long pairs = 0;
        foreach (DistinctPairs<TValue> lane in all)
        {
            pairs += lane.Count;
        }

        if (IntegerValues.Are<TValue>() && pairs > 0)
        {
            long least = 0;
            long most = values - 1;
            if (numbers is null)
            {
                (long Least, long Most)[] spans = new (long, long)[all.Length];
                await SideBySide.RunAsync(all.Length, p => spans[p] = all[p].Extremes(), degree, cancellationToken).ConfigureAwait(false);
                (least, most) = spans[0];
                foreach ((long low, long high) in spans)
                {
                    least = Math.Min(least, low);
                    most = Math.Max(most, high);
                }
            }

            if (DistinctBits.BytesFor(groups, least, most) <= DistinctPairs<TValue>.BytesOf(pairs))
            {
                await (numbers is null && Array.TrueForAll(all, static lane => lane.Bits is not null || lane.Count == 0)
                    ? JoinedAsync(all, least, most, maps, groups, parts, degree, memory, counts, cancellationToken)
                    : TogetherAsync(all, numbers, least, most, maps, groups, parts, degree, memory, counts, cancellationToken)).ConfigureAwait(false);
                return;
            }
        }

        await SideBySide.RunAsync(all.Length, p => all[p].Unpack(numbers?[p]), degree, cancellationToken).ConfigureAwait(false);
        int shift = 64 - BitOperations.Log2((uint)parts);
        ((Block<int> Placed, int[] Starts)[] cuts, bool byGroup, long cut) = await CutAsync(
            Array.ConvertAll(all, static lane => (int)lane.Count),
            (p, group, partOf) => all[p].PartsOf(maps[p], shift, parts, group, partOf.AsSpan()),
            groups,
            parts,
            degree,
            memory,
            cancellationToken).ConfigureAwait(false);
        // The counts of each part, summed once every part is done.
        TableArrays tables = TableArrays.OfParts(memory);
        tables.Overdraws = true;
        Block<long>[] own = new Block<long>[byGroup ? 0 : parts];
        try
        {
            counts.AsSpan(0, groups).Clear();
            await InTurnAsync(
                parts,
                bytesOf: null,
                (part, account) =>
                {
                    Block<long> count = byGroup ? counts : own[part] = tables.Rent<long>(groups, zeroed: true);
                    DistinctPairs<TValue> distinct = new DistinctPairs<TValue>(packs: false);
                    distinct.Govern(account);
                    try
                    {
                        for (int p = 0; p < all.Length; p++)
                        {
                            (Block<int> placed, int[] starts) = cuts[p];
                            int[] map = maps[p];
                            DistinctPairs<TValue> lane = all[p];
                            for (int i = starts[part]; i < starts[part + 1]; i++)
                            {
                                int group = map[lane.GroupAt(placed[i])];
                                if (distinct.AddCounted(group, lane.ValueAt(placed[i])))
                                {
                                    count[group]++;
                                }
                            }
                        }
                    }
                    finally
                    {
                        distinct.Release();
                    }
                },
                degree,
                memory,
                cancellationToken).ConfigureAwait(false);
            foreach (Block<long> count in own)
            {
                for (int group = 0; group < groups; group++)
                {
                    counts[group] += count[group];
                }
            }
        }
        finally
        {
            foreach (Block<long> count in own)
            {
                tables.Return(count);
            }

            Return(cuts);
            memory?.LetGo(cut);
        }
    }

    /// <summary>
    /// <see cref="CountAsync"/> of lanes that all hold their pairs as bits, a group at a time: its words from every lane,
    /// from <paramref name="least"/> to <paramref name="most"/>, joined and counted.
    /// </summary>
    private static async Task JoinedAsync<TValue>(
        DistinctPairs<TValue>[] all, long least, long most, int[][] maps, int groups, int parts, Execution.Spread degree, QueryMemory? memory,
        Block<long> counts, CancellationToken cancellationToken)
        where TValue : unmanaged, IEquatable<TValue>
    {
        // The group of each lane that is each group here, -1 for none: held before it is made.
        long held = (long)all.Length * groups * sizeof(int);
        await HoldAsync(memory, held, cancellationToken).ConfigureAwait(false);
        try
        {
            int[][] rows = new int[all.Length][];
            await SideBySide.RunAsync(
                all.Length,
                p =>
                {
                    int[] from = rows[p] = GC.AllocateUninitializedArray<int>(groups);
                    from.AsSpan().Fill(-1);
                    int[] map = maps[p];
                    for (int g = 0; g < map.Length; g++)
                    {
                        from[map[g]] = g;
                    }
                },
                degree,
                cancellationToken).ConfigureAwait(false);
            DistinctBits[] lanes = Array.ConvertAll(all, static lane => lane.Bits ?? new DistinctBits(TableArrays.Uncounted));
            long low = least & ~63L;
            long words = (((most | 63) + 1) - low) >> 6;
            int pieces = Math.Min(parts, groups);
            await SideBySide.RunAsync(
                pieces,
                piece =>
                {
                    Span<int> from = stackalloc int[lanes.Length];
                    int end = (int)((long)groups * (piece + 1) / pieces);
                    for (int group = (int)((long)groups * piece / pieces); group < end; group++)
                    {
                        for (int p = 0; p < from.Length; p++)
                        {
                            from[p] = rows[p][group];
                        }

                        counts[group] = DistinctBits.CountOfAny(lanes, from, low, words);
                    }
                },
                degree,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            memory?.LetGo(held);
        }
    }

    /// <summary>
    /// <see cref="CountAsync"/> through one row of bits a group, from <paramref name="least"/> to <paramref name="most"/>,
    /// that every lane sets at once, each its own pairs in the order they lie; then the bits of each group counted.
    /// </summary>
    private static async Task TogetherAsync<TValue>(
        DistinctPairs<TValue>[] all, int[][]? numbers, long least, long most, int[][] maps, int groups, int parts, Execution.Spread degree, QueryMemory? memory,
        Block<long> counts, CancellationToken cancellationToken)
        where TValue : unmanaged, IEquatable<TValue>
    {
        long low = least & ~63L;
        int stride = (int)((((most | 63) + 1) - low) >> 6);
        int length = checked(groups * stride);
        long held = (long)length * sizeof(ulong);
        await HoldAsync(memory, held, cancellationToken).ConfigureAwait(false);
        Block<ulong> words = Blocks.Rent<ulong>(length);
        try
        {
            words.Clear();
            await SideBySide.RunAsync(
                all.Length,
                p =>
                {
                    // Set 32 bits at a time: a word of 64 may straddle two lines of the cache in a 32-bit process, whose arrays
                    // of bytes start on a multiple of four, and a 32-bit Arm processor sets none that starts so.
                    Span<uint> bits = MemoryMarshal.Cast<ulong, uint>(words.AsSpan());
                    int[] map = maps[p];
                    int[]? number = numbers?[p];
                    DistinctPairs<TValue>.Walk walk = all[p].All();
                    while (walk.Next(out int group, out TValue value))
                    {
                        long offset = number is null ? IntegerValues.AsLong(value) - low : number[(int)IntegerValues.AsLong(value)];
                        ref uint word = ref bits[(map[group] * stride * 2) + (int)(offset >> 5)];
                        uint bit = 1u << (int)offset;

                        // A bit another lane set is read alone: the line stays shared between the cores.
                        if ((Volatile.Read(ref word) & bit) == 0)
                        {
                            Interlocked.Or(ref word, bit);
                        }
                    }
                },
                degree,
                cancellationToken).ConfigureAwait(false);
            int pieces = Math.Min(parts, groups);
            await SideBySide.RunAsync(
                pieces,
                piece =>
                {
                    int end = (int)((long)groups * (piece + 1) / pieces);
                    for (int group = (int)((long)groups * piece / pieces); group < end; group++)
                    {
                        long count = 0;
                        foreach (ulong word in words.AsSpan(group * stride, stride))
                        {
                            count += BitOperations.PopCount(word);
                        }

                        counts[group] = count;
                    }
                },
                degree,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Blocks.Return(words);
            memory?.LetGo(held);
        }
    }

    /// <summary>Gives back the blocks <see cref="CutAsync"/> made, once read.</summary>
    internal static void Return((Block<int> Placed, int[] Starts)[] cuts) => Array.ForEach(cuts, static cut => Blocks.Return(cut.Placed));

    /// <summary>
    /// Whether every lane's pairs, as <paramref name="starts"/> place them in <paramref name="parts"/> parts, leave one part
    /// more than twice the average part's: cut by group, a group that holds a large share of the pairs puts them all in
    /// its part, which one worker makes distinct, its table held whole, while the others are idle. Cut by the pairs' hash
    /// instead, the parts are even.
    /// </summary>
    internal static bool Lopsided(int[][] starts, int parts)
    {
        long total = 0;
        long most = 0;
        for (int part = 0; part < parts; part++)
        {
            long held = 0;
            foreach (int[] lane in starts)
            {
                held += lane[part + 1] - lane[part];
            }

            total += held;
            most = Math.Max(most, held);
        }

        return most * parts > 2 * total;
    }

    /// <summary>The pairs' numbers, part after part, as <paramref name="partOf"/> and <paramref name="starts"/> place them.</summary>
    private static Block<int> Place(Block<int> partOf, int[] starts)
    {
        int[] next = starts[..^1];
        Block<int> placed = Blocks.Rent<int>(partOf.Length);
        for (int number = 0; number < partOf.Length; number++)
        {
            placed[next[partOf[number]]++] = number;
        }

        return placed;
    }
}

/// <summary>Work items run side by side on the lanes of the session's, the caller's among them.</summary>
internal static class SideBySide
{
    /// <summary>Runs <paramref name="work"/> on items 0 to <paramref name="count"/> − 1, on up to <paramref name="spread"/>'s degree of its lanes.</summary>
    internal static async Task RunAsync(int count, Action<int> work, Execution.Spread spread, CancellationToken cancellationToken) =>
        await Execution.Lanes.ForAsync(spread.Lanes, count, Math.Clamp(spread.Degree, 1, Math.Max(1, count)), work, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// As <see cref="RunAsync(int, Action{int}, Execution.Spread, CancellationToken)"/>, for work that waits on reads: the
    /// caller and workers beside it, each on a lane of the session's it holds, a worker taking the next item as it finishes
    /// one; one failure cancels the others.
    /// </summary>
    internal static async Task RunAsync(int count, Func<int, CancellationToken, ValueTask> work, Execution.Spread spread, CancellationToken cancellationToken) =>
        await Execution.Lanes.ForAsync(spread.Lanes, count, Math.Clamp(spread.Degree, 1, Math.Max(1, count)), work, cancellationToken).ConfigureAwait(false);
}

/// <summary>What the slots and keys merged in parts share: which part holds a group.</summary>
internal static class JoinedParts
{
    /// <summary>The part holding <paramref name="group"/>: the last whose offset is at or below it.</summary>
    internal static int PartOf(int[] offsets, int group)
    {
        int low = 0;
        int high = offsets.Length - 1;
        while (low < high)
        {
            int middle = (low + high + 1) >> 1;
            if (offsets[middle] <= group)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }

    /// <summary>A joined slot or index is read, never stepped nor merged again.</summary>
    internal static InvalidOperationException Read() =>
        new InvalidOperationException("The groups merged in parts are read, not stepped or merged again.");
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

/// <summary>
/// The rows of each group, nulls included, counted in <typeparamref name="TCount"/>: 32 bits where the
/// source's rows stay below 2^32, which no group's count can then pass, 64 where they are not known.
/// </summary>
internal sealed class CountSlot<TCount> : RecordSlot<TCount, long>
    where TCount : unmanaged, IBinaryInteger<TCount>
{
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
