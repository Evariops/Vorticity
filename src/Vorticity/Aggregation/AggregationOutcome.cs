using System;
using System.Threading;
using Vorticity.Buffers;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// The groups of one table, complete, as a result reads them: their keys, their states, and the order they are given in. The
/// whole of a result, or a packet of it (<see cref="PacketParts"/>).
/// </summary>
internal sealed class AggregationOutcome
{
    private readonly AggregationPlan _plan;
    private readonly AggregateSlot[] _slots;
    private readonly ChosenValues[] _chosen;

    // The means read from the slots of sums, by the sum's slot, made on the first read.
    private AggregateSlot?[]? _views;

    // The block the last operator on the groups left them in, and that of their first order: theirs until LetGo.
    private Block<int> _operated;
    private Block<int> _lent;

    /// <summary>
    /// The groups of <paramref name="keys"/> in their states, given in the first <paramref name="count"/> of
    /// <paramref name="order"/>, every one by default.
    /// </summary>
    internal AggregationOutcome(AggregationPlan plan, AggregateSlot[] slots, GroupKeys? keys, Block<int> order, int count = -1)
    {
        _plan = plan;
        _slots = slots;
        Keys = keys;
        (Order, Count) = (order, count < 0 ? order.Length : count);
        _chosen = plan.Chosen.Length == 0 ? [] : new ChosenValues[plan.Chosen.Length];
        for (int c = 0; c < _chosen.Length; c++)
        {
            _chosen[c] = plan.Chosen[c].CreateValues();
        }
    }

    internal AggregationPlan Plan => _plan;

    /// <summary>
    /// The room of the lane that reads the groups: what it chooses them, orders them and builds their batches in. Null outside
    /// a query's memory, a settled answer's.
    /// </summary>
    internal Room? Room { get; set; }

    /// <summary>What the blocks taken to read the groups are charged to.</summary>
    internal MemoryAccount Account => Room?.Account ?? MemoryAccount.Kept;

    /// <summary>
    /// The groups in the order they are given, its first <see cref="Count"/>; the one group of an aggregation without a key.
    /// A block of the pool is longer.
    /// </summary>
    internal Block<int> Order { get; private set; }

    /// <summary>The groups given: the first ones of <see cref="Order"/>.</summary>
    internal int Count { get; private set; }

    /// <summary>The stream's table the groups are the closed ones of, which keeps what they are read with; null for any other.</summary>
    internal AggregationPartition? Stream { get; private init; }

    internal GroupKeys? Keys { get; }

    /// <summary>
    /// The groups of a table, every one, in the order they were numbered: an order is asked for, with <c>OrderBy</c>. Under the
    /// tests' <see cref="AggregationPlan.ShuffledOrder"/>, in one the process's seed and their count draw, the same for two
    /// identical queries of a process; but for groups <paramref name="ordered"/> before they were numbered, a chunk of a result.
    /// </summary>
    /// <exception cref="VortexMemoryException">The room has no place for the order now (<see cref="Paging.Room.IsRefused"/>).</exception>
    internal static AggregationOutcome Of(AggregationPlan plan, AggregateSlot[] slots, GroupKeys? keys, Room? room, bool ordered = false)
    {
        int count = keys?.Count ?? 1;
        Block<int> order = Blocks.Rent<int>(room?.Account ?? MemoryAccount.Kept, Math.Max(1, count));
        for (int g = 0; g < count; g++)
        {
            order[g] = g;
        }

        if (AggregationPlan.ShuffledOrder && !ordered && count > 1)
        {
            new Random(unchecked((int)(MergeHash.Seed ^ (ulong)count))).Shuffle(order.AsSpan(0, count));
        }

        return new AggregationOutcome(plan, slots, keys, order, count) { Room = room, _lent = order };
    }

    /// <summary>The groups of <paramref name="stream"/> as it is now, none of them yet (<see cref="Take"/>).</summary>
    internal static AggregationOutcome Of(AggregationPartition stream) =>
        new AggregationOutcome(stream.Plan, stream.Slots, stream.Keys, default, 0) { Stream = stream };

