using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Paging;

namespace Vorticity.Scanning;

/// <summary>
/// The splits the lanes of an aggregation's pass read ahead past their own share, given up by the lanes whose ranges are all
/// read: a lane's scan of a long range takes them while it reads, and gives them back as its reads land. Each lane was
/// granted its share of what the pass may read ahead, two splits at 32 lanes, and kept it to the end: the last long piece of a
/// pass read its splits two at a time while the others' share lay idle, the 99th percentile per service over S1's last
/// quarter of an hour (QP-6) at the S3 profile 570 ms of round trips one after another.
/// </summary>
/// <remarks>
/// A pass's pool has a number in a table of the process's, which the count of splits a scan reads ahead carries above its
/// own splits (<see cref="Carry"/>), from the pass's lanes to the scans of the objects they read: a field for it in the
/// builders and scans every question makes, beside that count, cost each of them its bytes. A pass gives its number back
/// when it ends (<see cref="Dispose"/>); a scan that meets a number given back reads ahead of its own alone.
/// </remarks>
internal sealed class ReadAheadPool : IDisposable
{
    /// <summary>The splits a lane's scan reads ahead at most, its own share and those it takes: what eight lanes reading two each keep in flight.</summary>
    internal const int Most = 16;

    // The splits a count carries below the pool's number, and the passes that hold a number at once; above them, whether the
    // count is one of a scan of rows, which carries no pool.
    private const int SplitBits = 16;
    private const int Numbers = 255;
    private const int RowsBit = 1 << 24;

    private static readonly ReadAheadPool?[] s_pools = new ReadAheadPool?[Numbers + 1];

    private readonly int _number;
    private readonly int _lanes;
    private int _free;
    private int _finished;

    private ReadAheadPool(int number, int lanes)
    {
        _number = number;
        _lanes = lanes;
    }

    /// <summary>The reads ahead the pass's lanes share, those of one file; null when each lane reads ahead for itself.</summary>
    internal SegmentsAhead? Reads { get; set; }

    /// <summary>The splits no lane holds.</summary>
    internal int Free => Volatile.Read(ref _free);

    /// <summary>A pool numbered in the process's table for a pass of <paramref name="lanes"/> lanes; null when every number is held.</summary>
    internal static ReadAheadPool? Lend(int lanes)
    {
        for (int number = 1; number <= Numbers; number++)
        {
            if (Volatile.Read(ref s_pools[number]) is null)
            {
                ReadAheadPool pool = new ReadAheadPool(number, lanes);
                if (Interlocked.CompareExchange(ref s_pools[number], pool, null) is null)
                {
                    return pool;
                }
            }
        }

        return null;
    }

    /// <summary><paramref name="splits"/> read ahead, carrying <paramref name="pool"/>'s number when there is one.</summary>
    internal static int Carry(int splits, ReadAheadPool? pool) => pool is null || splits <= 0 ? splits : splits | (pool._number << SplitBits);

    /// <summary>
    /// <paramref name="splits"/> read ahead at most by a scan whose rows go to its consumer, which may stop at any batch:
    /// reached as it takes them (<see cref="Reached"/>), where an aggregation's lane reads every split it is given.
    /// </summary>
    internal static int ForRows(int splits) => splits | RowsBit;

    /// <summary>
    /// The splits a scan reads ahead, each of <paramref name="split"/> bytes at most: as many as a pass's lanes keep in flight
    /// together (<see cref="AggregationEngine.TotalAhead"/>), <paramref name="most"/> at most, half as many at a time while
    /// they would take more than a quarter of <paramref name="limit"/>, the bytes its work may ever hold. 0 when that leaves
    /// fewer than two: the scan then reads what it decodes.
    /// </summary>
    /// <remarks>
    /// How far a scan looks, and nothing it is owed: what it reads is counted as it is read (<see cref="Room.Ahead"/>), and
    /// what the memory has no room for then is read in its turn.
    /// </remarks>
    internal static int Within(long limit, long split, int most)
    {
        int ahead = Math.Min(AggregationEngine.TotalAhead(split), most);
        while (ahead >= BatchAsyncEnumerator.ReadAheadSplits && ahead * split > limit / 4)
        {
            ahead /= 2;
        }

        return ahead >= BatchAsyncEnumerator.ReadAheadSplits ? ahead : 0;
    }

    /// <summary>Whether <see cref="ForRows"/> made the count.</summary>
    internal static bool IsForRows(int carried) => (carried & RowsBit) != 0;

