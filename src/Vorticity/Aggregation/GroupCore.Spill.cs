using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The spill of the core: when the governor has nothing left to give back,
/// the part holding the most groups is taken out under its lock, the part starting again empty, and its
/// groups are written to the query's scratch as a run, a record and a key each, the entries of its
/// batches. At the end a spilled part's batches pending go to the scratch as one more run, and the
/// part's groups come back one part at a time as it is delivered: its runs applied into its sub-tables
/// again, which merges the groups the runs share, then given back.
/// </summary>
/// <remarks>
/// A part is a 256th of the key space: one held in memory again is that share of the groups, and a read
/// page. The runs are not sorted: a part comes back whole, by its sub-tables, never merged as a stream.
/// </remarks>
internal sealed partial class GroupCore
{
    private readonly SemaphoreSlim _spilling = new SemaphoreSlim(1, 1);
    private RunScratch? _scratch;
    private string? _scratchDirectory;

    // The free space of the scratch's directory, read once a 64th of it is written, not at every page: the pages are appended one at a time.
    private SpaceClaims _claims;
    private byte[]? _page;
    private Block<ulong> _words;
    private int _spilledParts;
    private long _spilledBytes;

    /// <summary>The parts the core wrote to its scratch.</summary>
    internal int SpilledParts => Volatile.Read(ref _spilledParts);

    /// <summary>The bytes it wrote there.</summary>
    internal long SpilledBytes => Interlocked.Read(ref _spilledBytes);

    /// <summary>Whether the core spills when its budget holds no more: under the governor, the plan not forbidding it.</summary>
    internal bool Spills => _memory is not null && _plan.CoreSpills;

    /// <summary>
    /// Whether a part may go to the scratch: the core spills, and a part holds groups. A stack its
    /// budget cannot take then waits, and its lane spills the largest part before its next batch.
    /// </summary>
    internal bool CanSpill => Spills && Largest() is not null;

