using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>What one reader reads from its start to its end, a part after the other: bytes of a file of the scratch.</summary>
internal readonly record struct RunSpan(SpillFile File, long Start, long End)
{
    internal long Bytes => End - Start;
}

/// <summary>
/// The runs a lane wrote its table to, in the order it wrote them. Those that come many and small are gathered as they come:
/// once what a level of them holds in memory passes <see cref="Most"/>, they are written once more as one run of the next
/// level, and their file goes. A lane so holds a few places of its runs for each level, however many it writes, and a part
/// reads few of them.
/// </summary>
/// <remarks>
/// A group by whose groups weigh 200 times its budget of 256 KiB wrote 1,587 runs, whose places alone would hold twice the
/// budget. Each level writes every byte once more, and holds eight to sixty times what the one below does.
/// </remarks>
internal sealed class LaneRuns(SpillScope scope, int lanes)
{
    private readonly List<Level> _levels = [new Level()];
    private SpillRun? _apart;

    // Whether the scratch refused to hold the runs twice: they stay as they are from then on.
    private bool _full;

    /// <summary>Whether the first run is another kind than the others, its values told already, and never gathered with them.</summary>
    internal bool FirstApart { get; init; }

    /// <summary>The file the next run goes to.</summary>
    internal SpillFile File => _levels[0].File ??= scope.NewFile();

    /// <summary>The runs, the first written first.</summary>
    internal IEnumerable<SpillRun> All
    {
        get
        {
            if (_apart is { } apart)
            {
                yield return apart;
            }

            for (int level = _levels.Count - 1; level >= 0; level--)
            {
                foreach (SpillRun run in _levels[level].Runs)
                {
                    yield return run;
                }
            }
        }
    }

    // What the runs of a level hold in memory before they are gathered: eight of the largest, or what the lane's page and as
    // much again come to under a larger budget.
    private long Most => Math.Max(8L * SpillRun.MostHeld, 2L * SpillBuffer.PageOf(scope.Memory, lanes));

    /// <summary>A run written to <see cref="File"/>.</summary>
    internal void Add(SpillRun run)
    {
        if (FirstApart && _apart is null)
        {
            _apart = run;
            _levels[0].File = null;
            return;
        }

        _levels[0].Add(run);
    }

    /// <summary>The runs of each level that holds too much gathered as one of the next: once the lane gave back the table it wrote.</summary>
    internal async ValueTask GatherAsync(CancellationToken cancellationToken)
    {
        for (int l = 0; l < _levels.Count && !_full && _levels[l].Held > Most && _levels[l].Runs.Count > 1; l++)
        {
            Level level = _levels[l];
            if (!scope.HasRoomTwice(level.Runs.Sum(static run => run.Bytes)))
            {
                _full = true;
                return;
            }

            if (l + 1 == _levels.Count)
            {
                _levels.Add(new Level());
            }

            Level above = _levels[l + 1];
            SpillRun[] runs = [.. level.Runs];
            using (RunGather gather = RunGather.Of(Array.ConvertAll(runs, static run => run.Span), scope.Memory, lanes, above.File ??= scope.NewFile()))
            {
                try
                {
                    SpillRun gathered = await GatherAsync(gather, 0, runs, cancellationToken).ConfigureAwait(false);
                    await gather.EndAsync(cancellationToken).ConfigureAwait(false);
                    above.Add(gathered);
                    Forget(runs);
                }
                catch (VortexMemoryException)
                {
                    // The scratch does not take them: what was written of them is read by no one.
                    _full = true;
                    return;
                }
            }

            _levels[l] = new Level();
        }
    }

