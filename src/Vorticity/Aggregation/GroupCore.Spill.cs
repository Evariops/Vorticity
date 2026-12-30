using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The spill of the core: when the governor has nothing left to give back,
/// the next of the parts that hold many groups is taken out under its lock, the part starting again empty,
/// and its groups are written to the query's scratch as a run, a record and a key each, the entries of its
/// batches. At the end a spilled part's batches pending go to the scratch as one more run, and the
/// part's groups come back one part at a time as it is delivered: its runs applied into its sub-tables
/// again, which merges the groups the runs share, then given back.
/// </summary>
/// <remarks>
/// A part is a 256th of the key space: one held in memory again is that share of the groups, and a read
/// page. The runs are not sorted, but they lie in the order of their parts, a round of them after the
/// other, and are gathered before the first part comes back when they are many and small
/// (<see cref="RunGather"/>): a part comes back whole, by its sub-tables, never merged as a stream.
/// </remarks>
internal sealed partial class GroupCore
{
    private readonly SemaphoreSlim _spilling = new SemaphoreSlim(1, 1);
    private SpillScope? _spill;
    private SpillFile? _scratch;

    // Where the runs lie, once put in order for the parts to come back, and what is read of them ahead of the next parts.
    private RunSpan[]? _ordered;
    private RunsAhead? _ahead;
    private byte[]? _page;
    private Block<ulong> _words;
    private int _spilledParts;

    // The part whose turn to be written it is.
    private int _nextSpilled;
    private long _spilledBytes;
    private long _spilledRuns;

    /// <summary>The parts the core wrote to its scratch.</summary>
    internal int SpilledParts => Volatile.Read(ref _spilledParts);

    /// <summary>The bytes it wrote there.</summary>
    internal long SpilledBytes => Atomic.Read(ref _spilledBytes);

    /// <summary>The runs it wrote there.</summary>
    internal long SpilledRuns => Atomic.Read(ref _spilledRuns);

    /// <summary>The reads of its scratch so far.</summary>
    internal long SpillReads => _spill?.Reads ?? 0;

    /// <summary>Whether the core spills when its budget holds no more: under the governor, the plan not forbidding it.</summary>
    internal bool Spills => _memory is not null && _plan.CoreSpills;

    /// <summary>
    /// Whether a part may go to the scratch: the core spills, and a part holds groups. A stack its
    /// budget cannot take then waits, and its lane spills parts before its next batch.
    /// </summary>
    internal bool CanSpill => Spills && Array.Exists(_parts, static part => HeldBy(part) > 0);

    /// <summary>What the parts hold, their groups and their entries pending, at the bytes of a group each.</summary>
    internal long HeldBytes
    {
        get
        {
            long held = 0;
            foreach (CorePart part in _parts)
            {
                held += HeldBy(part);
            }

            return held * _groupBytes;
        }
    }

    /// <summary>
    /// The parts that hold the most, their groups and their entries pending, written to the scratch, their
    /// sub-tables and batches given back, one after the other, until the query holds no more than
    /// <see cref="QueryMemory.SpillsDownTo"/>, or every part once with <paramref name="whole"/>: for an older question that needs
    /// their room, or a budget that others fill, which one part after the other left short each time. The lanes' deposits go on
    /// into the parts, empty again. One spill at a time.
    /// </summary>
    /// <param name="step">The lane that spills, behind another's spill meanwhile.</param>
    /// <param name="cancellationToken">Stops the spill.</param>
    /// <param name="whole">Whether every part goes.</param>
    internal async ValueTask SpillAsync(MemoryStep? step, CancellationToken cancellationToken, bool whole = false)
    {
        Task turn = _spilling.WaitAsync(cancellationToken);
        using (MemoryStep.Behind(step, turn))
        {
            await turn.ConfigureAwait(false);
        }
        try
        {
            QueryMemory memory = _memory!;
            int spilled = 0;
            long most = 0;
            do
            {
                // A query that failed leaves what it held, and a part a failed burst emptied counted still
                // pending: the loop would take it again and again, nothing given back, the lane never done.
                cancellationToken.ThrowIfCancellationRequested();
                if (NextToSpill(ref most) is not { } part)
                {
                    break;
                }

                await EvictAsync(part, cancellationToken).ConfigureAwait(false);
                await WritePendingAsync(part, cancellationToken).ConfigureAwait(false);
                LetIdleSlabs(some: true);
            }
            while (whole ? ++spilled < PartCount : memory.Held > memory.SpillsDownTo);
        }
        finally
        {
            _spilling.Release();
        }
    }

