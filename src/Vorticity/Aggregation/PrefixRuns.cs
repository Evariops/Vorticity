using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// What a table of prefixes asks before it grows: its step holds the growth ahead, which the table's blocks then draw on.
/// </summary>
internal sealed class PrefixRoom(QueryMemory memory, MemoryStep step)
{
    /// <summary>Whether what comes next goes on without room: nothing would make it, and the table is as small as it gets.</summary>
    internal bool Past { get; set; }

    /// <summary>Whether <paramref name="growth"/> bytes are held ahead, or need not be; false, and nothing more held, when the table is to be written first.</summary>
    internal bool For(long growth) =>
        growth <= step.Ahead || Past || (growth != long.MaxValue && memory.CanGrow(growth - step.Ahead) && step.Holds(growth));

    /// <summary>What was asked for is folded: what no block drew goes back.</summary>
    internal void Taken()
    {
        Past = false;
        if (step.Ahead > 0)
        {
            step.GiveBackAhead();
        }
    }

    /// <summary>Waits for <paramref name="growth"/> in turn, for a table too small to be worth writing: past the budget once nothing else would make the room.</summary>
    internal async ValueTask WaitAsync(long growth, CancellationToken cancellationToken) =>
        Past = growth == long.MaxValue || !await step.HoldAsync(growth, cancellationToken).ConfigureAwait(false);
}

/// <summary>A run of a question's prefixes in the scratch: the nodes of a table, a parent before its children, siblings in the order of their elements.</summary>
/// <param name="File">Its file.</param>
/// <param name="Start">Where it starts there.</param>
/// <param name="Bytes">Its bytes.</param>
internal readonly record struct PrefixRun(SpillFile File, long Start, long Bytes);

/// <summary>A lane's table of prefixes, and the file it writes it to when memory lacks for it.</summary>
internal sealed class PrefixLane(PrefixRuns runs, int measures, QueryMemory memory)
{
    private SpillFile? _file;

    internal PrefixTable Table { get; } = new PrefixTable(measures, memory);

    /// <summary>The table written as a run, then empty, in its first blocks.</summary>
    internal async ValueTask WriteAsync(CancellationToken cancellationToken)
    {
        await runs.WriteAsync(Table, _file ??= runs.NewFile(), cancellationToken).ConfigureAwait(false);
        Table.Restart();
    }
}

/// <summary>
/// The tables of prefixes a question wrote to the scratch, for want of memory to hold them, read back as one: each a run of
/// its nodes in the one order every run shares, so that the runs merge a node at a time, and the rows and the sums of a prefix
/// that several hold add up as it goes by.
/// </summary>
/// <remarks>
/// A node goes to its run with its depth and its element, not its path: the path is that of the nodes before it. Of the nodes
/// the runs stand on, the deepest comes first, then the one of the least element. Each one's parent is on the path of the node
/// given last, or is that node: the runs gave every node before it. A deeper one is then below a child of that path which the
/// others come after.
/// </remarks>
internal sealed class PrefixRuns(VortexSessionOptions options, QueryMemory memory, int measures, int lists, int lanes) : IDisposable
{
    /// <summary>The runs merged at once at most: the first of them all is looked for among as many at each node.</summary>
    private const int MostRuns = 64;

    private readonly SpillScope _scope = new SpillScope(options, memory);
    private readonly Lock _gate = new Lock();
    private List<PrefixRun> _runs = [];

    /// <summary>The runs written and not merged.</summary>
    internal int Count => _runs.Count;

    /// <summary>The runs written, those merged since included.</summary>
    internal int Written => _scope.Runs;

    /// <summary>
    /// Whether <paramref name="table"/> is worth writing for the room it gives back: more than half of its first blocks, and
    /// a lane's part of a sixteenth of the budget. A smaller one waits for its room: written each time others filled the budget,
    /// it made thousands of runs.
    /// </summary>
    internal bool Worth(PrefixTable table) => table.Count > PrefixTable.FirstNodes / 2 && table.Held >= memory.Ceiling / 16 / lanes;

