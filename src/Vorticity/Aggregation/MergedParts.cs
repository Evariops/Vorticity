using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Aggregating;

/// <summary>
/// The parts of a group by's result delivered one at a time, each built into its batches and let go
/// before it is handed to the reader: a core's, or a merge's in parts.
/// </summary>
internal abstract class ResultParts
{
    /// <summary>The parts written to the scratch, once known: none for a merge's.</summary>
    internal virtual int Count => 0;

    /// <summary>The batches of the next part, built, the part let go; null past the last.</summary>
    internal abstract ValueTask<PartResult?> NextAsync(CancellationToken cancellationToken);

    /// <summary>The workers stopped and awaited, a consumer leaving early: none touches the query's memory once it is given back.</summary>
    internal abstract ValueTask StopAsync();

    /// <summary>Every part done with, delivered or not.</summary>
    internal abstract void Close();
}

/// <summary>
/// Where the parts of a result delivered one at a time come from, each merged by whoever takes it from
/// a queue: the lanes' tables, or the runs they wrote to the scratch.
/// </summary>
internal abstract class PartSource
{
    private int _taken = -1;

    /// <summary>The parts the merge cuts its groups into: more of them once one was cut again, before that one is merged.</summary>
    internal abstract int Parts { get; }

    /// <summary>Whether a part is left that no one took.</summary>
    internal bool HasMore => Volatile.Read(ref _taken) + 1 < Parts;

    /// <summary>The next part no one took; false when none is left for now.</summary>
    internal bool TryTake(out int part)
    {
        part = Volatile.Read(ref _taken) + 1;
        while (part < Parts)
        {
            int taken = Interlocked.CompareExchange(ref _taken, part, part - 1);
            if (taken == part - 1)
            {
                return true;
            }

            part = taken + 1;
        }

        return false;
    }

    /// <summary>
    /// The part <paramref name="part"/> merged: its keys and slots, and what it reserved and measured of
    /// the query's memory.
    /// </summary>
    /// <exception cref="VortexMemoryException">The budget does not grant the part's table.</exception>
    internal abstract ValueTask<(GroupKeys Keys, AggregateSlot[] Slots, long Reserved, long Measured)> MergeAsync(int part, CancellationToken cancellationToken);

    /// <summary>
    /// The groups of the part <paramref name="part"/>, merged into <paramref name="keys"/>, in the order they are
    /// delivered: every one the keys hold, by default. The first <paramref name="count"/> of a block of the pool the
    /// caller gives back.
    /// </summary>
    internal virtual Block<int> Order(int part, GroupKeys keys, out int count)
    {
        count = keys.Count;
        return AggregationEngine.LentOrder(count);
    }

    /// <summary>What every part reads let go, once: every part is merged, or none will be.</summary>
    internal abstract void Release();

    /// <summary>A part's table let go once its batches are built: its keys' arrays back to the account they came from.</summary>
    internal virtual void LetPartGo(GroupKeys keys, AggregateSlot[] slots) => keys.Release();

    /// <summary>The run's counts once every part is merged, with what the merge itself counted.</summary>
    internal virtual AggregationRun Finished(AggregationRun run) => run;
}

/// <summary>
/// The merge of the lanes' tables in parts (6d1), a part at a time: every partition's groups placed by
/// part beforehand, then each part merged from every partition into a table of its own, its groups
/// reserved before they come, taken from a queue by whoever merges next.
/// </summary>
internal sealed class PartMerge : PartSource
{
    private readonly AggregationPartition[] _partitions;
    private readonly GroupKeys[] _keysOf;
    private readonly Block<int>[] _placed;
    private readonly Block<int>[] _starts;
    private readonly AggregationPlan _plan;
    private readonly AggregateSlot?[] _settled;
    private readonly int[] _inputs;
    private readonly ScanSource _source;
    private readonly QueryMemory _memory;
    private readonly bool _byValue;
    private readonly int _partBits;
    private readonly long _perGroup;
    private readonly Lock _gate = new Lock();
    private long _doneGroups;
    private long _doneEntries;

    internal PartMerge(
        AggregationPartition[] partitions, GroupKeys[] keysOf, Block<int>[] placed, Block<int>[] starts, int parts, AggregationPlan plan, AggregateSlot?[] settled,
        int[] inputs, ScanSource source, QueryMemory memory, bool byValue, long perGroup)
    {
        _partitions = partitions;
        _keysOf = keysOf;
        _placed = placed;
        _starts = starts;
        Parts = parts;
        _plan = plan;
        _settled = settled;
        _inputs = inputs;
        _source = source;
        _memory = memory;
        _byValue = byValue;
        _partBits = System.Numerics.BitOperations.Log2((uint)parts);
        _perGroup = perGroup;
    }