    /// <summary>
    /// <paramref name="runs"/>, to be merged in <paramref name="parts"/> parts by a merge that has <paramref name="room"/>
    /// bytes, in as few reads as it takes: as they are, or gathered first.
    /// </summary>
    internal static async ValueTask<SpillRun[]> GatheredAsync(
        SpillRun[] runs, int parts, QueryMemory memory, SpillScope spill, long room, CancellationToken cancellationToken)
    {
        using RunGather? gather = await RunGather.TryBeginAsync(
            Array.ConvertAll(runs, static run => run.Span), (long)runs.Length * parts, parts, memory.LineIsEmpty ? RunsAhead.BytesOf(room) : 0, memory, spill, cancellationToken).ConfigureAwait(false);
        if (gather is null)
        {
            return runs;
        }

        SpillRun[] gathered = new SpillRun[gather.Groups];
        try
        {
            for (int g = 0; g < gathered.Length; g++)
            {
                gathered[g] = await GatherAsync(gather, g, runs, cancellationToken).ConfigureAwait(false);
            }

            await gather.EndAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (VortexMemoryException)
        {
            // The scratch does not hold the runs twice: they are merged as they are.
            gather.File.Dispose();
            return runs;
        }

        Forget(runs);
        return gathered;
    }

    /// <summary>
    /// The runs of group <paramref name="group"/> of <paramref name="all"/> written by <paramref name="gather"/> one section
    /// after the other, a section's in the runs' order: the run they make.
    /// </summary>
    /// <exception cref="VortexMemoryException">The scratch does not take them.</exception>
    private static async ValueTask<SpillRun> GatherAsync(RunGather gather, int group, SpillRun[] all, CancellationToken cancellationToken)
    {
        (int first, int past) = gather.Open(group);

        // The next section of each run, and where it lies.
        (long At, SectionHead Head)[] next = new (long, SectionHead)[past - first];
        long entries = 0;
        int runs = 0;
        for (int r = first; r < past; r++)
        {
            long at = all[r].Places[0];
            next[r - first] = (at, await gather.HeadAsync(r, at, cancellationToken).ConfigureAwait(false));
            entries += all[r].Entries;
            runs += all[r].Runs;
        }

        long[] starts = new long[SpillRun.Sections + 1];
        for (int section = 0; section < SpillRun.Sections; section++)
        {
            starts[section] = gather.At;
            for (int r = first; r < past; r++)
            {
                (long at, SectionHead head) = next[r - first];
                while (head.Section == section)
                {
                    int length = SectionHead.Bytes + head.Length;
                    await gather.CopyAsync(r, at, length, cancellationToken).ConfigureAwait(false);
                    at += length;
                    head = await gather.HeadAsync(r, at, cancellationToken).ConfigureAwait(false);
                }

                next[r - first] = (at, head);
            }
        }

        starts[SpillRun.Sections] = gather.At;
        return new SpillRun(gather.File, starts, entries, runs);
    }

    private static void Forget(SpillRun[] runs)
    {
        foreach (SpillRun run in runs)
        {
            run.Forget();
        }
    }

    private sealed class Level
    {
        internal SpillFile? File { get; set; }

        internal List<SpillRun> Runs { get; } = [];

        internal long Held { get; private set; }

        internal void Add(SpillRun run)
        {
            Runs.Add(run);
            Held += run.Held;
        }
    }
}

/// <summary>
/// Many small runs written once more as fewer, the square root of their number, what a part takes of a group's runs side by
/// side: its reader reads it at once.
/// </summary>
/// <remarks>
/// A small budget writes many small runs and cuts them in many parts, and each part reads a stretch of each run: 585 runs
/// and 256 parts under 1 MiB, 150 000 reads of 280 bytes for 42 MB. Gathered, the reads and the writes are 10 000. Whether it
/// pays is a count, not a guess: the bytes, the runs and the parts are known.
/// </remarks>
internal sealed class RunGather : IDisposable
{
    /// <summary>The bytes the scratch writes at a time at the least, sealed: a frame.</summary>
    private const int WriteBytes = 64 * 1024;

    /// <summary>The fewest bytes read of a run at a time.</summary>
    private const int LeastShare = 512;

    private readonly RunSpan[] _spans;
    private readonly int _fan;
    private readonly QueryMemory _memory;
    private readonly MemoryStep? _step;
    private readonly long _tool;
    private readonly Block<byte> _bytes;
    private readonly SpillBuffer _page;
    private readonly byte[] _head = new byte[SectionHead.Bytes];
    private RunsAhead _ahead;
    private int _first;

    private RunGather(RunSpan[] spans, int fan, MemoryStep? step, long bytes, QueryMemory memory, int lanes, SpillFile file)
    {
        _spans = spans;
        _fan = fan;
        _memory = memory;
        _step = step;
        _tool = step is null ? bytes : 0;
        _page = SpillBuffer.Writing(memory, lanes);
        _bytes = Blocks.Rent<byte>((int)bytes);
        _ahead = new RunsAhead([], _bytes, memory: null);
        File = file;
    }

    /// <summary>The groups the runs are gathered into, from 0.</summary>
    internal int Groups => GroupsOf(_spans.Length, _fan);

    /// <summary>What they are written to.</summary>
    internal SpillFile File { get; }

    /// <summary>Where in <see cref="File"/> the next byte goes.</summary>
    internal long At => File.Length + _page.Length;

    /// <summary>
    /// What gathers the runs of <paramref name="spans"/> as one, at the end of <paramref name="file"/>, for a lane that gave
    /// back the table it wrote: what it reads them through never waits for memory (<see cref="QueryMemory.Tool"/>).
    /// </summary>
    internal static RunGather Of(RunSpan[] spans, QueryMemory memory, int lanes, SpillFile file)
    {
        long least = (long)BitOperations.RoundUpToPowerOf2((ulong)spans.Length * LeastShare);
        long most = Math.Clamp((long)spans.Length * SpillBuffer.PageOf(memory, lanes), least, Math.Max(least, RunsAhead.BytesOf(memory.Ceiling) / Math.Max(1, lanes)));
        long bytes = memory.Tool((long)BitOperations.RoundUpToPowerOf2((ulong)most), least);
        return new RunGather(spans, spans.Length, step: null, bytes, memory, lanes, file);
    }