    /// <summary>
    /// The groups of <paramref name="table"/>, the table of the lane <paramref name="lane"/> about to turn to the core, written
    /// to the scratch a page at a time, each page's entries in the order of their parts, a run a part; its null group stays,
    /// which the lane keeps alone. Slower than its batches, which would hold the table once more: what a lane does when
    /// nothing goes on that would make the room for them.
    /// </summary>
    internal async ValueTask WriteLaneAsync(AggregationPartition table, LaneCore lane, MemoryStep step, CancellationToken cancellationToken)
    {
        Task turn = _spilling.WaitAsync(cancellationToken);
        using (MemoryStep.Behind(step, turn))
        {
            await turn.ConfigureAwait(false);
        }
        try
        {
            TakePages();
            _account.Drops = true;
            GroupKeys keys = table.Keys!;
            int entryBytes = Shape.Words * sizeof(ulong);
            int[] starts = new int[PartCount + 1];
            int from = 0;
            while (from < keys.Count)
            {
                from = keys.CopyEntries(table.Records is { } records ? records.Made : default, Shape, from, _words.AsSpan(), out int copied);
                if (copied == 0)
                {
                    continue;
                }

                ByParts(keys, copied, lane, starts);
                long at = await AppendAsync(copied, cancellationToken).ConfigureAwait(false);
                for (int p = 0; p < PartCount; p++)
                {
                    if (starts[p + 1] > starts[p])
                    {
                        // Told to no emitter, nor any the part makes after: they may be the same.
                        _parts[p].Silent = true;
                        Ran(_parts[p], at + ((long)starts[p] * entryBytes), starts[p + 1] - starts[p], emitted: false);
                    }
                }
            }

            Engage();
            Flushed(keys.Count - (keys.NullNumber >= 0 ? 1 : 0));
            table.Keep(keys.NullNumber >= 0 ? [keys.NullNumber] : []);
        }
        finally
        {
            _spilling.Release();
        }
    }

    /// <summary>The first <paramref name="count"/> entries of the words copied into the page in the order of their parts, part p's from <paramref name="starts"/>[p] to the next.</summary>
    private void ByParts(GroupKeys keys, int count, LaneCore lane, int[] starts)
    {
        const int Block = 512;
        PartBatch batch = new PartBatch(_words, 0, count) { Count = count };
        Span<int> parts = stackalloc int[Block];
        Array.Clear(starts);
        for (int first = 0; first < count; first += Block)
        {
            Span<int> block = parts[..Math.Min(Block, count - first)];
            keys.PartsOf(batch, first, lane, block);
            foreach (int part in block)
            {
                starts[part + 1]++;
            }
        }

        for (int p = 0; p < PartCount; p++)
        {
            starts[p + 1] += starts[p];
        }

        int words = Shape.Words;
        Span<ulong> page = MemoryMarshal.Cast<byte, ulong>(Page().AsSpan());
        Span<int> next = stackalloc int[PartCount];
        starts.AsSpan(0, PartCount).CopyTo(next);
        for (int first = 0; first < count; first += Block)
        {
            Span<int> block = parts[..Math.Min(Block, count - first)];
            keys.PartsOf(batch, first, lane, block);
            for (int i = 0; i < block.Length; i++)
            {
                _words.AsSpan((first + i) * words, words).CopyTo(page[(next[block[i]]++ * words)..]);
            }
        }
    }

    /// <summary>The page the scratch is written and read by (<see cref="Page"/>), and the words of its entries, as many, kept to the end of the core.</summary>
    private void TakePages()
    {
        if (!_words.IsDefault)
        {
            return;
        }

        int page = Page().Length;
        _ = _memory?.Tool(page, page);
        _words = Blocks.Allocate<ulong>(page / sizeof(ulong));
    }

    /// <summary>What the part holds in its sub-tables and its pending entries, as its last application and deposits left them.</summary>
    private static long HeldBy(CorePart part) => (long)Volatile.Read(ref part.Groups) + Volatile.Read(ref part.Pending.Value);

    /// <summary>What the part that holds the most does.</summary>
    private long Most()
    {
        long most = 0;
        foreach (CorePart part in _parts)
        {
            most = Math.Max(most, HeldBy(part));
        }

        return most;
    }

