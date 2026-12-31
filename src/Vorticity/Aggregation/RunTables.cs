using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Layouts;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// One table a run of an integer key's values, which every lane of a pass folds its rows into: each group is held once, whichever
/// lanes meet it, and nothing is left to merge.
/// </summary>
/// <remarks>
/// <para>
/// A lane cuts its batch by run (<see cref="RowsByRun"/>) and folds each part into the run's table, which one lane has at a time.
/// It passes over those the others have, and comes back to them.
/// </para>
/// <para>
/// A table a lane costs less while they are few: no row moves. Sixteen of them, each of the whole span, were 640 MB for five
/// million values, whose writes and merge took 127 ms of twenty million rows, where these take 71.
/// </para>
/// </remarks>
internal sealed class RunTables : IDisposable
{
    /// <summary>The runs at most: a batch has a few hundred rows for each, which one call folds.</summary>
    private const int MostRuns = 128;

    private readonly AggregationPartition _kind;
    private readonly Run[] _runs;

    // Where the next batch begins, so that lanes that come together do not all want the first run.
    private int _first;

    /// <summary>Empty tables like <paramref name="kind"/>, which is theirs, one for each run of <paramref name="packets"/>.</summary>
    internal RunTables(AggregationPartition kind, Packets packets)
        : this(kind, packets, packets.Count)
    {
    }

    /// <summary>Empty tables like <paramref name="kind"/>, which is theirs, for the first <paramref name="count"/> of <paramref name="packets"/>: sections of the rows, each folded by one lane (<see cref="Of(int)"/>).</summary>
    internal RunTables(AggregationPartition kind, Packets packets, int count)
    {
        _kind = kind;
        Packets = packets;
        _runs = new Run[count];
        for (int run = 0; run < _runs.Length; run++)
        {
            _runs[run] = new Run(kind.ForPacket(packets, packet: run));
        }
    }

    /// <summary>The packets the runs are.</summary>
    internal Packets Packets { get; }

    /// <summary>
    /// The runs of a span of <paramref name="span"/> values from <paramref name="least"/> on: of 65 536 values, or of as many as
    /// leave few enough; as many as there may be where the states of so many groups <paramref name="areHeavy"/>, so that no lane
    /// waits for another's.
    /// </summary>
    internal static ValueRuns Of(long least, ulong span, bool areHeavy = false) =>
        new ValueRuns(least, span, Math.Max(areHeavy ? 0 : ValueRuns.CachedShift, System.Numerics.BitOperations.Log2(Math.Max(1, (span - 1) / MostRuns)) + 1));

    /// <summary>The table of section <paramref name="section"/>, for the one lane that folds it.</summary>
    internal AggregationPartition Of(int section) => _runs[section].Table;

    /// <summary>The table of run <paramref name="run"/>, its taker's from now on, once every row is folded; null for a packet of none.</summary>
    internal AggregationPartition? Take(int run) => run < _runs.Length ? _runs[run].Take() : null;

    /// <summary>Folds the rows of <paramref name="cut"/>, whose columns are nodes of <paramref name="arena"/>, each part into its run's table.</summary>
    internal async ValueTask FoldAsync(RowsByRun cut, CanonicalArena arena, CancellationToken cancellationToken)
    {
        int first = (int)((uint)Interlocked.Add(ref _first, 37) % (uint)_runs.Length);
        for (bool waits = false; ; waits = true)
        {
            bool isLeft = false;
            for (int at = 0; at < _runs.Length; at++)
            {
                int run = (first + at) % _runs.Length;
                (int from, int rows) = cut.Of(run);
                if (rows == 0)
                {
                    continue;
                }

                if (!await _runs[run].EnterAsync(waits, cancellationToken).ConfigureAwait(false))
                {
                    isLeft = true;
                    continue;
                }

                try
                {
                    await _runs[run].Table.FoldCutAsync(cut.Slice(arena, from, rows), cut.Nodes, rows, cancellationToken).ConfigureAwait(false);
                }
                finally
                {
                    _runs[run].Leave();
                }

                cut.Done(run);
            }

            if (!isLeft)
            {
                return;
            }
        }
    }

    /// <summary>Lets go of the tables nobody took.</summary>
    public void Dispose()
    {
        foreach (Run run in _runs)
        {
            run.Dispose();
        }

        _kind.Dispose();
    }