    internal SpillFile NewFile() => _scope.NewFile();

    /// <summary><paramref name="table"/> written to <paramref name="file"/> as a run: it finds no path after, until it is cleared.</summary>
    internal async ValueTask WriteAsync(PrefixTable table, SpillFile file, CancellationToken cancellationToken)
    {
        table.Link(lists);
        SpillBuffer buffer = SpillBuffer.Writing(memory, lanes);
        try
        {
            long start = file.Length;
            int depth = 0;
            for (int node = 0; node >= 0;)
            {
                node = table.Write(node, ref depth, buffer);
                await file.AppendAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
                buffer.Clear();
            }

            Add(new PrefixRun(file, start, file.Length - start));
        }
        finally
        {
            buffer.Release();
        }
    }

    private void Add(PrefixRun run)
    {
        lock (_gate)
        {
            _runs.Add(run);
        }

        _scope.Ran(run.Bytes);
    }

    /// <summary>
    /// The runs as one, a page of each in memory: merged by levels first, each writing their nodes once, while they are more
    /// than a quarter of the budget holds a page of, or than there is room for now.
    /// </summary>
    internal async ValueTask<PrefixMerge> OpenAsync(CancellationToken cancellationToken)
    {
        int page = SpillBuffer.PageOf(memory, lanes: 2);
        int most = (int)Math.Clamp(memory.Ceiling / 4 / page, 2, MostRuns);
        using MemoryStep step = memory.Step();
        while (true)
        {
            int count = _runs.Count;
            int merged = await step.HoldRunsAsync(Math.Min(most, count), Blocks.BytesFor<byte>(page), cancellationToken).ConfigureAwait(false);
            if (merged >= count)
            {
                return new PrefixMerge(_runs, measures, lists, page, memory, step);
            }

            await LevelAsync(merged, page, step, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Every <paramref name="most"/> runs merged into one, in a file of the level's own; the files no run is left in gone.</summary>
    private async ValueTask LevelAsync(int most, int page, MemoryStep step, CancellationToken cancellationToken)
    {
        List<PrefixRun> before = _runs;
        SpillFile file = NewFile();
        _runs = [];
        SpillBuffer buffer = SpillBuffer.Writing(memory, lanes);
        try
        {
            for (int first = 0; first < before.Count; first += most)
            {
                int count = Math.Min(most, before.Count - first);
                if (count == 1)
                {
                    _runs.Add(before[first]);
                    continue;
                }

                long start = file.Length;
                using (PrefixMerge merge = new PrefixMerge(before.GetRange(first, count), measures, lists, page, memory, step))
                {
                    do
                    {
                        while (merge.TryNext())
                        {
                            PrefixTable.Record(buffer, merge.Depth, merge.Rows, merge.EndingRows, merge.Sums, merge.EndingSums, merge.Element);
                            if (buffer.Full)
                            {
                                await file.AppendAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
                                buffer.Clear();
                            }
                        }
                    }
                    while (await merge.FillAsync(cancellationToken).ConfigureAwait(false));
                }

                if (buffer.Length > 0)
                {
                    await file.AppendAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
                    buffer.Clear();
                }

                Add(new PrefixRun(file, start, file.Length - start));
            }
        }
        finally
        {
            buffer.Release();
        }

        foreach (PrefixRun run in before)
        {
            if (!_runs.Exists(left => ReferenceEquals(left.File, run.File)))
            {
                run.File.Dispose();
            }
        }
    }

    /// <summary>The runs gone, their files with them.</summary>
    public void Dispose()
    {
        _runs.Clear();
        _scope.Dispose();
    }
}

/// <summary>
/// Several runs of prefixes read as one (<see cref="PrefixRuns"/>), a node at a time: <see cref="TryNext"/> while the pages
/// in memory hold the next, <see cref="FillAsync"/> for the page that lacks, until it gives none.
/// </summary>
internal sealed class PrefixMerge : IDisposable
{
    private readonly int _lists;
    private readonly Cursor[] _all;

    // The runs not read to their end, the first ones; and those that stand on the node given last, the first of them to go on.
    private readonly Cursor[] _cursors;
    private readonly Cursor[] _on;
    private int _live;
    private int _behind;
    private readonly Int128[] _sums;
    private readonly Int128[] _endingSums;

    internal PrefixMerge(List<PrefixRun> runs, int measures, int lists, int page, QueryMemory memory, MemoryStep step)
    {
        _lists = lists;
        _sums = new Int128[measures];
        _endingSums = new Int128[measures];
        _all = new Cursor[runs.Count];
        for (int r = 0; r < _all.Length; r++)
        {
            _all[r] = new Cursor(runs[r], Blocks.RentOn<byte>(memory, step, page), PrefixTable.RecordBytes(measures), memory);
        }

        _cursors = [.. _all];
        _on = [.. _all];
        _live = _all.Length;
        _behind = _all.Length;
    }

    /// <summary>The node's depth, the root's 0.</summary>
    internal int Depth { get; private set; }

    /// <summary>The rows through the node.</summary>
    internal long Rows { get; private set; }

    /// <summary>The rows whose lists end at the node.</summary>
    internal long EndingRows { get; private set; }

    /// <summary>The sums of the measures over the rows through the node.</summary>
    internal ReadOnlySpan<Int128> Sums => _sums;

    /// <summary>The sums of the measures over the rows whose lists end at the node.</summary>
    internal ReadOnlySpan<Int128> EndingSums => _endingSums;

    /// <summary>The bytes of the node's element, until the next node; none for the root.</summary>
    internal ReadOnlySpan<byte> Element => _on[0].Element;

    /// <summary>The next node; false when a run's next one is not in memory, or past the last (<see cref="FillAsync"/>).</summary>
    internal bool TryNext()
    {
        for (; _behind > 0; _behind--)
        {
            if (!_on[_behind - 1].TryNext())
            {
                return false;
            }
        }

        if (_live == 0)
        {
            return false;
        }

        _on[0] = _cursors[0];
        int same = 1;
        for (int c = 1; c < _live; c++)
        {
            Cursor cursor = _cursors[c];
            int order = Compare(cursor, _on[0]);
            if (order <= 0)
            {
                same = order < 0 ? 0 : same;
                _on[same++] = cursor;
            }
        }

        Depth = _on[0].Depth;
        (Rows, EndingRows) = (0, 0);
        _sums.AsSpan().Clear();
        _endingSums.AsSpan().Clear();
        for (int c = 0; c < same; c++)
        {
            (long rows, long endingRows) = _on[c].AddTo(_sums, _endingSums);
            Rows += rows;
            EndingRows += endingRows;
        }

        _behind = same;
        return true;
    }

    /// <summary>Reads the page <see cref="TryNext"/> lacked; false once every run is read.</summary>
    internal async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
    {
        if (_behind == 0)
        {
            return false;
        }

        Cursor lacking = _on[_behind - 1];
        if (!await lacking.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            int at = Array.IndexOf(_cursors, lacking, 0, _live);
            _cursors[at] = _cursors[--_live];
            _behind--;
        }

        return true;
    }

    /// <summary>The deepest first, then the one of the least element: <see cref="PrefixRuns"/> says why.</summary>
    private int Compare(Cursor left, Cursor right)
    {
        if (left.Depth != right.Depth)
        {
            return right.Depth.CompareTo(left.Depth);
        }

        return left.Lead != right.Lead ? left.Lead.CompareTo(right.Lead)
            : left.Depth == 0 ? 0 : PrefixTable.CompareElements(left.Element, right.Element, _lists);
    }

    /// <summary>The pages given back.</summary>
    public void Dispose()
    {
        foreach (Cursor cursor in _all)
        {
            cursor.Dispose();
        }

        _live = 0;
        _behind = 0;
    }

    /// <summary>A run, a page of it in memory, on one of its nodes.</summary>
    private sealed class Cursor(PrefixRun run, Block<byte> page, int head, QueryMemory memory) : IDisposable
    {
        private Block<byte> _page = page;
        private long _read;
        private int _at;
        private int _held;

        // The bytes of the node it stands on; 0 once they are passed.
        private int _node;

        internal int Depth { get; private set; }

        internal ulong Lead { get; private set; }

        internal ReadOnlySpan<byte> Element => _page.AsSpan(_at + head, _node - head);

        /// <summary>The run's next node; false when its bytes are not all in memory.</summary>
        internal bool TryNext()
        {
            _at += _node;
            _node = 0;
            int bytes = NodeBytes();
            if (bytes == 0 || bytes > _held - _at)
            {
                return false;
            }

            _node = bytes;
            Depth = MemoryMarshal.Read<int>(_page.AsSpan(_at, sizeof(int)));
            Lead = PrefixTable.Lead(Element);
            return true;
        }

        /// <summary>The node's rows and those that end at it, its sums added to <paramref name="sums"/> and <paramref name="endingSums"/>.</summary>
        internal (long Rows, long EndingRows) AddTo(Span<Int128> sums, Span<Int128> endingSums)
        {
            ReadOnlySpan<byte> node = _page.AsSpan(_at, head);
            ReadOnlySpan<Int128> held = MemoryMarshal.Cast<byte, Int128>(node[24..]);
            for (int m = 0; m < sums.Length; m++)
            {
                sums[m] += held[m];
                endingSums[m] += held[sums.Length + m];
            }

            return (MemoryMarshal.Read<long>(node[8..]), MemoryMarshal.Read<long>(node[16..]));
        }

        /// <summary>The bytes of the node at the page's place, 0 when its head is not whole there.</summary>
        private int NodeBytes() => _held - _at < head ? 0 : head + MemoryMarshal.Read<int>(_page.AsSpan(_at + sizeof(int), sizeof(int)));

        /// <summary>Reads on, the bytes left of the page kept first; false at the run's end.</summary>
        internal async ValueTask<bool> ReadAsync(CancellationToken cancellationToken)
        {
            int left = _held - _at;
            if (_read == run.Bytes)
            {
                return left == 0 ? false : throw new InvalidDataException("A run of prefixes ends in the middle of one.");
            }

            int needed = Math.Max(NodeBytes(), head);
            if (needed > _page.Length)
            {
                Block<byte> larger = Blocks.RentOn<byte>(memory, (int)Math.Min(Array.MaxLength, BitOperations.RoundUpToPowerOf2((uint)needed)));
                _page.AsSpan(_at, left).CopyTo(larger);
                Blocks.Return(memory, _page);
                _page = larger;
            }
            else
            {
                _page.AsSpan(_at, left).CopyTo(_page.AsSpan(0, left));
            }

            int count = (int)Math.Min(_page.Length - left, run.Bytes - _read);
            _at = 0;
            _held = left;
            await run.File.ReadAsync(run.Start + _read, _page.Bytes.AsMemory(left, count), cancellationToken).ConfigureAwait(false);
            _read += count;
            _held = left + count;
            return true;
        }

        public void Dispose()
        {
            Blocks.Return(memory, _page);
            _page = default;
            _at = _held = _node = 0;
        }
    }
}

/// <summary>
/// The prefixes of a question a table at a time: the one that holds them all, or, from the runs they were written in, as many
/// as a part of the budget holds, below the nodes of the path that leads to the first of them.
/// </summary>
internal sealed class PrefixPieces : IDisposable
{
    /// <summary>The nodes a piece is cut at the fewest, however little memory there is, beside the path that leads to them.</summary>
    private const int LeastNodes = 64;

    private readonly QueryMemory _memory;
    private readonly PrefixRuns? _runs;
    private PrefixMerge? _merge;
    private bool _pending;
    private bool _ended;

    // The nodes of the path of the node read last, by their depth; and the elements of a path carried from a piece to the next.
    private ScratchBlock<int> _path;
    private readonly SpillBuffer _carried;

    /// <summary>The one piece <paramref name="table"/> is, which goes with it.</summary>
    internal PrefixPieces(PrefixTable table, QueryMemory memory)
    {
        _memory = memory;
        _carried = SpillBuffer.Growing(memory);
        Table = table;
    }

    /// <summary>The pieces of <paramref name="runs"/>, of <paramref name="measures"/> measures.</summary>
    internal PrefixPieces(PrefixRuns runs, int measures, QueryMemory memory)
    {
        _memory = memory;
        _runs = runs;
        _carried = SpillBuffer.Growing(memory);
        Table = new PrefixTable(measures, memory);
    }

    /// <summary>Whether one table holds every prefix.</summary>
    internal bool Whole => _runs is null;

    /// <summary>The piece's nodes, from <see cref="First"/> on; those before it lead to them, and are of the piece before.</summary>
    internal PrefixTable Table { get; }

    /// <summary>The first node of the piece.</summary>
    internal int First { get; private set; }

    /// <summary>The next piece; false past the last.</summary>
    internal async ValueTask<bool> NextAsync(CancellationToken cancellationToken)
    {
        if (_ended)
        {
            return false;
        }

        if (_runs is null)
        {
            _ended = true;
            return true;
        }

        _merge ??= await _runs.OpenAsync(cancellationToken).ConfigureAwait(false);
        Carry();
        long most = _memory.Ceiling / 4;
        using MemoryStep step = _memory.Step();
        PrefixRoom room = new PrefixRoom(_memory, step);
        Table.Step = step;
        try
        {
            do
            {
                while (_pending || _merge.TryNext())
                {
                    long growth = Table.GrowthFor(1, 1, _merge.Element.Length);
                    if (growth > 0)
                    {
                        bool cuts = Table.Count - First >= Math.Max(First, LeastNodes);
                        if (cuts && (Table.Held + growth > most || !room.For(growth)))
                        {
                            _pending = true;
                            return true;
                        }

                        if (!room.For(growth))
                        {
                            _pending = true;
                            await room.WaitAsync(growth, cancellationToken).ConfigureAwait(false);
                        }
                    }

                    Take();
                    _pending = false;
                    if (growth > 0)
                    {
                        room.Taken();
                    }
                }
            }
            while (await _merge.FillAsync(cancellationToken).ConfigureAwait(false));
        }
        finally
        {
            Table.Step = null;
        }

        _ended = true;
        return Table.Count > First;
    }

    /// <summary>The table emptied for the next piece, the path that leads to its first node put back.</summary>
    private void Carry()
    {
        if (!_pending)
        {
            return;
        }

        int depth = _merge!.Depth;
        _carried.Clear();
        for (int level = 1; level < depth; level++)
        {
            _carried.WriteBytes(Table.Element(_path[level]));
        }

        Table.Clear();
        SpillReader elements = new SpillReader(_carried.Span(_carried.Length));
        for (int level = 1; level < depth; level++)
        {
            _path[level] = Table.Child(_path[level - 1], elements.Bytes());
        }

        First = Math.Max(depth, 1);
    }

    /// <summary>The node the runs stand on, in the table.</summary>
    private void Take()
    {
        PrefixMerge merge = _merge!;
        int depth = merge.Depth;
        Scratch.GrowKeeping(ref _path, depth + 1);
        int node = depth == 0 ? 0 : Table.Child(_path[depth - 1], merge.Element);
        _path[depth] = node;
        Table.Add(node, merge.Rows, merge.Sums, ending: false);
        Table.Add(node, merge.EndingRows, merge.EndingSums, ending: true);
    }

    public void Dispose()
    {
        _merge?.Dispose();
        _merge = null;
        _ended = true;
        Scratch.Return(ref _path);
        _carried.Release();
        Table.Release();
    }
}
