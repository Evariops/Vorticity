using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Scanning;

namespace Vorticity.Aggregating;

/// <summary>
/// The rows of a <c>Distinct</c> read on several lanes, for a reader that tells each value where the rows first hold it:
/// each range of rows gives the values its lane had not met in the ranges it took before, in the order of the rows, and the
/// reader takes the ranges in the order of the rows, into the index of the values it told.
/// </summary>
/// <remarks>
/// <para>
/// The values are told in the order one thread meets them in, whatever the lanes. A lane takes its ranges in the order of
/// the rows, so that a value it leaves out of a range is one it gave in a range before, which the reader has taken by then;
/// a value two lanes give is told at the first of the two. What a lane holds is thus never needed for the answer, only to
/// spare the reader a value it has: a lane may start again with nothing.
/// </para>
/// <para>
/// A value crosses to the reader as a lane's spill writes it, a text with its hash, which the reader does not take again.
/// </para>
/// </remarks>
internal sealed class DistinctLanes : IAsyncDisposable
{
    /// <summary>The most values written together, and read back together.</summary>
    internal const int Slice = 16_384;

    /// <summary>
    /// The share of the rows read that the lanes may give the reader. A value given costs it more than a row it reads itself,
    /// looked up alone where a batch's rows are found together. Measured on 2M rows at four lanes: at a three-hundredth of the
    /// rows or fewer given, 200 cities or 1 600 pairs, half the time of the reader's thread alone or less; at a fifth, 100 000
    /// decimals their statistics bound, twice its time, and at a third, 200 000 addresses, nothing won.
    /// </summary>
    private const double MostGiven = 0.125;

    /// <summary>The fewest lanes taken in the place of more: two in the place of four do less than four that decode for one thread.</summary>
    private const int LeastHalved = 4;

    private readonly ScanSource _source;
    private readonly ScanSpec _lane;
    private readonly ScanCounters _metrics;
    private readonly QueryMemory _memory;
    private readonly Func<AggregationPartition> _index;
    private readonly RowRange[] _rows;
    private readonly StreamingRanges<GivenValues> _ranges;

    // The lanes' indexes no range fills now, and the buffers the reader is done with.
    private readonly Lock _gate = new Lock();
    private readonly List<LaneIndex> _free = [];
    private readonly Stack<SpillBuffer> _buffers = [];
    private int _taken;

    internal DistinctLanes(
        ScanSource source, ScanSpec pass, ScanCounters metrics, QueryMemory memory, Func<AggregationPartition> index, RowRange[] rows, int lanes,
        CancellationToken cancellationToken)
    {
        _source = source;
        _lane = pass with { Options = pass.Options with { DegreeOfParallelism = 1, Prefetch = 0 } };
        _metrics = metrics;
        _memory = memory;
        _index = index;
        _rows = rows;
        _ranges = new StreamingRanges<GivenValues>(rows, lanes, source.Session.Lanes, memory, MeetAsync, Let, reads: null, cancellationToken);
    }

    /// <summary>The rows from the first range the reader has not taken on.</summary>
    internal RowRange Rest => new RowRange(_rows[_taken].Start, _rows[^1].End);

    /// <summary>The values the next range gives, which the reader gives back once it <see cref="Took"/> them; null after the last range.</summary>
    internal ValueTask<GivenValues?> NextAsync() => _ranges.NextAsync();

    /// <summary>The values of the range <see cref="NextAsync"/> gave taken, their buffer free for another range.</summary>
    internal void Took(GivenValues given)
    {
        _taken++;
        if (given.Buffer is { } buffer)
        {
            buffer.Clear();
            lock (_gate)
            {
                _buffers.Push(buffer);
            }
        }
    }

    /// <summary>The ranges in flight stopped and awaited, and what the lanes hold given back.</summary>
    public async ValueTask DisposeAsync()
    {
        await _ranges.DisposeAsync().ConfigureAwait(false);
        foreach (LaneIndex lane in _free)
        {
            lane.Partition.LetGo();
        }

        _free.Clear();
        while (_buffers.TryPop(out SpillBuffer? buffer))
        {
            buffer.Release();
        }
    }

    /// <summary>
    /// The lanes worth taking for <paramref name="rows"/> rows after the first <paramref name="read"/>, which held
    /// <paramref name="met"/> values in <paramref name="bytes"/> bytes of index: <paramref name="lanes"/>, or half as many or a
    /// quarter, <see cref="LeastHalved"/> at the fewest, which give the reader fewer values and hold less; one when they
    /// would give it more than <see cref="MostGiven"/> all the same, or pass half of the budget's room.
    /// </summary>
    internal static int Worth(long read, int met, long bytes, double rows, int lanes, QueryMemory memory)
    {
        double values = Values(read, met);
        for (int least = Math.Min(lanes, LeastHalved); lanes >= least && lanes > 1; lanes /= 2)
        {
            // What a lane meets of its share of the rows, were each value as likely at every row.
            double perLane = values * (1 - Math.Exp(-rows / lanes / values));
            if (lanes * perLane <= rows * MostGiven
                && memory.CanGrow((long)Math.Min(long.MaxValue / 4, 2 * (lanes + 1) * (perLane + met) * bytes / Math.Max(met, 1))))
            {
                return lanes;
            }
        }

        return 1;
    }