    /// <summary>A run's table, and who has it.</summary>
    private sealed class Run(AggregationPartition table) : IDisposable
    {
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1);
        private AggregationPartition? _table = table;

        internal AggregationPartition Table => _table!;

        internal AggregationPartition? Take() => Interlocked.Exchange(ref _table, null);

        /// <summary>Has the table; false when another lane does, unless the caller <paramref name="waits"/>.</summary>
        internal async ValueTask<bool> EnterAsync(bool waits, CancellationToken cancellationToken)
        {
            if (!waits)
            {
                return await _gate.WaitAsync(0, cancellationToken).ConfigureAwait(false);
            }

            await HeldLane.AwaitAsync(new ValueTask(_gate.WaitAsync(cancellationToken))).ConfigureAwait(false);
            return true;
        }

        internal void Leave() => _gate.Release();

        public void Dispose()
        {
            _table?.Dispose();
            _table = null;
            _gate.Dispose();
        }
    }
}

/// <summary>The rows of a batch, run after run of an integer key's values, a lane's: their columns gathered in that order.</summary>
internal sealed class RowsByRun
{
    private readonly CanonicalArena _slices = new CanonicalArena(16, MemoryAccount.Kept);
    private int[] _ends = [];
    private int[] _nodes = [];
    private ScratchBlock<int> _order;
    private ScratchBlock<ushort> _runs;

    /// <summary>The nodes of the last slice, a column each.</summary>
    internal int[] Nodes { get; private set; } = [];

    /// <summary>
    /// Puts the <paramref name="rows"/> rows of <paramref name="nodes"/> in the order of the runs of <paramref name="into"/> their
    /// key <paramref name="keys"/> is in; false when the lane has no room for them, which are then as they were.
    /// </summary>
    internal bool TryCut(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, GroupKeys keys, ValueRuns into)
    {
        Scratch.Grow(ref _runs, rows);
        Span<ushort> runs = _runs.AsSpan(0, rows);
        keys.RunsOf(arena, nodes[0], into, runs);
        if (_ends.Length != into.Count || Nodes.Length != nodes.Length)
        {
            (_ends, _nodes, Nodes) = (new int[into.Count], new int[nodes.Length], new int[nodes.Length]);
        }

        Span<int> ends = _ends;
        ends.Clear();
        foreach (ushort run in runs)
        {
            ends[run]++;
        }

        int start = 0;
        foreach (ref int end in ends)
        {
            (end, start) = (start, start + end);
        }

        Scratch.Grow(ref _order, rows);
        Span<int> order = _order.AsSpan(0, rows);
        for (int row = 0; row < runs.Length; row++)
        {
            order[ends[runs[row]]++] = row;
        }

        try
        {
            for (int c = 0; c < nodes.Length; c++)
            {
                int same = nodes[..c].IndexOf(nodes[c]);
                _nodes[c] = same >= 0 ? _nodes[same] : CanonicalFilter.Apply(arena, nodes[c], order);
            }

            return true;
        }
        catch (VortexMemoryException)
        {
            return false;
        }
    }

    /// <summary>No row is left to fold.</summary>
    internal void Clear() => _ends.AsSpan().Clear();

    /// <summary>Where the rows of run <paramref name="run"/> begin, and how many are left to fold.</summary>
    internal (int From, int Rows) Of(int run)
    {
        if (_ends.Length == 0 || _ends[run] <= 0)
        {
            return (0, 0);
        }

        int from = run == 0 ? 0 : Math.Abs(_ends[run - 1]);
        return (from, _ends[run] - from);
    }

    /// <summary>The rows of run <paramref name="run"/> are folded.</summary>
    internal void Done(int run) => _ends[run] = -_ends[run];

    /// <summary>The columns of <paramref name="rows"/> rows from <paramref name="from"/> on (<see cref="Nodes"/>), in the arena returned, until the next slice.</summary>
    internal CanonicalArena Slice(CanonicalArena arena, int from, int rows)
    {
        _slices.ResetKeepingBlocks();
        for (int c = 0; c < _nodes.Length; c++)
        {
            Nodes[c] = CanonicalSlice.SliceAcross(arena, _slices, _nodes[c], from, rows);
        }

        return _slices;
    }

    /// <summary>Gives the scratch back.</summary>
    internal void Release()
    {
        _slices.Reset();
        Scratch.Return(ref _order);
        Scratch.Return(ref _runs);
    }
}