    /// <summary>
    /// The next part after the last one written that holds half of what the largest does, or more; null when none holds any. The
    /// parts take their turns, so that their runs lie in the order the parts come back in (<see cref="OrderRunsAsync"/>):
    /// written the largest first, no two that followed each other did.
    /// </summary>
    /// <param name="most">What the largest held when it was last looked for, 0 at first: again once no part holds half of it, not at each part.</param>
    private CorePart? NextToSpill(ref long most)
    {
        for (int turn = 0; turn < 2; turn++)
        {
            for (int i = 0; most > 0 && i < _parts.Length; i++)
            {
                int at = (_nextSpilled + i) % _parts.Length;
                if (2 * HeldBy(_parts[at]) >= most)
                {
                    _nextSpilled = at + 1;
                    return _parts[at];
                }
            }

            most = Most();
        }

        return null;
    }

    /// <summary>
    /// The part's sub-tables taken under its lock, the part empty again, then their groups written as a
    /// run and their arrays let go. The lock is tried, never waited on: a burst holds it a while.
    /// </summary>
    private async ValueTask EvictAsync(CorePart part, CancellationToken cancellationToken)
    {
        while (!part.Gate.TryEnter())
        {
            await Execution.Lanes.YieldBehind();
        }

        SubTable[] taken;
        bool emitted;
        try
        {
            taken = TakeTables(part);

            // Its keys written, a key new to its sub-tables may be one of them; and those it made
            // since a first eviction were told to no one.
            emitted = !part.Silent;
            part.Silent = true;
        }
        finally
        {
            part.Gate.Exit();
        }

        // From the first spill on, what the core gives back leaves the query's count rather than stay
        // reserved as the account's credit: a spill is there to give memory back.
        _account.Drops = true;
        await WriteTablesAsync(part, taken, emitted, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The part's sub-tables taken from it, the part empty again.</summary>
    private static SubTable[] TakeTables(CorePart part)
    {
        SubTable[] taken = [.. part.Tables];
        part.Tables.Clear();
        part.Restart();
        Volatile.Write(ref part.Groups, 0);
        return taken;
    }

    /// <summary>The groups of sub-tables <paramref name="taken"/> from the part written as one of its runs, their keys <paramref name="emitted"/> or not, and their arrays let go.</summary>
    private async ValueTask WriteTablesAsync(CorePart part, SubTable[] taken, bool emitted, CancellationToken cancellationToken)
    {
        long start = -1;
        long entries = 0;
        try
        {
            foreach (SubTable table in taken)
            {
                // A paged part's values no entry met are no groups to write (SubTable.CopyEntries).
                table.DropUnmet();
                int from = 0;
                while (from < table.Keys.Count)
                {
                    from = table.CopyEntries(Shape, from, MemoryMarshal.Cast<byte, ulong>(Page().AsSpan()), out int copied);
                    if (copied > 0)
                    {
                        long at = await AppendAsync(copied, cancellationToken).ConfigureAwait(false);
                        start = start < 0 ? at : start;
                        entries += copied;
                    }
                }
            }
        }
        finally
        {
            foreach (SubTable table in taken)
            {
                table.Release();
            }
        }

        Ran(part, start, entries, emitted);
    }

    /// <summary>
    /// At the end, a spilled part's stack written as one more run, entries as they are, rather than
    /// applied into sub-tables its budget may not hold: the part comes back whole when it is delivered.
    /// </summary>
    private async ValueTask WritePendingAsync(CorePart part, CancellationToken cancellationToken)
    {
        // Entries written as they came: none told to the emitter, nor any the part makes after.
        part.Silent = true;
        PartBatch? stack = Interlocked.Exchange(ref part.Head.Value, null);
        long start = -1;
        long entries = 0;
        int words = Shape.Words;
        PartBatch? kept = null;
        PartBatch? last = null;
        int keptCount = 0;
        PartBatch? batch = stack;
        while (batch is not null)
        {
            PartBatch? next = batch.Next;
            int at = 0;
            while (at < batch.Count)
            {
                int copied = Math.Min(batch.Count - at, Page().Length / (words * sizeof(ulong)));
                MemoryMarshal.AsBytes(batch.Words.AsSpan(batch.Start + (at * words), copied * words)).CopyTo(Page());
                long offset = await AppendAsync(copied, cancellationToken).ConfigureAwait(false);
                start = start < 0 ? offset : start;
                entries += copied;
                at += copied;
            }

            Interlocked.Add(ref part.Pending.Value, -batch.Count);
            Pend(-batch.Count);
            if (batch.Alone)
            {
                Drop(batch);
            }
            else
            {
                // A batch the lanes fill again, written: back to any lane, rather than a slab more.
                batch.Next = kept;
                kept = batch;
                last ??= batch;
                keptCount++;
            }

            batch = next;
        }

        if (kept is not null)
        {
            GiveShared(kept, last!, keptCount);
        }

        if (entries > 0)
        {
            Ran(part, start, entries, emitted: false);
        }
    }

    /// <summary>A run of <paramref name="entries"/> entries from <paramref name="start"/> recorded on its part, their keys <paramref name="emitted"/> or not.</summary>
    private void Ran(CorePart part, long start, long entries, bool emitted)
    {
        if (entries == 0)
        {
            return;
        }

        (part.Runs ??= []).Add(new PartRun(start, entries, emitted));
        Atomic.Increment(ref _spilledRuns);
        if (part.Runs.Count == 1)
        {
            Interlocked.Increment(ref _spilledParts);
        }
    }

    /// <summary>
    /// The first <paramref name="entries"/> entries of the page appended to the scratch: past a tenth of
    /// the free space the process's spills leave, the query fails instead.
    /// </summary>
    /// <returns>Where they start in the scratch.</returns>
    private async ValueTask<long> AppendAsync(int entries, CancellationToken cancellationToken)
    {
        // In the session's scratch directory, never one in memory, under the host's scratch budget.
        _spill ??= new SpillScope(_source?.Session.Options ?? new VortexSessionOptions(), _memory!);
        _scratch ??= _spill.NewFile();
        int bytes = entries * Shape.Words * sizeof(ulong);
        long at = await _scratch.AppendAsync(Page().AsMemory(0, bytes), cancellationToken).ConfigureAwait(false);
        Atomic.Add(ref _spilledBytes, bytes);
        return at;
    }

    /// <summary>
    /// The page the core writes and reads its scratch by, made the first time: a sixteenth of the ceiling, between
    /// <see cref="LeastPage"/> and a megabyte, less of it for want of room (<see cref="QueryMemory.Tool"/>).
    /// </summary>
    /// <remarks>
    /// It is never waited for: it is what the groups held are given back by. Six questions that waited in the budget's line
    /// for the megabyte of it kept 22 MiB of groups each from the first of the line, which failed for want of room.
    /// </remarks>
    private byte[] Page()
    {
        if (_page is { } made)
        {
            return made;
        }

        return _page = Blocks.Plain<byte>((int)(_memory?.Tool(PageBytes(), LeastPage) ?? PageBytes()));
    }

    private int PageBytes() => (int)Math.Clamp(BitOperations.RoundUpToPowerOf2((ulong)Math.Max(0, _memory?.Ceiling ?? RunScratch.PageBytes) / 16), LeastPage, RunScratch.PageBytes);

    /// <summary>The bytes of the scratch's page at least.</summary>
    private const int LeastPage = 64 * 1024;

    /// <summary>The bits of the hash past the part's a share of a part brought back has of its own at most: 4096 shares, each a read of the part's runs.</summary>
    private const int MostShared = 12;

    /// <summary>
    /// A spilled part's groups in memory again: every run read back a page at a time and applied into
    /// the part's sub-tables, which merges the groups the runs share; the runs dropped.
    /// </summary>
    /// <remarks>
    /// Refused memory once nothing else goes on that would make the room, half the part's groups, by the next bit of their
    /// hashes, then half of those, each a read of the runs that keeps them alone: the runs stay with the part until its last
    /// share is brought back (<see cref="CorePart.Next"/>), as many again at a time once the room is back. A share refused at
    /// a sixteenth of the budget goes past it in its turn instead: others hold the rest.
    /// </remarks>
    internal async ValueTask MaterializeAsync(CorePart part, CancellationToken cancellationToken)
    {
        if (part.Runs is null)
        {
            return;
        }

        // Each part brought back gives its arrays back once delivered: they leave the query's count, the
        // next part under its budget alone.
        _account.Drops = true;
        TakePages();
        if (_memory is not { } memory)
        {
            _ = await ReadBackAsync(part, TakeTables(part), step: null, account: null, cancellationToken).ConfigureAwait(false);
            part.Runs = null;
            return;
        }

        if (_ordered is null)
        {
            _ordered = await OrderRunsAsync(memory, cancellationToken).ConfigureAwait(false);
        }
        else if (!memory.LineIsEmpty)
        {
            _ahead?.Release();
        }

        // What the part grouped in memory since it was first spilled is in no run: written as one more the first time the
        // part is refused memory, it is there to be read again.
        SubTable[] since = [];
        using MemoryStep step = memory.Step();
        HashSpan whole = HashSpan.Of(part.Index, part.Index + 1);
        HashSpan span = part.Next ?? whole;
        if (part.Next is not null && span.Doubles && memory.CanGrow(3 * _broughtBack))
        {
            span = span.Double;
        }

        bool past = false;
        while (true)
        {
            // An account of the attempt's own, which tells what it held and gives it all back at once. A Distinct's part,
            // whose keys are told as they enter its set, is refused between two pages alone.
            TableArrays account = TableArrays.OfStep(memory, step);
            account.Overdraws = past || Emitter is not null;
            _readBack = account;
            try
            {
                if (part.Tables.Count > 0)
                {
                    since = TakeTables(part);
                }

                part.Share(span.Shared - SpillRun.SectionBits, (int)((span.First - whole.First) / span.Width));
                long refused = 0;
                try
                {
                    refused = await ReadBackAsync(part, since, step, account, cancellationToken).ConfigureAwait(false);
                }
                catch (VortexMemoryException error) when (error.Asked > 0 && Emitter is null)
                {
                    refused = error.Asked;
                }

                if (refused == 0)
                {
                    _broughtBack = account.Out;
                    part.Next = span.Next;
                    part.Runs = span.Past == whole.Past ? null : part.Runs;
                    return;
                }

                // The groups are in the runs still, but those a Distinct told, written as told: read again once what they held
                // and the block refused are there, or half of them.
                _ahead?.Release();
                long held = account.Out;
                int groups = 0;
                foreach (SubTable table in part.Tables)
                {
                    groups += table.Keys.Count;
                }

                SubTable[] met = TakeTables(part);
                if (Emitter is not null)
                {
                    await WriteTablesAsync(part, met, emitted: true, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    foreach (SubTable table in met)
                    {
                        table.Release();
                    }
                }

                account.LetGo();
                if (since.Length > 0)
                {
                    await WriteTablesAsync(part, since, emitted: false, cancellationToken).ConfigureAwait(false);
                    since = [];
                }

                step.Refused(held, refused);
                if (!Halves(part, groups, held + account.Refused))
                {
                    past = !await step.HoldAsync(step.Asked, cancellationToken).ConfigureAwait(false);
                }
                else if (!await step.RoomAsync(step.Asked, cancellationToken).ConfigureAwait(false))
                {
                    span = span.Half;
                    step.Smaller();
                }
            }
            finally
            {
                _readBack = null;
                account.Step = null;
            }
        }
    }

    // What the last share of a part brought back held.
    private long _broughtBack;

    /// <summary>
    /// Whether a part, or its share, whose <paramref name="groups"/> held <paramref name="held"/> bytes, the block they were refused
    /// among them, is brought back in halves: not a page's, numbered whole; not one group's; nor one a sixteenth of the budget holds.
    /// </summary>
    private bool Halves(CorePart part, int groups, long held) => !Paged && groups > 1 && part.Shared < MostShared && held > _memory!.Ceiling / 16;

    /// <summary>
    /// The runs of the parts spilled as their readers read them, a part after the other: gathered first when they are many and
    /// small (<see cref="RunGather"/>), a lane's page holding a run of every part, and read ahead when the budget has the room.
    /// </summary>
    /// <returns>Where they lie, spans whose runs are in the order of their parts.</returns>
    private async ValueTask<RunSpan[]> OrderRunsAsync(QueryMemory memory, CancellationToken cancellationToken)
    {
        CorePart[] parts = SpilledList();
        RunSpan[] spans = SpansOf(parts, _scratch!);
        long stretches = parts.Sum(static part => (long)part.Runs!.Count);
        long room = memory.Room;

        // A Distinct's parts wait for their room holding what they told: nothing is held ahead of them.
        long ahead = Emitter is null && memory.LineIsEmpty ? RunsAhead.BytesOf(room) : 0;
        using (RunGather? gather = await RunGather.TryBeginAsync(spans, stretches, parts.Length, ahead, memory, _spill!, cancellationToken).ConfigureAwait(false))
        {
            if (gather is not null)
            {
                try
                {
                    (List<PartRun>[] runs, RunSpan[] gathered) = await GatherAsync(gather, parts, spans, cancellationToken).ConfigureAwait(false);
                    for (int p = 0; p < parts.Length; p++)
                    {
                        parts[p].Runs = runs[p];
                    }

                    _scratch = gather.File;
                    spans = gathered;
                    stretches = runs.Sum(static part => (long)part.Count);
                }
                catch (VortexMemoryException)
                {
                    // The scratch does not hold the runs twice: they are read as they are.
                    gather.File.Dispose();
                }
            }
        }

        _ahead = ahead > 0 ? RunsAhead.TryMake(spans, stretches, memory, room) : null;
        return spans;
    }

    /// <summary>The runs of <paramref name="parts"/>, which lie in <paramref name="spans"/>, written by <paramref name="gather"/>: a part's of a group in one run, two when only some were told to the emitter.</summary>
    private async ValueTask<(List<PartRun>[] Runs, RunSpan[] Spans)> GatherAsync(RunGather gather, CorePart[] parts, RunSpan[] spans, CancellationToken cancellationToken)
    {
        int entryBytes = Shape.Words * sizeof(ulong);
        List<PartRun>[] runs = Array.ConvertAll(parts, static _ => new List<PartRun>());
        RunSpan[] gathered = new RunSpan[gather.Groups];
        int[] next = new int[parts.Length];
        for (int g = 0; g < gathered.Length; g++)
        {
            (int first, int past) = gather.Open(g);
            long start = gather.At;
            for (int p = 0; p < parts.Length; p++)
            {
                List<PartRun> of = parts[p].Runs!;
                int from = next[p];
                while (next[p] < of.Count && of[next[p]].Offset < spans[past - 1].End)
                {
                    next[p]++;
                }

                foreach (bool emitted in (bool[])[true, false])
                {
                    long at = gather.At;
                    long entries = 0;
                    int span = first;
                    for (int r = from; r < next[p]; r++)
                    {
                        if (of[r].Emitted == emitted)
                        {
                            span = SpanOf(spans, span, of[r].Offset);
                            await gather.CopyAsync(span, of[r].Offset, of[r].Entries * entryBytes, cancellationToken).ConfigureAwait(false);
                            entries += of[r].Entries;
                        }
                    }

                    if (entries > 0)
                    {
                        runs[p].Add(new PartRun(at, entries, emitted));
                    }
                }
            }

            gathered[g] = new RunSpan(gather.File, start, gather.At);
        }

        await gather.EndAsync(cancellationToken).ConfigureAwait(false);
        return (runs, gathered);
    }

    /// <summary>
    /// The runs of <paramref name="parts"/> as they lie in <paramref name="file"/>, cut wherever one is followed by an earlier
    /// part's: each span is read from its start to its end by the parts in order.
    /// </summary>
    private RunSpan[] SpansOf(CorePart[] parts, SpillFile file)
    {
        // Each part's runs lie in the order they were written: the first of each, the least offset first.
        PriorityQueue<(int Part, int Run), long> next = new PriorityQueue<(int Part, int Run), long>(parts.Length);
        for (int p = 0; p < parts.Length; p++)
        {
            next.Enqueue((p, 0), parts[p].Runs![0].Offset);
        }

        int entryBytes = Shape.Words * sizeof(ulong);
        List<RunSpan> spans = [];
        long start = -1;
        long end = 0;
        int last = 0;
        while (next.TryDequeue(out (int Part, int Run) at, out long offset))
        {
            List<PartRun> runs = parts[at.Part].Runs!;
            if (start < 0 || at.Part < last)
            {
                if (start >= 0)
                {
                    spans.Add(new RunSpan(file, start, end));
                }

                start = offset;
            }

            last = at.Part;
            end = offset + (runs[at.Run].Entries * entryBytes);
            if (at.Run + 1 < runs.Count)
            {
                next.Enqueue((at.Part, at.Run + 1), runs[at.Run + 1].Offset);
            }
        }

        spans.Add(new RunSpan(file, start, end));
        return [.. spans];
    }

    /// <summary>The span of <paramref name="spans"/> that holds <paramref name="offset"/>, from <paramref name="from"/> on; -1 past the last, for a run written since.</summary>
    private static int SpanOf(RunSpan[]? spans, int from, long offset)
    {
        for (int s = Math.Max(0, from); s < spans?.Length; s++)
        {
            if (offset < spans[s].End)
            {
                return s;
            }
        }

        return -1;
    }

    /// <summary>
    /// The part's runs read back once and applied, then the sub-tables it made <paramref name="since"/> it first spilled, for
    /// <paramref name="step"/>, which are let go once the part is whole; of a share of the part, the entries it takes alone
    /// (<see cref="CorePart.Share"/>). A <c>Distinct</c>'s keys are told as they enter their set: each page waits for its
    /// room before it is applied (<see cref="Growth"/>), and what was refused is returned, 0 once the part is whole.
    /// </summary>
    private async ValueTask<long> ReadBackAsync(CorePart part, SubTable[] since, MemoryStep? step, TableArrays? account, CancellationToken cancellationToken)
    {
        List<PartRun> runs = part.Runs!;
        CoreApplier applier = new CoreApplier(this, lane: null);
        int entryBytes = Shape.Words * sizeof(ulong);
        int perPage = Page().Length / entryBytes;

        // The runs whose keys the emitter was told come back first, silently; then the others, whose
        // keys not among them are told as they enter the part's set; the sub-tables made since, in silence too, with them.
        foreach (bool emitted in (bool[])[true, false])
        {
            part.Silent = emitted;
            int held = 0;
            int span = 0;
            foreach (PartRun run in runs)
            {
                if (run.Emitted != emitted)
                {
                    continue;
                }

                long offset = run.Offset;
                long left = run.Entries;
                while (left > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int entries = (int)Math.Min(perPage - held, left);
                    int bytes = entries * entryBytes;

                    // Read into the words the batch is applied from, where they lie, small runs one after the other.
                    Memory<byte> into = _words.Bytes.AsMemory(held * entryBytes, bytes);
                    span = SpanOf(_ordered, span, offset);
                    ReadOnlyMemory<byte> ahead = _ahead is null || span < 0
                        ? default
                        : await _ahead.ReadAsync(span, offset, bytes, cancellationToken).ConfigureAwait(false);
                    if (ahead.IsEmpty)
                    {
                        await _scratch!.ReadAsync(offset, into, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        ahead.CopyTo(into);
                    }

                    held += part.Shared == 0 ? entries : applier.Keep(part, new PartBatch(_words, held * Shape.Words, entries) { Count = entries });
                    offset += bytes;
                    left -= entries;
                    if (held == perPage)
                    {
                        if (await ApplyPageAsync(part, applier, held, step, account, cancellationToken).ConfigureAwait(false) is > 0 and long refused)
                        {
                            return refused;
                        }

                        held = 0;
                    }
                }
            }

            if (held > 0 && await ApplyPageAsync(part, applier, held, step, account, cancellationToken).ConfigureAwait(false) is > 0 and long asked)
            {
                return asked;
            }
        }

        foreach (SubTable table in since)
        {
            table.DropUnmet();
            int from = 0;
            while (from < table.Keys.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                from = table.CopyEntries(Shape, from, _words, out int copied);
                if (copied > 0 && await ApplyPageAsync(part, applier, copied, step, account, cancellationToken).ConfigureAwait(false) is > 0 and long refused)
                {
                    return refused;
                }
            }
        }

        foreach (SubTable table in since)
        {
            table.Release();
        }

        part.Silent = false;
        return 0;
    }

    /// <summary>
    /// The first <paramref name="entries"/> entries of the words read applied to the part, its reader waited for when the
    /// values told it pass what may wait for it: 0, or the bytes a <c>Distinct</c>'s page may take, once nothing else goes on
    /// that would make the room and the part is brought back in halves (<see cref="Halves"/>).
    /// </summary>
    private async ValueTask<long> ApplyPageAsync(CorePart part, CoreApplier applier, int entries, MemoryStep? step, TableArrays? account, CancellationToken cancellationToken)
    {
        if (Emitter is not null && step is not null)
        {
            long growth = Growth(entries);
            if (Halves(part, part.Groups, account!.Out))
            {
                if (!await step.RoomAsync(growth, cancellationToken).ConfigureAwait(false))
                {
                    return growth;
                }
            }
            else
            {
                // What the process cannot hold ahead is asked again a block at a time, as the page is applied.
                _ = await step.HoldAsync(growth, cancellationToken).ConfigureAwait(false);
            }
        }

        PartBatch batch = new PartBatch(_words, 0, entries) { Count = entries };
        Pend(entries);
        try
        {
            applier.Apply(part, batch, burst: false);
        }
        catch (VortexMemoryException)
        {
            Pend(-entries);
            throw;
        }

        if (Emitter is { Overflowing: true } emitter)
        {
            await emitter.ReaderAsync(_memory, cancellationToken).ConfigureAwait(false);
        }

        return 0;
    }

    /// <summary>
    /// The part's sub-tables let go once delivered: their arrays back to the pool, their bytes kept
    /// reserved by the account for the parts still applied; once every part is applied, leaving the
    /// query's count; let go, past the first part brought back from the scratch.
    /// </summary>
    internal void Let(CorePart part)
    {
        Interlocked.Add(ref _tablesLet, part.Tables.Count);
        foreach (SubTable table in part.Tables)
        {
            table.Release();
        }

        part.Tables.Clear();
        part.Restart();
        Volatile.Write(ref part.Groups, 0);
        if (!_account.Drops && Volatile.Read(ref _allApplied))
        {
            _account.Clear();
        }
    }

    /// <summary>The spill's scratch closed and its file gone, the account cleared: the query is done with its parts.</summary>
    internal void CloseSpill()
    {
        _ahead?.Release();
        _ahead = null;
        _ordered = null;
        _spill?.Dispose();
        _scratch = null;
        _account.Drops = false;
        _account.Clear();
    }

    /// <summary>An empty sub-table's keys and slots: the result of a core delivered part by part, before its first part.</summary>
    internal (GroupKeys Keys, AggregateSlot[] Slots) Empty()
    {
        SubTable empty = NewTable(0);
        return (empty.Keys, empty.Slots);
    }

    /// <summary>
    /// The exception a query fails with when <paramref name="what"/> asks for <paramref name="bytes"/> of
    /// scratch more than <paramref name="budget"/> grants.
    /// </summary>
    internal static VortexMemoryException ScratchExceeded(ScratchBudget budget, string what, long bytes) => new VortexMemoryException(
        string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"The {what} asks for {bytes:N0} bytes of scratch more, past its scratch budget of {budget.CeilingBytes:N0} bytes, {budget.ReservedBytes:N0} of which the queries under it hold. Give its session a larger ScratchBudget, a larger QueryMemoryBudget, which spills less, or group by fewer keys at once."));

    /// <summary>The bytes free where <paramref name="directory"/> lies, or null when the system does not tell.</summary>
    internal static long? Free(string directory)
    {
        try
        {
            string? full = Path.GetFullPath(directory);
            if (OperatingSystem.IsWindows())
            {
                // A drive's letter alone names a drive there: a share's root names none.
                return Path.GetPathRoot(full) is [_, ':', ..] root ? new DriveInfo(root).AvailableFreeSpace : null;
            }

            // The system tells of any directory it is asked, so of the first of its parents when it is not made yet. Looked for
            // among the mounts instead, 26 of them listed at each call, a plan of a compaction took 61 us and 21 KB a partition
            // due, where the directory asked takes 1.3 us (2026-12-24).
            while (full is not null && !Directory.Exists(full))
            {
                full = Path.GetDirectoryName(full);
            }

            return full is null ? null : new DriveInfo(full).AvailableFreeSpace;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The parts never spilled let go once their groups are delivered, before the spilled ones come back,
    /// and what the account kept reserved, the slabs of the batches among it, given back to the query: the parts
    /// brought back reserve what they take, under the budget alone.
    /// </summary>
    internal void LetHeld()
    {
        foreach (CorePart part in _parts)
        {
            if (part.Runs is null)
            {
                Let(part);
            }
        }

        _account.Clear();
    }

    /// <summary>Whether <paramref name="directory"/> lies on a file system in memory, <c>tmpfs</c> or <c>ramfs</c>, as Linux's mounts say.</summary>
    internal static bool InMemory(string directory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        try
        {
            string full = Path.GetFullPath(directory);
            string? type = null;
            int longest = -1;
            foreach (string line in System.IO.File.ReadLines("/proc/mounts"))
            {
                string[] fields = line.Split(' ');
                if (fields.Length >= 3 && full.StartsWith(fields[1], StringComparison.Ordinal) && fields[1].Length > longest
                    && (full.Length == fields[1].Length || fields[1] == "/" || full[fields[1].Length] == '/'))
                {
                    longest = fields[1].Length;
                    type = fields[2];
                }
            }

            return type is "tmpfs" or "ramfs";
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
