using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Indexes;
using Vorticity.Paging;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>Prefixes in order, in pages, and the bytes of the longest chunk of them.</summary>
internal readonly record struct PrefixRun(Spool Pages, int Longest);

/// <summary>What folds rows into a lane's table of prefixes, and keeps nodes of it from one row to the next.</summary>
internal interface IPrefixFolder
{
    /// <summary>Adds what it kept to <paramref name="table"/>, whose nodes it names no more: the table goes to pages.</summary>
    void Leave(PrefixTable table);
}

/// <summary>
/// A lane's table of prefixes, in a space of its own. Laid out in pages, it leaves its prefixes as a run, in order, and an
/// empty table takes the rows to come.
/// </summary>
internal sealed class PrefixLane : ISpillable, IDisposable
{
    private readonly PrefixRuns _runs;
    private readonly ChunkPager _pager = new ChunkPager();

    // The run being written, and the next node of it.
    private Spool? _run;
    private int _node;
    private int _depth;

    // How many tables it laid out.
    private int _laid;

    /// <summary>An empty lane whose runs go to <paramref name="runs"/>.</summary>
    internal PrefixLane(PrefixRuns runs)
    {
        _runs = runs;
        Space = runs.Work.Open(this);
    }

    /// <summary>What the lane's table is counted in.</summary>
    internal Workspace Space { get; }

    /// <summary>The lane's table; null while it holds nothing.</summary>
    internal PrefixTable? Table { get; private set; }

    /// <summary>What folds rows into it now, if anything.</summary>
    internal IPrefixFolder? Folder { get; set; }