    /// <summary>
    /// What gathers the runs of <paramref name="spans"/>, <paramref name="stretches"/> stretches of them read by
    /// <paramref name="parts"/> parts in order, through <paramref name="ahead"/> bytes read ahead of them, 0 for none
    /// (<see cref="RunsAhead"/>); null when that would not halve the reads and the writes left, or when the memory or the
    /// scratch it takes are not there.
    /// </summary>
    internal static async ValueTask<RunGather?> TryBeginAsync(
        RunSpan[] spans, long stretches, int parts, long ahead, QueryMemory memory, SpillScope spill, CancellationToken cancellationToken)
    {
        long written = spans.Sum(static span => span.Bytes);
        int fan = (int)Math.Ceiling(Math.Sqrt(spans.Length));
        if (fan < 2 || !spill.HasRoomTwice(written))
        {
            return null;
        }

        // It waits its turn for what gathering reads through, a share of the ceiling, then for half as much as long as nothing
        // else goes on that would make the room: down to what the reads it saves are worth.
        int groups = GroupsOf(spans.Length, fan);
        long most = RunsAhead.ReadsOf(written, spans.Length, stretches, ahead);
        long after = RunsAhead.ReadsOf(written, groups, (long)groups * parts, ahead);
        MemoryStep step = memory.Step();
        try
        {
            for (long bytes = RunsAhead.BytesOf(memory.Ceiling); bytes / fan > 0; bytes /= 2)
            {
                long gathering = Math.Max(spans.Length, written / (bytes / fan)) + (written / WriteBytes);
                if (2 * (gathering + after) >= most)
                {
                    return null;
                }

                if (await step.RoomAsync(bytes, cancellationToken).ConfigureAwait(false))
                {
                    RunGather gather = new RunGather(spans, fan, step, bytes, memory, lanes: 1, spill.NewFile());
                    step = null!;
                    return gather;
                }
            }

            return null;
        }
        finally
        {
            step?.Dispose();
        }
    }

    private static int GroupsOf(int spans, int fan) => (spans + fan - 1) / fan;

    /// <summary>The runs [First, Past) of group <paramref name="group"/>, those copied until the next is opened.</summary>
    internal (int First, int Past) Open(int group)
    {
        _first = group * _fan;
        int past = Math.Min(_first + _fan, _spans.Length);
        _ahead = new RunsAhead(_spans[_first..past], _bytes, memory: null);
        return (_first, past);
    }

    /// <summary>The head of the section at <paramref name="offset"/> of run <paramref name="run"/>, one of the group opened; <see cref="SectionHead.None"/> at its end.</summary>
    internal async ValueTask<SectionHead> HeadAsync(int run, long offset, CancellationToken cancellationToken)
    {
        if (offset == _spans[run].End)
        {
            return SectionHead.None;
        }

        for (int read = 0; read < _head.Length;)
        {
            int piece = Math.Min(_ahead.Share, _head.Length - read);
            ReadOnlyMemory<byte> bytes = await _ahead.ReadAsync(run - _first, offset + read, piece, cancellationToken).ConfigureAwait(false);
            bytes.CopyTo(_head.AsMemory(read));
            read += piece;
        }

        return SectionHead.Read(_head);
    }