    internal override int Parts { get; }

    internal (GroupKeys Keys, AggregateSlot[] Slots) Empty() => (_keysOf[0].ForPart(), AggregationPartition.NewSlots(_plan, _settled, _source));

    /// <summary>The lanes' tables let go with what they held of the query's memory, their keys and the places of their groups.</summary>
    internal override void Release()
    {
        foreach (AggregationPartition partition in _partitions)
        {
            partition.LetGo();
        }

        // The places of the lanes' groups and where each part's begin, rented from the pool (Cut).
        for (int p = 0; p < _placed.Length; p++)
        {
            Blocks.Return(_placed[p]);
            Blocks.Return(_starts[p]);
        }

        Array.Clear(_keysOf);
        Array.Clear(_placed);
        Array.Clear(_starts);
    }

    /// <summary>
    /// The part's keys, records and slots back to the pool they came from: left to the
    /// collector, every query at 32 lanes made its parts' tables again, 134 MB over two million names.
    /// </summary>
    internal override void LetPartGo(GroupKeys keys, AggregateSlot[] slots)
    {
        keys.Release();
        AggregationPartition.ReleaseSlots(slots);
    }

    /// <summary>
    /// A part's table and slots sized for <paramref name="expected"/> groups and a tenth, its entries at
    /// most: once its second partition is merged, its groups to come at the rate of new groups that
    /// partition brought. Before a part is done, a part reserves what its largest partition sends: groups
    /// nearly all new then grew its table four times at fourteen lanes, each growth placing every group
    /// again; shared ones bring none, and nothing is sized.
    /// </summary>
    private static void SizeFor(GroupKeys keys, AggregateSlot[] slots, long expected, int entries)
    {
        if (expected - keys.Count <= keys.Count / 8)
        {
            return;
        }

        int target = (int)Math.Min(entries, expected + (expected / 10));
        keys.Reserve(target);
        foreach (AggregateSlot slot in slots)
        {
            slot.EnsureGroups(target);
        }
    }

    /// <summary>
    /// The part <paramref name="part"/> merged from every partition: its keys and slots, and what it
    /// reserved and measured of the query's memory, its groups' bytes beside the lanes' tables.
    /// It waits in turn before it takes any of it, a doubling's room held until it is merged, and is never refused once begun.
    /// </summary>
    internal override async ValueTask<(GroupKeys Keys, AggregateSlot[] Slots, long Reserved, long Measured)> MergeAsync(int part, CancellationToken cancellationToken)
    {
        int entries = 0;
        int most = 0;
        for (int p = 0; p < _partitions.Length; p++)
        {
            int sent = _starts[p][part + 1] - _starts[p][part];
            entries += sent;
            most = Math.Max(most, sent);
        }

        // As many groups as its largest partition sends while no part is done, then its entries at the
        // rate of groups to entries the parts done had.
        int reserve = most;
        lock (_gate)
        {
            if (_doneEntries > 0)
            {
                reserve = (int)Math.Clamp(entries * 1.1 * _doneGroups / _doneEntries, most, entries);
            }
        }

        // The part's table reserved before it is built, twice what its groups cost the lanes: a
        // doubling's room, as a lane's table keeps.
        long ahead = 2L * reserve * _perGroup;
        await _memory.TakeInTurnAsync(ahead, cancellationToken).ConfigureAwait(false);
        return Merge(part, entries, most, reserve, ahead);
    }