    /// <summary>Has <paramref name="fold"/> fold into the table within steps, as many as it takes to have the room: refused, it goes on from where it was.</summary>
    internal async ValueTask FoldAsync(Action<PrefixTable> fold, CancellationToken cancellationToken)
    {
        while (true)
        {
            using (Step step = await Space.StepAsync(cancellationToken))
            {
                if (TryFold(fold, out bool isFull))
                {
                    return;
                }

                if (!isFull)
                {
                    continue;
                }
            }

            // As many prefixes as a table numbers: they go to pages, for an empty one.
            await Space.EmptyAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private bool TryFold(Action<PrefixTable> fold, out bool isFull)
    {
        isFull = false;
        try
        {
            fold(Table ??= new PrefixTable(_runs.Measures, Space.Account));
            return true;
        }
        catch (VortexMemoryException) when (Space.IsRefused)
        {
            return false;
        }
        catch (VortexUnsupportedException) when (Table is { Count: > PrefixTable.FirstNodes })
        {
            isFull = true;
            return false;
        }
    }

    /// <summary>Folds in the prefixes of <paramref name="other"/>, a lane whose rows are folded, unless they went to pages: it holds none after.</summary>
    internal async ValueTask TakeAsync(PrefixLane other, CancellationToken cancellationToken)
    {
        using (Step step = await other.Space.StepAsync(cancellationToken))
        {
            other.Space.IsPinned = true;
            other.Space.PinnedFor = Space;
        }

        if (other.Table is not { } table)
        {
            return;
        }

        int folded = 0;
        int laid = _laid;
        await FoldAsync(
            own =>
            {
                if (laid != _laid)
                {
                    // The nodes folded so far went to pages: the others follow them, and theirs hold nothing any more.
                    table.Zero(folded);
                    folded = 0;
                    laid = _laid;
                }

                own.Merge(table, ref folded);
            },
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Folds in the trees a source kept of some of its rows.</summary>
    internal async ValueTask TakeAsync(IReadOnlyList<PathAnswered> trees, CancellationToken cancellationToken)
    {
        PathNumbers numbers = default;
        int laid = _laid;
        foreach (PathAnswered answered in trees)
        {
            int folded = 0;
            await FoldAsync(
                own =>
                {
                    if (laid != _laid)
                    {
                        numbers = default;
                        laid = _laid;
                    }

                    // From the first node that is in no table yet: those that lead to it are made again.
                    PathTrees.Fold(own, 0, answered.Counts, answered.Tree, answered.MeasureOf, ref numbers, ref folded);
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the table holds every prefix there is, and few enough to be kept while its reader comes and goes: it stays in
    /// memory from then on. Otherwise its prefixes went to pages with the others.
    /// </summary>
    internal async ValueTask<bool> StaysAsync(CancellationToken cancellationToken)
    {
        await FoldAsync(static _ => { }, cancellationToken).ConfigureAwait(false);
        long sure = _runs.Work.Sure;
        using (Step step = await Space.StepAsync(cancellationToken))
        {
            if (_runs.Count == 0 && Table is not null && Space.Present <= sure / 2)
            {
                Space.IsPinned = true;
                return true;
            }
        }

        await Space.EmptyAsync(cancellationToken).ConfigureAwait(false);
        return false;
    }

    /// <inheritdoc/>
    bool ISpillable.ToPages(in Step step)
    {
        if (_run is null)
        {
            if (Table is not { } laid)
            {
                return true;
            }

            Folder?.Leave(laid);
            laid.Link(_runs.Lists);
            _run = _runs.Work.NewSpool();
            (_node, _depth) = (0, 0);
        }

        PrefixTable table = Table!;
        while (_node >= 0)
        {
            if (!_pager.TryBegin(in step, _run))
            {
                return false;
            }

            int records = table.Write(ref _node, ref _depth, _pager.Buffer, step.Space.Work.PageBytes - ChunkPager.Head);
            _pager.End(in step, _run, records);
        }

        if (!_pager.TryFinish(in step, _run))
        {
            return false;
        }

        _runs.Add(new PrefixRun(_run, _pager.Longest));
        _run = null;
        _laid++;
        table.Release();
        Table = null;
        return true;
    }

    /// <summary>Lets the table go; the runs are not its own.</summary>
    public void Dispose()
    {
        if (Space.TryHold())
        {
            // Nobody lays it out meanwhile: its blocks serve the next query. Otherwise they go with who does.
            Table?.Release();
            Table = null;
            Space.EndHold();
        }

        // A run its lane did not end.
        _run?.Dispose();
        Space.Dispose();
    }
}

/// <summary>
/// The prefixes the lanes of a query laid out in pages: runs of nodes, each a table's, a parent before its children and
/// the children of one in the order of their elements (<see cref="PrefixTable.Write"/>), merged in that order as they are read
/// (<see cref="OpenAsync"/>).
/// </summary>
internal sealed class PrefixRuns(Work work, int measures, int lists) : IDisposable
{
    private readonly Lock _gate = new Lock();
    private List<PrefixRun> _runs = [];

    /// <summary>The query whose memory the pages are in, while they are in memory.</summary>
    internal Work Work => work;

    /// <summary>The measures of a node.</summary>
    internal int Measures => measures;

    /// <summary>The lists an element is of.</summary>
    internal int Lists => lists;

    /// <summary>The runs there are.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _runs.Count;
            }
        }
    }

    /// <summary>The runs laid out so far, those since merged into others among them.</summary>
    internal int Written { get; private set; }

    /// <summary>Adds a run, a lane's.</summary>
    internal void Add(PrefixRun run)
    {
        lock (_gate)
        {
            _runs.Add(run);
            Written++;
        }
    }

    /// <summary>
    /// The merge of the runs, once no lane writes one: of all of them at once, or by levels first when they are more than a
    /// quarter of the memory has room for, a page or the longest chunk of each.
    /// </summary>
    internal async ValueTask<PrefixMerge> OpenAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            long chunk = work.PageBytes;
            foreach (PrefixRun run in _runs)
            {
                chunk = Math.Max(chunk, run.Longest);
            }

            int most = (int)Math.Clamp(work.Limit / 4 / chunk, 2, int.MaxValue);
            if (_runs.Count <= most)
            {
                return new PrefixMerge(_runs, this);
            }

            List<PrefixRun> before = _runs;
            List<PrefixRun> merged = [];
            for (int first = 0; first < before.Count; first += most)
            {
                List<PrefixRun> group = before.GetRange(first, Math.Min(most, before.Count - first));
                merged.Add(group.Count == 1 ? group[0] : await MergedAsync(group, cancellationToken).ConfigureAwait(false));
            }

            _runs = merged;
            Written += merged.Count;
        }
    }

    /// <summary>The prefixes of <paramref name="runs"/>, in one run.</summary>
    private async ValueTask<PrefixRun> MergedAsync(List<PrefixRun> runs, CancellationToken cancellationToken)
    {
        Spool pages = work.NewSpool();
        ChunkPager pager = new ChunkPager();
        using (PrefixMerge merge = new PrefixMerge(runs, this))
        {
            int records = 0;
            bool isPending = false;
            for (bool isDone = false; !isDone;)
            {
                Task? landing;
                using (Step step = await merge.Space.StepAsync(cancellationToken))
                {
                    isDone = Copy(in step, merge, pager, pages, ref records, ref isPending, out landing);
                }

                await PrefixMerge.LandAsync(landing, cancellationToken).ConfigureAwait(false);
            }
        }

        foreach (PrefixRun run in runs)
        {
            run.Pages.Dispose();
        }

        return new PrefixRun(pages, pager.Longest);
    }

    /// <summary>
    /// Writes the next prefixes of <paramref name="merge"/> in chunks; true once the last is in pages, false when a page is
    /// refused, or one to read is not in memory yet: it goes on at the next step.
    /// </summary>
    private bool Copy(in Step step, PrefixMerge merge, ChunkPager pager, Spool pages, ref int records, ref bool isPending, out Task? landing)
    {
        if (!merge.TrySeat(in step, out landing))
        {
            return false;
        }

        int room = work.PageBytes - ChunkPager.Head;
        while (true)
        {
            if (!isPending)
            {
                int next = merge.Next(in step, out landing);
                if (next == ChunkReader.NotNow)
                {
                    return false;
                }

                if (next == 0)
                {
                    if (records > 0)
                    {
                        pager.End(in step, pages, records);
                        records = 0;
                    }

                    return pager.TryFinish(in step, pages);
                }

                isPending = true;
            }

            ReadOnlySpan<byte> element = merge.Element(in step);
            if (records > 0 && pager.Buffer.Length + PrefixTable.RecordBytes(measures) + (long)element.Length > room)
            {
                pager.End(in step, pages, records);
                records = 0;
            }

            if (records == 0 && !pager.TryBegin(in step, pages))
            {
                return false;
            }

            PrefixTable.Record(pager.Buffer, merge.Depth, merge.Rows, merge.EndingRows, merge.Sums, merge.EndingSums, element);
            records++;
            isPending = false;
        }
    }

    /// <summary>Lets the runs go.</summary>
    public void Dispose()
    {
        foreach (PrefixRun run in _runs)
        {
            run.Pages.Dispose();
        }

        _runs.Clear();
    }
}

/// <summary>
/// The prefixes of several runs in one order, a parent before its children: the node each run stands on in memory, those of
/// one prefix added together. Read within the steps of its space; between two, the pages it reads may go back to their runs.
/// </summary>
internal sealed class PrefixMerge : ISpillable, IDisposable
{
    private readonly int _lists;
    private readonly Cursor[] _all;

    // The runs not ended, the first _live of them; and those that stood on the last prefix, which move on before the next.
    private readonly Cursor[] _cursors;
    private readonly Cursor[] _on;
    private int _live;
    private int _behind;
    private readonly Int128[] _sums;
    private readonly Int128[] _endingSums;

    /// <summary>The merge of <paramref name="runs"/>, laid out by the lanes of <paramref name="of"/>.</summary>
    internal PrefixMerge(List<PrefixRun> runs, PrefixRuns of)
    {
        Space = of.Work.Open(this);
        _lists = of.Lists;
        _sums = new Int128[of.Measures];
        _endingSums = new Int128[of.Measures];
        _all = new Cursor[runs.Count];
        for (int r = 0; r < _all.Length; r++)
        {
            _all[r] = new Cursor(runs[r].Pages, PrefixTable.RecordBytes(of.Measures));
        }

        _cursors = [.. _all];
        _on = [.. _all];
        _live = _all.Length;
        _behind = _all.Length;
    }

    /// <summary>What the pages read are counted in.</summary>
    internal Workspace Space { get; }

    /// <summary>The elements of the last prefix, the root's none.</summary>
    internal int Depth { get; private set; }

    /// <summary>The rows through it.</summary>
    internal long Rows { get; private set; }

    /// <summary>The rows whose list ends at it.</summary>
    internal long EndingRows { get; private set; }

    /// <summary>The sum of each measure over the rows through it.</summary>
    internal ReadOnlySpan<Int128> Sums => _sums;

    /// <summary>The sum of each measure over the rows whose list ends at it.</summary>
    internal ReadOnlySpan<Int128> EndingSums => _endingSums;

    /// <summary>The last element of the last prefix, until the step ends.</summary>
    internal ReadOnlySpan<byte> Element(in Step step) => _on[0].Element(in step);

    /// <summary>Waits for <paramref name="landing"/>, a page on its way to the disk, when there is one.</summary>
    internal static ValueTask LandAsync(Task? landing, CancellationToken cancellationToken) =>
        landing is null ? ValueTask.CompletedTask : HeldLane.AwaitAsync(new ValueTask(landing.WaitAsync(cancellationToken)));

    /// <summary>
    /// First of a step: the pages the runs stand in are in memory. False when one is not: at the next step it is, once
    /// <paramref name="landing"/> is over when there is one.
    /// </summary>
    internal bool TrySeat(in Step step, out Task? landing)
    {
        landing = null;
        for (int c = 0; c < _live; c++)
        {
            if (!_cursors[c].TryStand(in step, out landing))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The next prefix, 1; 0 past the last; <see cref="ChunkReader.NotNow"/> when a run's next page is not in memory: at the
    /// next step, it is.
    /// </summary>
    internal int Next(in Step step, out Task? landing)
    {
        landing = null;
        for (; _behind > 0; _behind--)
        {
            Cursor cursor = _on[_behind - 1];
            int moved = cursor.Move(in step, out landing);
            if (moved == ChunkReader.NotNow)
            {
                return moved;
            }

            if (moved == 0)
            {
                int at = Array.IndexOf(_cursors, cursor, 0, _live);
                _cursors[at] = _cursors[--_live];
            }
        }

        if (_live == 0)
        {
            return 0;
        }

        _on[0] = _cursors[0];
        int same = 1;
        for (int c = 1; c < _live; c++)
        {
            Cursor cursor = _cursors[c];
            int order = Compare(in step, cursor, _on[0]);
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
            (long rows, long endingRows) = _on[c].AddTo(in step, _sums, _endingSums);
            Rows += rows;
            EndingRows += endingRows;
        }

        _behind = same;
        return 1;
    }

    /// <summary>
    /// Which node comes first of two runs': the deeper one, whose siblings and their own are read before the other's parent's
    /// next, then the first element's.
    /// </summary>
    private int Compare(in Step step, Cursor left, Cursor right)
    {
        if (left.Depth != right.Depth)
        {
            return right.Depth.CompareTo(left.Depth);
        }

        return left.Lead != right.Lead ? left.Lead.CompareTo(right.Lead)
            : left.Depth == 0 ? 0 : PrefixTable.CompareElements(left.Element(in step), right.Element(in step), _lists);
    }

    /// <inheritdoc/>
    bool ISpillable.ToPages(in Step step)
    {
        foreach (Cursor cursor in _all)
        {
            if (!cursor.TryPutBack(in step))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Lets the pages read go.</summary>
    public void Dispose()
    {
        _live = 0;
        _behind = 0;
        Space.Dispose();
    }

    /// <summary>
    /// A run read a chunk at a time: the node it stands on, and where that lies in the chunk, which is the same when the chunk
    /// went back to the run and came again.
    /// </summary>
    private sealed class Cursor(Spool run, int head) : ChunkReader(run)
    {
        private int _at;

        // The bytes of the node it stands on, none before the first.
        private int _node;

        internal int Depth { get; private set; }

        /// <summary>The first bytes of the node's element, by which most nodes are told apart (<see cref="PrefixTable.Lead"/>).</summary>
        internal ulong Lead { get; private set; }

        internal ReadOnlySpan<byte> Element(in Step step) => Chunk(in step).Slice(_at + head, _node - head);

        /// <summary>Its chunk is in memory, or its run is over; false when it is not yet.</summary>
        internal bool TryStand(in Step step, out Task? landing) => TryRead(in step, out landing) != NotNow;

        /// <summary>Goes to the next node, 1; 0 past the last; <see cref="ChunkReader.NotNow"/> when its chunk is not in memory.</summary>
        internal int Move(in Step step, out Task? landing)
        {
            int read = TryRead(in step, out landing);
            if (read > 0 && _at + _node == Chunk(in step).Length)
            {
                Done(in step);
                (_at, _node) = (0, 0);
                read = TryRead(in step, out landing);
            }

            if (read <= 0)
            {
                return read;
            }

            _at += _node;
            ReadOnlySpan<byte> node = Chunk(in step)[_at..];
            _node = head + MemoryMarshal.Read<int>(node[sizeof(int)..]);
            Depth = MemoryMarshal.Read<int>(node);
            Lead = PrefixTable.Lead(node[head.._node]);
            return 1;
        }

        /// <summary>Adds the sums of the node it stands on; its rows, and those that end at it.</summary>
        internal (long Rows, long EndingRows) AddTo(in Step step, Span<Int128> sums, Span<Int128> endingSums)
        {
            ReadOnlySpan<byte> node = Chunk(in step).Slice(_at, head);
            ReadOnlySpan<Int128> held = MemoryMarshal.Cast<byte, Int128>(node[24..]);
            for (int m = 0; m < sums.Length; m++)
            {
                sums[m] += held[m];
                endingSums[m] += held[sums.Length + m];
            }

            return (MemoryMarshal.Read<long>(node[8..]), MemoryMarshal.Read<long>(node[16..]));
        }
    }
}

/// <summary>
/// The prefixes of a query, a table of them at a time for its rows to be built from: the one table that holds them all, or the
/// runs' merged, cut in tables of a few pages. A table cut from runs begins by the nodes that lead to its first prefix, given
/// in a table before (<see cref="First"/>).
/// </summary>
internal sealed class PrefixPieces : IDisposable
{
    /// <summary>The nodes a table is cut after at least, past those that lead to its first.</summary>
    private const int LeastNodes = 64;

    // The pages a table cut from the runs takes, about.
    private const int PiecePages = 4;

    private readonly PrefixLane? _whole;
    private readonly PrefixRuns? _runs;
    private readonly Room? _room;
    private PrefixMerge? _merge;
    private PrefixTable? _table;
    private bool _isPending;
    private bool _isEnded;

    // The nodes of the path the merge is at, by their depth; and their elements, while the table begins again.
    private ScratchBlock<int> _path;
    private readonly List<byte[]> _carried = [];

    /// <summary>The one table of <paramref name="whole"/>, which stays in memory.</summary>
    internal PrefixPieces(PrefixLane whole) => _whole = whole;

    /// <summary>The prefixes of <paramref name="runs"/>, merged.</summary>
    internal PrefixPieces(PrefixRuns runs)
    {
        _runs = runs;
        _room = runs.Work.OpenRoom();
    }

    /// <summary>Whether one table holds them all.</summary>
    internal bool IsWhole => _whole is not null;

    /// <summary>The table read now.</summary>
    internal PrefixTable Table => _whole?.Table ?? _table!;

    /// <summary>The first node of the table that no table before it gave.</summary>
    internal int First { get; private set; }

    /// <summary>Goes to the next table; false past the last.</summary>
    internal async ValueTask<bool> NextAsync(CancellationToken cancellationToken)
    {
        if (_isEnded)
        {
            return false;
        }

        if (_runs is null)
        {
            _isEnded = true;
            return true;
        }

        _merge ??= await _runs.OpenAsync(cancellationToken).ConfigureAwait(false);
        Room room = _room!;
        await room.DoAsync(
            () =>
            {
                Carry();
                return true;
            },
            cancellationToken).ConfigureAwait(false);
        while (true)
        {
            if (!await room.FitAsync(cancellationToken).ConfigureAwait(false))
            {
                throw room.TooMuch();
            }

            Task? landing;
            using (Step step = await _merge.Space.StepAsync(cancellationToken))
            {
                if (TryFill(in step, room, out landing) is { } more)
                {
                    room.StandBehind();
                    _isEnded = !more;
                    return more || _table!.Count > First;
                }
            }

            await PrefixMerge.LandAsync(landing, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes the next prefixes into the table: true once it is full, false once the last is in it; null when a page is not in
    /// memory yet, or the table has no room to grow for so few nodes: it goes on at the next step.
    /// </summary>
    private bool? TryFill(in Step step, Room room, out Task? landing)
    {
        PrefixMerge merge = _merge!;
        PrefixTable table = _table!;
        if (!merge.TrySeat(in step, out landing))
        {
            return null;
        }

        long most = (long)PiecePages * step.Space.Work.PageBytes;
        while (true)
        {
            if (!_isPending)
            {
                int next = merge.Next(in step, out landing);
                if (next != 1)
                {
                    return next == 0 ? false : null;
                }

                _isPending = true;
            }

            bool cuts = table.Count - First >= Math.Max(First, LeastNodes);
            if (cuts && table.Held > most)
            {
                return true;
            }

            try
            {
                Take(table, merge, merge.Element(in step));
                _isPending = false;
            }
            catch (VortexMemoryException) when (room.IsRefused)
            {
                if (!cuts)
                {
                    return null;
                }

                room.Smaller();
                return true;
            }
        }
    }

    /// <summary>Begins the table again, by the nodes that lead to the prefix the merge is at.</summary>
    private void Carry()
    {
        _table ??= new PrefixTable(_runs!.Measures, _room!.Account);
        if (!_isPending)
        {
            return;
        }

        int depth = _merge!.Depth;
        if (_carried.Count == 0)
        {
            for (int level = 1; level < depth; level++)
            {
                _carried.Add(_table.Element(_path[level]).ToArray());
            }
        }

        _table.Clear();
        for (int level = 1; level < depth; level++)
        {
            _path[level] = _table.Child(_path[level - 1], _carried[level - 1]);
        }

        _carried.Clear();
        First = Math.Max(depth, 1);
    }

    /// <summary>The prefix the merge is at, of last element <paramref name="element"/>, added to the table.</summary>
    private void Take(PrefixTable table, PrefixMerge merge, ReadOnlySpan<byte> element)
    {
        int depth = merge.Depth;
        Scratch.GrowKeeping(ref _path, depth + 1);
        int node = depth == 0 ? 0 : table.Child(_path[depth - 1], element);
        _path[depth] = node;
        table.Add(node, merge.Rows, merge.Sums, ending: false);
        table.Add(node, merge.EndingRows, merge.EndingSums, ending: true);
    }

    /// <summary>Lets the merge and its tables go.</summary>
    public void Dispose()
    {
        _merge?.Dispose();
        _merge = null;
        _isEnded = true;
        Scratch.Return(ref _path);
        _table?.Release();
        _table = null;
        _room?.Dispose();
    }
}