    /// <summary>Whether it reads the table its stream has now, rather than one that went to pages since.</summary>
    internal bool IsCurrent => ReferenceEquals(_slots, Stream!.Slots) && ReferenceEquals(Keys, Stream.Keys);

    /// <summary><paramref name="groups"/> of the stream's table, in that order, the last ones let go of: those it closed.</summary>
    /// <exception cref="VortexMemoryException">The room has no place for them now (<see cref="Paging.Room.IsRefused"/>).</exception>
    internal void Take(ReadOnlySpan<int> groups, Room? room)
    {
        Block<int> order = Blocks.Rent<int>(room?.Account ?? MemoryAccount.Kept, Math.Max(1, groups.Length));
        groups.CopyTo(order);
        (Room, _lent, Order, Count) = (room, order, order, groups.Length);
    }

    /// <summary>
    /// Holds <paramref name="groups"/>, the groups an operator on groups left in a block of the pool; the block the operator
    /// before it left, which it read, goes back now.
    /// </summary>
    internal void HoldOperated(Block<int> groups)
    {
        if (!_operated.IsDefault && !_operated.SameBytes(groups))
        {
            Blocks.Return(Account, _operated);
        }

        _operated = groups;
    }

    /// <summary>Lets go of all the reading of the groups took: the rows of the chosen ones, their orders. Their table stays.</summary>
    internal void LetGo()
    {
        LetChosen();
        HoldOperated(default);
        Blocks.Return(Account, _lent);
        _lent = default;
    }

    internal AggregateSlot SlotOf(IAggregateNode node)
    {
        int index = _plan.IndexOf(node);
        if (index >= 0)
        {
            return _slots[index];
        }

        // Made on the first read, which the chunks of a top-k may make at once.
        foreach ((AggregateIdentity mean, int sum) in _plan.Shares)
        {
            if (mean.Equals(node.Identity))
            {
                AggregateSlot?[] views = Volatile.Read(ref _views) ?? Interlocked.CompareExchange(ref _views, new AggregateSlot?[_slots.Length], null) ?? _views!;
                return Volatile.Read(ref views[sum]) ?? Interlocked.CompareExchange(ref views[sum], new MeanView((IMeanSlot)_slots[sum]), null) ?? views[sum]!;
            }
        }

        throw new InvalidOperationException($"'{node}' belongs to another aggregation.");
    }

    /// <summary>Whether the rows chosen in every group given are read: an operator on the groups asked for them.</summary>
    internal bool ChosenRead { get; set; }

    /// <summary>The values of the chosen rows let go: those of a batch, once it is built, or of the table's.</summary>
    internal void LetChosen()
    {
        ChosenRead = false;
        foreach (ChosenValues chosen in _chosen)
        {
            chosen.Release();
        }
    }

    /// <summary>The values of a column of chosen rows, as the last fetch left them.</summary>
    internal ChosenValues ChosenOf(IChosenColumn column)
    {
        IChosenColumn[] chosen = _plan.Chosen;
        for (int c = 0; c < chosen.Length; c++)
        {
            if (string.Equals(chosen[c].Key, column.Key, StringComparison.Ordinal))
            {
                return _chosen[c];
            }
        }

        throw new InvalidOperationException($"'{column}' belongs to another aggregation.");
    }
}

/// <summary>The answer of an aggregation without a key, read whole: its one group, and the memory it lies in.</summary>
internal sealed class AggregationAnswer(AggregationOutcome outcome, AggregationPartition? table, Work work) : IDisposable
{
    internal AggregationOutcome Outcome => outcome;

    /// <summary>Lets go of the group, then of all the query held.</summary>
    public void Dispose()
    {
        outcome.LetGo();
        table?.Dispose();
        outcome.Plan.Ended(work);
        work.Dispose();
    }
}