    /// <summary>The <paramref name="length"/> bytes at <paramref name="offset"/> of run <paramref name="run"/>, one of the group opened, written next.</summary>
    /// <exception cref="VortexMemoryException">The scratch does not take them.</exception>
    internal async ValueTask CopyAsync(int run, long offset, long length, CancellationToken cancellationToken)
    {
        while (length > 0)
        {
            int piece = (int)Math.Min(_ahead.Share, length);
            ReadOnlyMemory<byte> bytes = await _ahead.ReadAsync(run - _first, offset, piece, cancellationToken).ConfigureAwait(false);
            offset += piece;
            length -= piece;
            while (!bytes.IsEmpty)
            {
                int copied = Math.Min(bytes.Length, _page.Room.Length);
                bytes.Span[..copied].CopyTo(_page.Room);
                _page.Advance(copied);
                bytes = bytes[copied..];
                if (_page.Full)
                {
                    await WriteAsync(cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>The last bytes written, and the files the runs were in gone.</summary>
    /// <exception cref="VortexMemoryException">The scratch does not take them.</exception>
    internal async ValueTask EndAsync(CancellationToken cancellationToken)
    {
        if (_page.Length > 0)
        {
            await WriteAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (SpillFile read in _spans.Select(static span => span.File).Distinct())
        {
            read.Dispose();
        }
    }

    private async ValueTask WriteAsync(CancellationToken cancellationToken)
    {
        await File.AppendAsync(_page.Written, cancellationToken).ConfigureAwait(false);
        _page.Clear();
    }

    public void Dispose()
    {
        Blocks.Return(_bytes);
        _memory.LetGo(_tool);
        _page.Release();
        _step?.Dispose();
    }
}

/// <summary>
/// The bytes the coming parts take of the runs, read ahead: parts taken in order read each span from its start to its end, a
/// stretch a part, and here several parts' stretches of a span at a time.
/// </summary>
/// <remarks>
/// It is memory a query does without: taken when the budget grants it, and given back for good as soon as the query is
/// refused any or another question waits for some. One reader at a time.
/// </remarks>
internal sealed class RunsAhead
{
    private readonly RunSpan[] _spans;
    private readonly QueryMemory? _memory;

    // Where in its file what is held of each span starts, and where it ends.
    private readonly long[] _from;
    private readonly long[] _to;
    private Block<byte> _bytes;

    /// <param name="spans">What is read.</param>
    /// <param name="bytes">The bytes it is read into, a share a span.</param>
    /// <param name="memory">What <paramref name="bytes"/> are given back to (<see cref="Release"/>); null when they are the caller's.</param>
    internal RunsAhead(RunSpan[] spans, Block<byte> bytes, QueryMemory? memory)
    {
        _spans = spans;
        _memory = memory;
        _bytes = bytes;
        _from = new long[spans.Length];
        _to = new long[spans.Length];
        Share = bytes.Length / Math.Max(1, spans.Length);
    }

    /// <summary>The bytes held of a span at the most.</summary>
    internal int Share { get; }

    /// <summary>The bytes to read runs ahead through, of <paramref name="room"/> a query has: a quarter, 16 MiB at the most.</summary>
    internal static long BytesOf(long room) => Math.Min(room / 4, 16 << 20);

    /// <summary>
    /// The reads <paramref name="written"/> bytes in <paramref name="spans"/> spans take, <paramref name="stretches"/>
    /// stretches of them read ahead through <paramref name="bytes"/>: one each when a span's share does not hold two of them.
    /// </summary>
    internal static long ReadsOf(long written, int spans, long stretches, long bytes) =>
        Holds(written, spans, stretches, bytes) ? Math.Max(spans, written / (bytes / spans)) : stretches;

    /// <summary>
    /// What reads the <paramref name="stretches"/> stretches of <paramref name="spans"/> ahead for a query that has
    /// <paramref name="room"/> bytes; null when it would save no read, or when the budget grants no memory for it.
    /// </summary>
    internal static RunsAhead? TryMake(RunSpan[] spans, long stretches, QueryMemory memory, long room)
    {
        long bytes = BytesOf(room);
        return Holds(spans.Sum(static span => span.Bytes), spans.Length, stretches, bytes) && Blocks.TryRent(memory, (int)bytes, out Block<byte> held)
            ? new RunsAhead(spans, held, memory)
            : null;
    }

    private static bool Holds(long written, int spans, long stretches, long bytes) =>
        spans > 0 && stretches > spans && bytes / spans >= 2 * Math.Max(1, written / stretches);

    /// <summary>
    /// The <paramref name="length"/> bytes at <paramref name="offset"/> of span <paramref name="span"/>, read with those after
    /// them unless they are held: until the next call for that span. Empty for a stretch longer than its share, or once given
    /// back, which the caller reads itself.
    /// </summary>
    internal async ValueTask<ReadOnlyMemory<byte>> ReadAsync(int span, long offset, int length, CancellationToken cancellationToken)
    {
        if (length > Share || _bytes.Length == 0)
        {
            return default;
        }

        Memory<byte> held = _bytes.Bytes.AsMemory(span * Share, Share);
        if (offset < _from[span] || offset + length > _to[span])
        {
            RunSpan of = _spans[span];
            int read = (int)Math.Min(Share, of.End - offset);

            // Nothing is held of the span while it is read: a read that fails leaves none of it.
            _to[span] = _from[span] = 0;
            await of.File.ReadAsync(offset, held[..read], cancellationToken).ConfigureAwait(false);
            _from[span] = offset;
            _to[span] = offset + read;
        }

        return held.Slice((int)(offset - _from[span]), length);
    }

    /// <summary>The bytes held given back, for good: each stretch is read alone from now on.</summary>
    internal void Release()
    {
        Block<byte> bytes = _bytes;
        _bytes = default;
        if (bytes.Length > 0)
        {
            Blocks.Return(_memory, bytes);
        }
    }
}