    private (GroupKeys Keys, AggregateSlot[] Slots, long Reserved, long Measured) Merge(int part, int entries, int most, int reserve, long ahead)
    {
        // The part's table from the pool, counted by no account, as the reservation above stands
        // for it: given back once the part is built (LetPartGo), for the next part or query; and here, with the
        // reservation, when the part fails, its table refused past it among them, which went to the collector.
        GroupKeys? keys = null;
        AggregateSlot[]? slots = null;
        long built = 0;
        try
        {
            keys = _byValue ? _keysOf[0].ForValuePart(part, _partBits, TableArrays.Uncounted) : _keysOf[0].ForPart(TableArrays.Uncounted);
            keys.Reserve(reserve);
            slots = AggregationPartition.NewSlots(_plan, _settled, _source, out _, TableArrays.Uncounted);
            foreach (AggregateSlot slot in slots)
            {
                slot.EnsureGroups(reserve);
            }

            // Where each partition's groups land in the part, the largest partition's share at most, rented
            // from the pool until the part is merged.
            Block<int> map = Blocks.Rent<int>(Math.Max(1, most));
            int merged = 0;
            int sending = 0;
            try
            {
                for (int p = 0; p < _partitions.Length; p++)
                {
                    int from = _starts[p][part];
                    int count = _starts[p][part + 1] - from;
                    if (count == 0)
                    {
                        continue;
                    }

                    ReadOnlySpan<int> groups = _placed[p].AsSpan(from, count);
                    Span<int> into = map.AsSpan(0, count);
                    int before = keys.Count;
                    _keysOf[p].MergeInto(keys, groups, into);
                    for (int s = 0; s < slots.Length; s++)
                    {
                        slots[s].EnsureGroups(keys.Count);
                        if (_inputs[s] != AggregationPartition.Settled)
                        {
                            slots[s].MoveFrom(_partitions[p].Slots[s], groups, into);
                        }
                    }

                    merged += count;
                    if (++sending == 2 && merged < entries)
                    {
                        SizeFor(keys, slots, keys.Count + ((long)(entries - merged) * (keys.Count - before) / count), entries);
                    }
                }
            }
            finally
            {
                Blocks.Return(map);
            }

            // What the part's table came to, no more of what was held for it to grow by: it grows no more. Kept until the part was
            // read, that room was 3 GiB of the 8 a budget had, the other questions waiting for it.
            built = keys.Footprint + AggregateSlot.FootprintOf(slots);
            _memory.Measure(built);
            long more = built - ahead;
            if (more <= 0)
            {
                _memory.Shrink(-more);
            }
            else if (!_memory.TryGrow(more))
            {
                _memory.Count(more);
            }

            lock (_gate)
            {
                _doneGroups += keys.Count;
                _doneEntries += entries;
            }

            return (keys, slots, built, built);
        }
        catch
        {
            _memory.Shrink(ahead);
            _memory.Measure(-built);
            keys?.Release();
            if (slots is not null)
            {
                AggregationPartition.ReleaseSlots(slots);
            }

            throw;
        }
    }
}

/// <summary>
/// The merge of lanes whose keys number one span of values whole (<see cref="GroupKeys.HoldsSpan"/>), a run of the span a
/// part: a group is its value's number in every lane, so that a part adds the records of the others' to the first lane's of
/// the same numbers, and is delivered from there. No key is hashed, looked up nor placed, no table is made for a part, and
/// the values no row met are left where they are, out of the part's order.
/// </summary>
/// <remarks>
/// A count of 2M rows by a key of a million values, at four lanes: each lane numbered the values it met as they came, the
/// merge looked up the groups of every lane, 1.6 million, and the query took as long as on one lane.
/// </remarks>
internal sealed class SpanMerge : PartSource
{
    /// <summary>The words of a part, 64 numbers each: 65 536 groups at most, a few batches of the result.</summary>
    internal const int PartWords = 1024;

    /// <summary>The words merged at a time from every lane: 8 192 groups, whose records stay in a private cache from one lane to the next.</summary>
    internal const int MergedWords = 128;

    private readonly AggregationPartition[] _lanes;
    private readonly AggregationPlan _plan;
    private readonly AggregateSlot?[] _settled;
    private readonly ScanSource _source;
    private readonly int _span;
    private readonly int _words;
    private int _merged;
    private int _toBuild;
    private int _firstGone;

    /// <summary>The merge of <paramref name="lanes"/>, two or more or one alone, into the first of them; their nulls' groups and those past the span now, before a part reads its table.</summary>
    internal SpanMerge(AggregationPartition[] lanes, AggregationPlan plan, AggregateSlot?[] settled, ScanSource source)
    {
        _lanes = lanes;
        _plan = plan;
        _settled = settled;
        _source = source;
        _span = (int)lanes[0].Keys!.ValueSpan!.Value.Span;
        _words = (_span + 63) >> 6;
        Parts = (_words + PartWords - 1) / PartWords;
        _toBuild = Parts;
        for (int lane = 1; lane < lanes.Length; lane++)
        {
            lanes[0].MergePastSpan(lanes[lane]);
        }
    }

    internal override int Parts { get; }