    /// <summary>
    /// The parts holding the most, their groups and their entries pending, written to the scratch, their
    /// sub-tables and batches given back, the largest first, until the query holds no more than
    /// <see cref="QueryMemory.SpillsDownTo"/>, or every part once with <paramref name="whole"/>, for an older question that needs
    /// their room: the lanes' deposits go on into the parts, empty again. One spill at a time.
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
            do
            {
                // A query that failed leaves what it held, and a part a failed burst emptied counted still
                // pending: the loop would take it again and again, nothing given back, the lane never done.
                cancellationToken.ThrowIfCancellationRequested();
                if (Largest() is not { } part)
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

    /// <summary>The part whose sub-tables and pending entries hold the most, as their last application and deposits left them; null when none holds any.</summary>
    private CorePart? Largest()
    {
        CorePart? largest = null;
        long most = 0;
        foreach (CorePart part in _parts)
        {
            long held = Volatile.Read(ref part.Groups) + Volatile.Read(ref part.Pending.Value);
            if (held > most)
            {
                most = held;
                largest = part;
            }
        }

        return largest;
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
        RunScratch scratch = Scratch();
        int bytes = entries * Shape.Words * sizeof(ulong);
        if (!_claims.TryClaim(_scratchDirectory!, bytes))
        {
            throw _memory!.Exceeded("spill of a group by", -1, bytes, scratch: true);
        }

        // Under the host's scratch budget, every byte written counted, and given back when the scratch closes.
        if (_source?.Session.Options.ScratchBudget is { } budget && !budget.TryReserve(bytes))
        {
            _claims.Release(bytes);
            throw ScratchExceeded(budget, "spill of a group by", bytes);
        }

        Interlocked.Add(ref _spilledBytes, bytes);
        return await scratch.AppendAsync(Page().AsMemory(0, bytes), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The scratch, made at the first spill in the session's directory, never one in memory.</summary>
    private RunScratch Scratch()
    {
        if (_scratch is not null)
        {
            return _scratch;
        }

        string directory = ScratchDirectories.Of(_source?.Session.Options.ScratchDirectory);
        if (InMemory(directory))
        {
            throw new VortexMemoryException(
                $"The group by needs to spill, and its scratch directory {directory} lies on a file system in memory, which would take the memory spilling gives back. Give its session a ScratchDirectory on a disk.");
        }

        _scratchDirectory = directory;
        _scratch = new RunScratch(
            memoryBudget: 0, directory, sealFile: _source is { } source && SpillScope.SealsScratchOf(source.Session.Options));
        return _scratch;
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

        return _page = new byte[_memory?.Tool(PageBytes(), LeastPage) ?? PageBytes()];
    }

    private int PageBytes() => (int)Math.Clamp(BitOperations.RoundUpToPowerOf2((ulong)Math.Max(0, _memory?.Ceiling ?? RunScratch.PageBytes) / 16), LeastPage, RunScratch.PageBytes);

    /// <summary>The bytes of the scratch's page at least.</summary>
    private const int LeastPage = 64 * 1024;

    /// <summary>
    /// A spilled part's groups in memory again: every run read back a page at a time and applied into
    /// the part's sub-tables, which merges the groups the runs share; the runs dropped.
    /// </summary>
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
            await ReadBackAsync(part, TakeTables(part), step: null, cancellationToken).ConfigureAwait(false);
            return;
        }

        // What the part grouped in memory since it was first spilled is in no run: written as one more the first time the
        // part is refused memory, it is there to be read again.
        SubTable[] since = [];
        using MemoryStep step = memory.Step();
        while (true)
        {
            // An account of the attempt's own, which tells what it held and gives it all back at once. A Distinct's part,
            // which cannot start again, takes past the budget what a page asks beyond what it waited for.
            TableArrays account = TableArrays.OfStep(memory, step);
            account.Overdraws = Emitter is not null;
            _readBack = account;
            try
            {
                if (part.Tables.Count > 0)
                {
                    since = TakeTables(part);
                }

                await ReadBackAsync(part, since, step, cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (VortexMemoryException refused) when (refused.Asked > 0 && Emitter is null)
            {
                // The part's groups are in its runs still: read again once what they held and the block refused are there.
                long held = account.Out;
                _ = TakeTables(part);
                account.LetGo();
                if (since.Length > 0)
                {
                    await WriteTablesAsync(part, since, emitted: false, cancellationToken).ConfigureAwait(false);
                    since = [];
                }

                step.Refused(held, refused.Asked);
                if (!await step.HoldAsync(step.Asked, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }
            }
            finally
            {
                _readBack = null;
                account.Step = null;
            }
        }
    }

    /// <summary>
    /// The part's runs read back once and applied, then the sub-tables it made <paramref name="since"/> it first spilled, for
    /// <paramref name="step"/>, which are let go once the part is whole. A <c>Distinct</c>'s part, whose keys are told
    /// as they enter its set, cannot start again: each of its pages waits for its room before it is applied (<see cref="Growth"/>).
    /// </summary>
    private async ValueTask ReadBackAsync(CorePart part, SubTable[] since, MemoryStep? step, CancellationToken cancellationToken)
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
                    int entries = (int)Math.Min(perPage, left);
                    int bytes = entries * entryBytes;

                    // Read into the words the batch is applied from, where they lie: no copy of the page.
                    await _scratch!.ReadAsync(offset, _words.Bytes.AsMemory(0, bytes), cancellationToken).ConfigureAwait(false);
                    await ApplyPageAsync(part, applier, entries, step, cancellationToken).ConfigureAwait(false);
                    offset += bytes;
                    left -= entries;
                }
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
                if (copied > 0)
                {
                    await ApplyPageAsync(part, applier, copied, step, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        foreach (SubTable table in since)
        {
            table.Release();
        }

        part.Silent = false;
        part.Runs = null;
    }

    /// <summary>The first <paramref name="entries"/> entries of the words read applied to the part, its reader waited for when the values told it pass what may wait for it.</summary>
    private async ValueTask ApplyPageAsync(CorePart part, CoreApplier applier, int entries, MemoryStep? step, CancellationToken cancellationToken)
    {
        if (Emitter is not null && step is not null)
        {
            // What the process cannot hold ahead is asked again a block at a time, as the page is applied.
            _ = await step.HoldAsync(Growth(entries), cancellationToken).ConfigureAwait(false);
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
        if (_scratch is not null)
        {
            // What the claims counted, the bytes written: given back once, the claims emptied for a spill after this one,
            // which reads the free space again (SpilledBytes is the count the run reports).
            long claimed = _claims.ReleaseAll();
            _source?.Session.Options.ScratchBudget?.Release(claimed);
            _scratch.Dispose();
            _scratch = null;
        }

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