    /// <summary>
    /// The values a column holds that shows <paramref name="met"/> of them over <paramref name="read"/> rows, were each as
    /// likely at every row: as many as the rows of the greatest source once nearly every row held a new one.
    /// </summary>
    internal static double Values(long read, int met)
    {
        if (met >= 0.98 * read)
        {
            return long.MaxValue;
        }

        // met = v (1 − e^(−read / v)), which grows with v.
        double least = Math.Max(met, 1);
        double most = least;
        while (most * (1 - Math.Exp(-read / most)) < met)
        {
            most *= 2;
        }

        for (int step = 0; step < 40; step++)
        {
            double middle = (least + most) / 2;
            if (middle * (1 - Math.Exp(-read / middle)) < met)
            {
                least = middle;
            }
            else
            {
                most = middle;
            }
        }

        return most;
    }

    /// <summary>The rows of a column of <paramref name="values"/> values read before <paramref name="met"/> of them are met; every row when it holds no more.</summary>
    internal static double RowsBefore(double values, double met) => met >= values ? double.PositiveInfinity : -values * Math.Log(1 - (met / values));

    /// <summary>The values the rows of <paramref name="rows"/> hold that no range their lane took before held.</summary>
    private async Task<GivenValues> MeetAsync(RowRange rows, CancellationToken cancellationToken)
    {
        LaneIndex lane = Take(rows.Start);
        AggregationPartition partition = lane.Partition;
        try
        {
            int before = partition.Keys!.Count;
            await AggregationEngine.RunPartitionAsync(_source, _lane with { Rows = rows }, _metrics, partition, cancellationToken).ConfigureAwait(false);
            int count = partition.Keys.Count - before;
            SpillBuffer? buffer = count > 0 ? Write(partition.Keys, before, count) : null;

            lane.Last = rows.Start;
            lock (_gate)
            {
                _free.Add(lane);
            }

            return new GivenValues(count, buffer);
        }
        catch
        {
            partition.LetGo();
            throw;
        }
    }

    /// <summary>
    /// An index whose ranges all lie before row <paramref name="start"/>, of the ones no range fills: the last a lane left, or
    /// a new one, in the place of one whose ranges lie past it when a lane that started late takes a range before theirs.
    /// </summary>
    private LaneIndex Take(long start)
    {
        LaneIndex? past = null;
        lock (_gate)
        {
            for (int i = _free.Count - 1; i >= 0; i--)
            {
                if (_free[i].Last < start)
                {
                    LaneIndex lane = _free[i];
                    _free.RemoveAt(i);
                    return lane;
                }
            }

            if (_free.Count > 0)
            {
                past = _free[^1];
                _free.RemoveAt(_free.Count - 1);
            }
        }

        past?.Partition.LetGo();
        return new LaneIndex(_index());
    }

    /// <summary>The <paramref name="count"/> values of <paramref name="keys"/> from number <paramref name="from"/> on, <see cref="Slice"/> of them at a time.</summary>
    private SpillBuffer Write(GroupKeys keys, int from, int count)
    {
        SpillBuffer? buffer;
        lock (_gate)
        {
            _buffers.TryPop(out buffer);
        }

        buffer ??= SpillBuffer.Growing(_memory);
        ScratchBlock<int> numbers = ScratchBlock<int>.Rent(Math.Min(count, Slice));
        try
        {
            for (int end = from + count; from < end; from += Slice)
            {
                Span<int> slice = numbers.AsSpan(0, Math.Min(end - from, Slice));
                for (int i = 0; i < slice.Length; i++)
                {
                    slice[i] = from + i;
                }

                keys.WriteKeys(slice, buffer);
            }
        }
        finally
        {
            Scratch.Return(ref numbers);
        }

        return buffer;
    }

    private static void Let(GivenValues given) => given.Buffer?.Release();

    /// <summary>A lane's index, and the first row of the last range it was filled from.</summary>
    private sealed class LaneIndex(AggregationPartition partition)
    {
        internal AggregationPartition Partition { get; } = partition;

        internal long Last { get; set; } = -1;
    }
}

/// <summary>The values a range of rows gives a <c>Distinct</c>'s reader: how many, and the bytes that hold them in the order they were met in, <see cref="DistinctLanes.Slice"/> of them written at a time, null for none.</summary>
internal sealed record GivenValues(int Count, SpillBuffer? Buffer);