    /// <summary>
    /// The splits of at most <paramref name="splits"/> a scan of rows has in flight once its consumer took
    /// <paramref name="delivered"/> batches: two at first, and twice as many at each batch after it. One that stops at its
    /// first batches then read a few splits past them, and one that reads on reaches sixteen at its fourth.
    /// </summary>
    internal static int Reached(int splits, long delivered) =>
        delivered >= 16 ? splits : Math.Min(splits, BatchAsyncEnumerator.ReadAheadSplits << (int)delivered);

    /// <summary>The splits a count <see cref="Carry"/> or <see cref="ForRows"/> made reads ahead of its own.</summary>
    internal static int SplitsOf(int carried) => carried & ((1 << SplitBits) - 1);

    /// <summary>The pool a count <see cref="Carry"/> made carries; null for none, or one whose pass ended.</summary>
    internal static ReadAheadPool? Of(int carried) =>
        (carried >> SplitBits) is int number and > 0 and <= Numbers && Volatile.Read(ref s_pools[number]) is { } pool ? pool : null;

    /// <summary>Gives back a split taken, once its read landed.</summary>
    internal void Give(int splits) => Interlocked.Add(ref _free, splits);

    /// <summary>A lane begins to read whose share went to the others (<see cref="Finished"/>): it comes back as they give theirs.</summary>
    internal void Began(int splits)
    {
        Interlocked.Decrement(ref _finished);
        Give(-splits);
    }

    /// <summary>A lane's ranges are all read: its share of <paramref name="splits"/> goes to the others.</summary>
    internal void Finished(int splits)
    {
        Interlocked.Increment(ref _finished);
        Give(splits);
    }

    /// <summary>
    /// Takes a split to read ahead; false when none is free, or while a quarter of the pass's lanes or more still read. Taken
    /// as lanes finished one by one, a lane's reads ahead filled the reads in flight while lanes still reading waited on
    /// theirs: the routes of one service under 5xx per hour over S1's spans (QP-1) at 32 lanes, 122 → 252 ms at the median.
    /// </summary>
    internal bool TryTake()
    {
        if (Volatile.Read(ref _finished) * 4 < _lanes * 3)
        {
            return false;
        }

        int free = Volatile.Read(ref _free);
        while (free > 0)
        {
            int seen = Interlocked.CompareExchange(ref _free, free - 1, free);
            if (seen == free)
            {
                return true;
            }

            free = seen;
        }

        return false;
    }

    /// <summary>The pass ended: its number goes back to the table, and no split is taken from the pool again.</summary>
    public void Dispose()
    {
        Volatile.Write(ref _free, int.MinValue / 2);
        Interlocked.CompareExchange(ref s_pools[_number], null, this);
    }
}

/// <summary>
/// What the ranges of a stream of groups read, read ahead for all their lanes together: the segments, and the pool that
/// carries them to the lanes' scans.
/// </summary>
internal sealed class PassReads : IAsyncDisposable
{
    private readonly ReadAheadPool _pool;
    private readonly SegmentsAhead _reads;

    private PassReads(ReadAheadPool pool, SegmentsAhead reads)
    {
        _pool = pool;
        _reads = reads;
        pool.Reads = reads;
    }

    /// <summary>What a lane's scan is told it reads ahead (<see cref="ScanSpec.ReadAhead"/>), to find the segments read for it.</summary>
    internal int Splits => ReadAheadPool.Carry(BatchAsyncEnumerator.ReadAheadSplits, _pool);

    /// <summary>
    /// The segments <paramref name="lanes"/> lanes at once ask for as they read <paramref name="ranges"/> of
    /// <paramref name="pass"/>, in that order, in the memory of <paramref name="work"/>; null when nothing is read ahead for them all.
    /// </summary>
    internal static PassReads? Begin(
        ScanSource source, ScanSpec pass, RowRange[] ranges, int lanes, Work work, CancellationToken cancellationToken)
    {
        if (source is not FileScanSource file || file.File.Source.CostsNoRoundTrip || file.ReadAheadBytes(pass) is not (> 0 and var window))
        {
            return null;
        }

        int places = ReadAheadPool.Within(work.Limit, window, AggregationEngine.ReadAheadMost);
        return places > 0 && ReadAheadPool.Lend(lanes) is { } pool
            ? Under(pool, AggregationEngine.ReadsAhead(source, pass.Under(work), ranges, lanes, places, cancellationToken))
            : null;
    }

    /// <summary><paramref name="reads"/> carried by <paramref name="pool"/>, which goes back when there are none.</summary>
    private static PassReads? Under(ReadAheadPool pool, SegmentsAhead? reads)
    {
        if (reads is not null)
        {
            return new PassReads(pool, reads);
        }

        pool.Dispose();
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        _pool.Dispose();
        await _reads.DisposeAsync().ConfigureAwait(false);
    }
}