    /// <summary>
    /// The <paramref name="tables"/> that number one span whole, when any other met few rows, whose groups the first of them
    /// then takes one by one; null when none does, or another table holds more. One lane that started late, or for which the
    /// session had none left, had the lanes' merge wait for every span and go over the first's again.
    /// </summary>
    internal static AggregationPartition[]? Of(AggregationPartition[] tables)
    {
        AggregationPartition[] whole = Array.TrueForAll(tables, static table => table.HoldsSpan)
            ? tables
            : Array.FindAll(tables, static table => table.HoldsSpan);
        return whole.Length > 0 && Takes(whole) && Array.TrueForAll(tables, static table => table.HoldsSpan || table.MetFewRows) ? whole : null;
    }

    /// <summary>Whether <paramref name="tables"/> all number one span whole.</summary>
    internal static bool Takes(AggregationPartition[] tables)
    {
        (long, ulong)? span = tables[0].Keys?.ValueSpan;
        foreach (AggregationPartition table in tables)
        {
            if (!table.HoldsSpan || table.Keys!.ValueSpan != span)
            {
                return false;
            }
        }

        return true;
    }

    internal (GroupKeys Keys, AggregateSlot[] Slots) Empty() => (_lanes[0].Keys!.Fresh(), AggregationPartition.NewSlots(_plan, _settled, _source));

    internal override ValueTask<(GroupKeys Keys, AggregateSlot[] Slots, long Reserved, long Measured)> MergeAsync(int part, CancellationToken cancellationToken)
    {
        AggregationPartition first = _lanes[0];
        MergeRun(_lanes, part * PartWords, Math.Min(_words, (part + 1) * PartWords));
        Interlocked.Increment(ref _merged);
        return new ValueTask<(GroupKeys, AggregateSlot[], long, long)>((first.Keys!, first.Slots, 0, 0));
    }

    /// <summary>The groups of the numbers 64 × <paramref name="from"/> to 64 × <paramref name="to"/> of <paramref name="lanes"/>, merged into the first's.</summary>
    internal static void MergeRun(AggregationPartition[] lanes, int from, int to)
    {
        if (lanes.Length == 1)
        {
            return;
        }

        Block<int> numbers = Blocks.Rent<int>(MergedWords << 6);
        for (int at = from; at < to; at += MergedWords)
        {
            for (int lane = 1; lane < lanes.Length; lane++)
            {
                lanes[0].MergeSpan(lanes[lane], at, Math.Min(to, at + MergedWords), numbers);
            }
        }

        Blocks.Return(numbers);
    }

    /// <summary>The numbers of the part's run some row met; after the last run's, the groups past the span.</summary>
    internal override Block<int> Order(int part, GroupKeys keys, out int count)
    {
        int from = part * PartWords;
        int to = Math.Min(_words, from + PartWords);
        int past = part == Parts - 1 ? keys.Count - _span : 0;
        Block<int> order = Blocks.Rent<int>(((to - from) << 6) + past);
        count = keys.TakeMet(keys, from, to, order);
        for (int group = keys.Count - past; group < keys.Count; group++)
        {
            order[count++] = group;
        }

        return order;
    }

    /// <summary>The first lane's table is every part's: it goes once the last is built.</summary>
    internal override void LetPartGo(GroupKeys keys, AggregateSlot[] slots)
    {
        if (Interlocked.Decrement(ref _toBuild) == 0)
        {
            LetFirstGo();
        }
    }

    /// <summary>The other lanes' tables let go; the first's too when parts are left that none will merge, the parts merged being built.</summary>
    internal override void Release()
    {
        for (int lane = 1; lane < _lanes.Length; lane++)
        {
            _lanes[lane].LetGo();
        }

        if (Volatile.Read(ref _merged) < Parts)
        {
            LetFirstGo();
        }
    }

    private void LetFirstGo()
    {
        if (Interlocked.Exchange(ref _firstGone, 1) == 0)
        {
            _lanes[0].LetGo();
        }
    }
}

/// <summary>
/// The parts of a merge in parts delivered one at a time, as a core's are: each part merged and built into its batches by the worker that took it, while the others
/// merge, then let go, its batches handed to the result; and by the result's reader, which merges and
/// builds the next part no worker took rather than wait for one. The lanes' tables go once the last
/// part is merged.
/// </summary>
/// <remarks>
/// A result built on the reader's thread from the merged parts had that thread alone for a sixth to a
/// third of a query at fourteen lanes, once the merge was done; here the first batch comes once the
/// first part is merged.
/// </remarks>
internal sealed class MergedParts : ResultParts
{
    private readonly PartSource _merge;
    private readonly PartBuilder _builder;
    private readonly AggregationPlan _plan;
    private readonly QueryMemory _memory;
    private readonly long _cut;
    private readonly long _started;
    private readonly CancellationTokenSource _stopping;

    // The workers, and what tells that no part is left to them: every one taken, or the merge called off.
    private readonly Execution.GrowingLanes _workers;
    private readonly TaskCompletionSource _taken = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    private ChannelReader<Built>? _built;
    private Built? _handed;
    private long _groups;
    private int _merged;
    private int _lanesGone;
    private bool _closed;

    /// <summary>
    /// The parts of <paramref name="merge"/> merged and built by <paramref name="workers"/> in the
    /// background, a part each ahead of the reader at most, or by the reader alone, a part at a time, with
    /// none; <paramref name="cut"/> bytes of the query's memory, the places of the lanes' groups, given
    /// back with the lanes' tables.
    /// </summary>
    internal MergedParts(
        PartSource merge, PartBuilder builder, int workers, Execution.LaneBudget lanes, AggregationPlan plan, QueryMemory memory, long cut, long started,
        CancellationToken cancellationToken)
    {
        _merge = merge;
        _builder = builder;
        _plan = plan;
        _memory = memory;
        _cut = cut;
        _started = started;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Channel<Built> built = Channel.CreateBounded<Built>(new BoundedChannelOptions(Math.Max(1, workers)) { SingleReader = true });
        _built = built.Reader;
        CancellationToken token = _stopping.Token;

        // Each worker on a lane of the session's it holds while it builds, as many as are free, and one more as another goes
        // free: the reader merges and builds the parts none took.
        // The flow that completes the channel once they ended: its end and its failure are the channel's, which the reader
        // drains to its completion, and it never throws.
        _workers = new Execution.GrowingLanes(
            lanes, workers, _ => PublishAsync(built.Writer, token), () => merge.HasMore && memory is { LineIsEmpty: true, IsShort: false });
        _workers.Begin();
        _ = CompleteAsync(built.Writer);
    }

    internal override async ValueTask<PartResult?> NextAsync(CancellationToken cancellationToken)
    {
        // The part handed before is done with: the memory its table held, which its batches stood for, goes.
        GiveBack(_handed);
        _handed = null;
        if (_built is not { } built)
        {
            return null;
        }

        while (true)
        {
            // A part a worker built; or else the next no worker took, merged and built here rather than
            // wait; or else, every part taken, the wait for those the workers still build. A worker's
            // failure comes out of the wait, the channel completed with it.
            if (built.TryRead(out Built? ready))
            {
                _handed = ready;
                return ready.Result;
            }

            if (_merge.TryTake(out int part))
            {
                _workers.Grow();
                _handed = await BuildAsync(part, cancellationToken).ConfigureAwait(false);
                return _handed.Result;
            }

            _taken.TrySetResult();
            if (!await Execution.HeldLane.AwaitAsync(built.WaitToReadAsync(cancellationToken)).ConfigureAwait(false))
            {
                break;
            }
        }

        // The channel completed: the workers are done, and every part was merged.
        _built = null;
        return null;
    }

    internal override async ValueTask StopAsync()
    {
        GiveBack(_handed);
        _handed = null;
        if (_built is not { } built)
        {
            return;
        }

        // The channel drained until the workers complete it, the batches built given back: the consumer
        // left, and a worker's failure past that point is no one's to see.
        await _stopping.CancelAsync().ConfigureAwait(false);
        _taken.TrySetResult();
        try
        {
            while (await built.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (built.TryRead(out Built? ready))
                {
                    _builder.Give(ready.Result);
                    GiveBack(ready);
                }
            }
        }
        catch (Exception failure) when (failure is not OutOfMemoryException)
        {
            // The merge failed or was called off: the release gives back what it built, and has no one to report to.
            VortexTelemetry.LetGo(failure, "aggregation.release");
        }

        _built = null;
    }

    internal override void Close()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        GiveBack(_handed);
        _handed = null;
        LetLanesGo();
        _stopping.Dispose();
    }

    /// <summary>The parts a worker takes, merged and built, each published once built: the next waits for the reader past a part each ahead.</summary>
    private async Task PublishAsync(ChannelWriter<Built> writer, CancellationToken cancellationToken)
    {
        try
        {
            while (_merge.TryTake(out int part))
            {
                _workers.Grow();
                Built built = await BuildAsync(part, cancellationToken).ConfigureAwait(false);
                try
                {
                    // The reader makes room, which takes a lane to do it.
                    await Execution.HeldLane.AwaitAsync(writer.WriteAsync(built, cancellationToken)).ConfigureAwait(false);
                }
                catch
                {
                    _builder.Give(built.Result);
                    GiveBack(built);
                    throw;
                }

                // The pool's queue: the reader's continuation behind the workers' own gets its turn.
                await Execution.Lanes.YieldBehind();
                await Execution.HeldLane.GiveWayAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // The first failure stops the others, and is the reader's to see.
            await _stopping.CancelAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _taken.TrySetResult();
        }
    }

    /// <summary>
    /// The part merged, then built into its batches and let go; the lanes' tables once the last part is
    /// merged. What its table held of the query's memory stays held until the reader is done with its
    /// batches, which the library's pool holds outside any query's count. A run of a span had no table of its own: its
    /// batches are held for themselves, or the workers ahead of a slow reader would build the last, let the lanes' tables
    /// go, and leave the result still to read counted nowhere.
    /// </summary>
    private async ValueTask<Built> BuildAsync(int part, CancellationToken cancellationToken)
    {
        (GroupKeys keys, AggregateSlot[] slots, long reserved, long measured) = await _merge.MergeAsync(part, cancellationToken).ConfigureAwait(false);

        // The part's order rented from the pool, which counts nothing, as the order the part made did
        // not; given back once the part is built.
        Block<int> order = _merge.Order(part, keys, out int count);

        // The groups the reader counts as it takes each part (GroupBatches); the last part merged reads
        // every part's, each added before its part counted as merged.
        Atomic.Add(ref _groups, count);
        if (Interlocked.Increment(ref _merged) == _merge.Parts)
        {
            if (_plan.LastRun is { } run)
            {
                _plan.LastRun = _merge.Finished(run with { MergeTicks = Stopwatch.GetTimestamp() - _started });
            }

            LetLanesGo();
            _plan.Held(Atomic.Read(ref _groups));
        }

        Built built = new Built(reserved, measured);
        try
        {
            AggregationOutcome outcome = new AggregationOutcome(_plan, slots, keys, AggregationEngine.Shuffled(order, count), count) { Memory = _memory };
            built.Result = await _builder.BuildAsync(outcome, cancellationToken).ConfigureAwait(false);
            Blocks.Return(order);
            if (reserved == 0)
            {
                HoldBatches(built);
            }

            return built;
        }
        catch
        {
            GiveBack(built);
            throw;
        }
        finally
        {
            _merge.LetPartGo(keys, slots);
        }
    }

    /// <summary>
    /// The bytes of a part's batches held until they are delivered or let go. They are written already, beside tables the
    /// query is about to give back: a budget that does not grant them leaves them uncounted rather than fail the query.
    /// </summary>
    private void HoldBatches(Built built)
    {
        long bytes = built.Result.Commit();
        if (bytes > 0 && _memory.TryGrow(bytes))
        {
            _memory.Measure(bytes);
            built.Measured = bytes;
            built.Reserved = bytes;
        }
    }

    /// <summary>What a part's table, or its batches, held of the query's memory given back, once: its batches delivered or let go.</summary>
    private void GiveBack(Built? built)
    {
        if (built is null || Atomic.Exchange(ref built.Reserved, 0) is not (> 0 and long reserved))
        {
            return;
        }

        _memory.Shrink(reserved);
        _memory.Measure(-built.Measured);
    }

    /// <summary>A part's batches, and what its table held of the query's memory until they are done with.</summary>
    private sealed class Built(long reserved, long measured)
    {
        internal long Reserved = reserved;

        internal long Measured { get; set; } = measured;

        internal PartResult Result { get; set; } = null!;
    }

    /// <summary>The lanes' tables let go with what they held of the query's memory, and the places of their groups: once, every part merged or the result done with.</summary>
    private void LetLanesGo()
    {
        if (Interlocked.Exchange(ref _lanesGone, 1) != 0)
        {
            return;
        }

        _merge.Release();
        _memory.Shrink(_cut);
        _memory.Measure(-_cut);
    }

    /// <summary>
    /// The workers awaited once no part is left to one that would come, then the result's channel completed, with their failure
    /// if any, which its reader then throws. It never throws itself.
    /// </summary>
    private async Task CompleteAsync(ChannelWriter<Built> writer)
    {
        Exception? failure = null;
        try
        {
            await _taken.Task.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            await _workers.EndedAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            failure = error;
        }

        writer.TryComplete(failure);
    }
}
