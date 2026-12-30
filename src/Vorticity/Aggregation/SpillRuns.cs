using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// What a table's arrays would take more if more entries came, a group or a value each: what a lane
/// whose table spills asks the budget for before a batch, the batch's rows at most, rather than a doubling
/// of every array it holds, which a table at its size for good never makes.
/// </summary>
internal static class TableGrowth
{
    /// <summary>
    /// The bytes of the array that replaces one of <paramref name="length"/> elements of
    /// <paramref name="elementBytes"/> each, holding <paramref name="count"/> and taking
    /// <paramref name="more"/>, when they pass the <paramref name="usable"/> elements it fills before it
    /// doubles; 0 when they do not.
    /// </summary>
    internal static long Of(long count, long more, long length, long usable, int elementBytes)
    {
        if (count + more <= usable)
        {
            return 0;
        }

        long grown = Math.Max(1, length);
        long fill = Math.Max(1, usable);
        while (count + more > fill)
        {
            grown *= 2;
            fill *= 2;
        }

        return grown * elementBytes;
    }
}

/// <summary>
/// The bytes every spill of the process wrote to its scratch, the core's and the lanes': past a tenth
/// of the free space their directories leave, a spill fails rather than fill the disk.
/// </summary>
internal static class SpillSpace
{
    private static long s_spilled;

    /// <summary>
    /// Counts <paramref name="bytes"/> more written to <paramref name="directory"/>; false, nothing
    /// counted, when the free space left would fall under a tenth of what it and the spills make together.
    /// </summary>
    internal static bool TryClaim(string directory, long bytes) => TryClaim(GroupCore.Free(directory), bytes);

    /// <summary>As <see cref="TryClaim(string, long)"/>, the directory's free space read already, or null when the system does not tell.</summary>
    internal static bool TryClaim(long? free, long bytes)
    {
        long spilled = Atomic.Add(ref s_spilled, bytes);
        if (free is long left && left - bytes < (left + spilled) / 10)
        {
            Atomic.Add(ref s_spilled, -bytes);
            return false;
        }

        return true;
    }

    /// <summary>Gives back <paramref name="bytes"/> a spill counted: its file is gone.</summary>
    internal static void Release(long bytes) => Atomic.Add(ref s_spilled, -bytes);
}

/// <summary>
/// One writer's claims on its directory's free space (<see cref="SpillSpace"/>), the space read again once the writer has
/// written a 64th of it since, 64 MiB at least: a read asks the system twice, 1.3 µs, which a writer of pages of 64 KiB
/// need not pay at each one. The writer appends one page at a time.
/// </summary>
internal struct SpaceClaims
{
    private long? _free;
    private long _freeAt;
    private long _claimed;
    private bool _read;

    /// <summary>Counts <paramref name="bytes"/> more written to <paramref name="directory"/>; false, nothing counted, as <see cref="SpillSpace.TryClaim(string, long)"/>.</summary>
    internal bool TryClaim(string directory, long bytes)
    {
        if (!_read || _claimed - _freeAt > Math.Max(64L << 20, (_free ?? 0) / 64))
        {
            _free = GroupCore.Free(directory);
            _freeAt = _claimed;
            _read = true;
        }

        if (!SpillSpace.TryClaim(_free - (_claimed - _freeAt), bytes))
        {
            return false;
        }

        _claimed += bytes;
        return true;
    }

    /// <summary>Gives back <paramref name="bytes"/> just claimed, which another budget refused.</summary>
    internal void Release(long bytes)
    {
        SpillSpace.Release(bytes);
        _claimed -= bytes;
    }

    /// <summary>Gives back every byte claimed, the writer's file gone; how many they were.</summary>
    internal long ReleaseAll()
    {
        long claimed = _claimed;
        SpillSpace.Release(claimed);
        _claimed = 0;
        _read = false;
        return claimed;
    }
}

/// <summary>
/// What a query's lanes wrote to its scratch when its budget held their tables no more and the core could
/// not take them: a file a lane or a slot, the runs written to them, and what they cost. Disposed with the
/// query, its files gone and the scratch it held given back.
/// </summary>
internal sealed class SpillScope : IDisposable
{
    private readonly VortexSessionOptions _options;
    private readonly Lock _gate = new Lock();
    private readonly List<SpillFile> _files = [];
    private string? _directory;
    private long _written;
    private long _read;
    private long _reads;
    private int _runs;
    private int _passes = 1;
    private long _firstHeld = -1;

    internal SpillScope(VortexSessionOptions options, QueryMemory memory)
    {
        _options = options;
        Memory = memory;
    }

    /// <summary>The query's memory, which the spill's buffers are counted in.</summary>
    internal QueryMemory Memory { get; }

    /// <summary>Whether the spill's files are sealed: a session that seals its files keeps no plaintext of them on a disk.</summary>
    internal bool SealsScratch => SealsScratchOf(_options);

    /// <summary>Whether a session of <paramref name="options"/> seals its scratch.</summary>
    internal static bool SealsScratchOf(VortexSessionOptions options) => options.EncryptFiles && options.Keyring is not null;

    /// <summary>The lanes' tables written one at a time: what writing one takes past the budget is given back with it before the next.</summary>
    internal SemaphoreSlim Writing { get; } = new SemaphoreSlim(1, 1);

    /// <summary>The lanes that retire under pressure, rather than write their tables, while others still run.</summary>
    internal LaneRetirement Retirement { get; } = new LaneRetirement();

    /// <summary>The runs written.</summary>
    internal int Runs => Volatile.Read(ref _runs);

    /// <summary>The bytes the runs took in the scratch.</summary>
    internal long WrittenBytes => Atomic.Read(ref _written);

    /// <summary>The bytes read back from them.</summary>
    internal long ReadBytes => Atomic.Read(ref _read);

    /// <summary>The reads that took.</summary>
    internal long Reads => Atomic.Read(ref _reads);

    /// <summary>
    /// What the query held of its budget when its first run was written, a share of the ceiling; -1 before.
    /// The lanes ask for a doubling of every table that still grows before each batch, and a run comes
    /// when that no longer fits: what the tables held then is what the budget was used to.
    /// </summary>
    internal double FirstShare => _firstHeld < 0 ? -1 : (double)_firstHeld / Math.Max(1, Memory.Ceiling);

    /// <summary>A file of its own in the session's scratch directory, never one in memory.</summary>
    /// <exception cref="VortexMemoryException">The directory lies on a file system in memory.</exception>
    internal SpillFile NewFile()
    {
        lock (_gate)
        {
            if (_directory is null)
            {
                string directory = ScratchDirectories.Of(_options.ScratchDirectory);
                if (GroupCore.InMemory(directory))
                {
                    throw new VortexMemoryException(
                        $"The group by needs to spill, and its scratch directory {directory} lies on a file system in memory, which would take the memory spilling gives back. Give its session a ScratchDirectory on a disk.");
                }

                _directory = directory;
            }

            SpillFile file = new SpillFile(this, _directory, _options.ScratchBudget, _options.Degree);
            _files.Add(file);
            return file;
        }
    }

    /// <summary>Whether the host's scratch budget would keep as much again free, <paramref name="bytes"/> more written: what a query does without leaves the others' spills theirs.</summary>
    internal bool HasRoomTwice(long bytes) => _options.ScratchBudget is not { } budget || (budget.CeilingBytes - budget.ReservedBytes) / 2 >= bytes;

    /// <summary>A run of <paramref name="bytes"/> written: the first notes what the query held then.</summary>
    internal void Ran(long bytes)
    {
        Atomic.Add(ref _written, bytes);
        if (Interlocked.Increment(ref _runs) == 1)
        {
            _firstHeld = Memory.Held;
        }
    }

    /// <summary><paramref name="bytes"/> read back.</summary>
    internal void Read(long bytes)
    {
        Atomic.Add(ref _read, bytes);
        Atomic.Increment(ref _reads);
    }

    /// <summary>The most passes a part read back took (<see cref="RunMerge.MostPasses"/>); 1 when every part fit at once.</summary>
    internal int MergePasses => Volatile.Read(ref _passes);

    /// <summary>A part about to be merged again in <paramref name="passes"/> passes, its pairs a share at a time.</summary>
    internal void Passed(int passes)
    {
        int seen = Volatile.Read(ref _passes);
        while (passes > seen && Interlocked.CompareExchange(ref _passes, passes, seen) is var was && was != seen)
        {
            seen = was;
        }
    }

    /// <summary>Every file closed and gone, the scratch they held given back.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            foreach (SpillFile file in _files)
            {
                file.Dispose();
            }

            _files.Clear();
        }
    }
}

/// <summary>
/// A sketch of the distinct keys of a table, HyperLogLog's: 4 096 registers of a byte, each the most
/// leading zeros its keys' hashes show past the twelve bits that pick it, plus one. Two sketches merge by
/// their registers' maxima, the union's; an estimate errs by about 1.6 %. What tells, before a lane's
/// table is merged into another, how many of its keys that one lacks.
/// </summary>
internal sealed class KeySketch
{
    private const int Bits = 12;
    private readonly byte[] _registers = new byte[1 << Bits];

    /// <summary>Adds the keys of <paramref name="hashes"/>, their hashes under the merge's seed; a 0, a null group's, left out.</summary>
    internal void Add(ReadOnlySpan<ulong> hashes)
    {
        foreach (ulong hash in hashes)
        {
            if (hash == 0)
            {
                continue;
            }

            int register = (int)(hash >> (64 - Bits));
            byte rank = (byte)(BitOperations.LeadingZeroCount((hash << Bits) | (1UL << (Bits - 1))) + 1);
            if (rank > _registers[register])
            {
                _registers[register] = rank;
            }
        }
    }

    /// <summary>The keys of <paramref name="other"/> added: the union's sketch.</summary>
    internal void Merge(KeySketch other)
    {
        for (int i = 0; i < _registers.Length; i++)
        {
            _registers[i] = Math.Max(_registers[i], other._registers[i]);
        }
    }

    /// <summary>The distinct keys estimated, of this sketch's and <paramref name="with"/>'s union when given.</summary>
    internal double Estimate(KeySketch? with = null)
    {
        int m = _registers.Length;
        double sum = 0;
        int zeros = 0;
        for (int i = 0; i < m; i++)
        {
            int rank = with is null ? _registers[i] : Math.Max(_registers[i], with._registers[i]);
            sum += Math.ScaleB(1.0, -rank);
            zeros += rank == 0 ? 1 : 0;
        }

        double estimate = 0.7213 / (1 + (1.079 / m)) * m * m / sum;
        return estimate <= 2.5 * m && zeros > 0 ? m * Math.Log((double)m / zeros) : estimate;
    }

    /// <summary>
    /// The sketch of <paramref name="keys"/>, hashed a few at a time: a lane makes one when its memory runs out, and the hashes
    /// of all its keys at once, a tenth of its table, went past the budget, a lane beside another.
    /// </summary>
    internal static KeySketch Of(GroupKeys keys)
    {
        KeySketch sketch = new KeySketch();
        Span<int> groups = stackalloc int[GroupKeys.HashedAtOnce];
        Span<ulong> hashes = stackalloc ulong[GroupKeys.HashedAtOnce];
        for (int first = 0; first < keys.Count; first += groups.Length)
        {
            int count = keys.HashesFrom(first, groups, hashes);
            sketch.Add(hashes[..count]);
        }

        return sketch;
    }
}

/// <summary>
/// The lanes that retire under pressure: a lane whose table the budget holds no more, while others still
/// run, merges it into the table the retired lanes share and goes on with an empty one, taking no more
/// ranges past its own. A key every lane meets is then held once, not once a lane, and nothing goes to the
/// scratch while that table grows by less than the lanes give back. Once the merges show the lanes' keys
/// apart, half of what they merge or more new to the shared table, merging frees nothing and costs the
/// lanes that stop: the lanes spill instead.
/// </summary>
internal sealed class LaneRetirement
{
    /// <summary>The groups merged into the shared table past which what they brought new to it decides whether retiring pays.</summary>
    private const long Judged = 65_536;

    private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
    private long _merged;
    private long _grew;

    // The lanes that still take ranges: the last of them never retires, so that every range is read. And
    // the sketch of the shared table's keys.
    private int _takers;
    private KeySketch? _sketch;

    /// <summary>The table the retired lanes share, a partition no lane folds into; null before the first retires.</summary>
    internal AggregationPartition? Retired { get; private set; }

    /// <summary>The lanes that retired.</summary>
    internal int Lanes { get; private set; }

    /// <summary>The pass starts on <paramref name="lanes"/> lanes, each taking ranges: those that run, however many partitions it has.</summary>
    internal void Begin(int lanes) => _takers = lanes;

    /// <summary>
    /// <paramref name="lane"/>'s table merged into the shared one, the lane's emptied; the first lane's
    /// handed over whole. Whether it was, and whether the lane retires: one already
    /// <paramref name="retiring"/>, or another that takes ranges with it; the last one goes on, its table
    /// empty. A lane alone starts no shared table. When the shared table cannot take the lane's, the larger
    /// of the two goes to the scratch: the lane's, nothing merged; or the shared one, the lane's taking its
    /// place. Once merging no longer pays, the shared table goes to the scratch, and nothing is merged.
    /// </summary>
    internal async ValueTask<(bool Merged, bool Retires)> TakeAsync(AggregationPartition lane, bool retiring, CancellationToken cancellationToken)
    {
        Task turn = _gate.WaitAsync(cancellationToken);
        using (MemoryStep.Behind(lane.Step, turn))
        {
            await turn.ConfigureAwait(false);
        }
        try
        {
            int count = lane.Keys!.Count;
            if (_merged >= Judged && 2 * _grew >= _merged)
            {
                // The memory the shared table holds is given back once, its groups to the scratch.
                if (Retired is { Keys.Count: > 0 } stale)
                {
                    await stale.EvictAsync(cancellationToken, lane.Step).ConfigureAwait(false);
                }

                return (false, false);
            }

            bool retires = retiring || _takers > 1;
            if (Retired is null)
            {
                if (!retires)
                {
                    return (false, false);
                }

                _sketch = KeySketch.Of(lane.Keys);
                Retired = lane.Sibling();
                lane.HandTo(Retired);
            }
            else if (count > 0)
            {
                // The keys the shared table lacks, as the sketches tell, a tenth more for their error: what
                // it grows by. All of the lane's would ask for a doubling where the lanes meet the same keys.
                AggregationPartition retired = Retired;
                KeySketch sketch = KeySketch.Of(lane.Keys);
                double lacks = Math.Max(0, sketch.Estimate(_sketch) - _sketch!.Estimate());
                int grows = (int)Math.Min(count, (1.1 * lacks) + 1_024);

                // A shared table the budget cannot double fills tighter first: it holds every key past its
                // growth point, where a spill would write it whole. What the merge grows it by is reserved
                // before it starts, not only checked: the other lanes go on folding meanwhile.
                if (lane.Memory is not null && !await retired.ReserveAheadAsync(retired.GrowthFor(lane, grows), lane.Step, cancellationToken).ConfigureAwait(false)
                    && !(retired.Keys!.Squeeze(grows)
                        && await retired.ReserveAheadAsync(retired.GrowthFor(lane, grows), lane.Step, cancellationToken).ConfigureAwait(false)))
                {
                    if (retired.Keys!.Count <= count)
                    {
                        return (false, false);
                    }

                    await retired.EvictAsync(cancellationToken, lane.Step).ConfigureAwait(false);
                    lane.HandTo(retired);
                    _sketch = sketch;
                }
                else
                {
                    int before = retired.Keys!.Count;
                    int[]? numbers = null;
                    retired.MergeFrom(lane, ref numbers);
                    retired.EndMerge();
                    _sketch.Merge(sketch);
                    _merged += count;
                    _grew += retired.Keys.Count - before;
                    lane.Emptied();
                }
            }

            if (!retiring && retires)
            {
                Lanes++;
                _takers--;
            }

            return (true, retires);
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>
/// A lane's file in the scratch, which only that lane appends to: its runs one after the other, read back
/// at the end by whoever merges a part. Each byte written counts against a tenth of the directory's free
/// space and the host's scratch budget, given back when the file goes.
/// </summary>
internal sealed class SpillFile : IDisposable
{
    private readonly SpillScope _scope;
    private readonly string _directory;
    private readonly ScratchBudget? _budget;
    private readonly RunScratch _scratch;
    private SpaceClaims _claims;

    // The page its file is written by, held from its making to its end, as large as those the lanes write by. Of a mebibyte
    // whatever the budget, and counted nowhere, those of a few files passed a small one.
    private int _page;

    internal SpillFile(SpillScope scope, string directory, ScratchBudget? budget, int lanes)
    {
        _scope = scope;
        _directory = directory;
        _budget = budget;
        _page = SpillBuffer.PageOf(scope.Memory, lanes);
        scope.Memory.HoldOn(_page);
        _scratch = new RunScratch(memoryBudget: 0, directory, scope.SealsScratch, _page);
    }

    /// <summary>The bytes written.</summary>
    internal long Length => _scratch.Length;

    /// <summary>Appends <paramref name="bytes"/>.</summary>
    /// <returns>Where they start.</returns>
    /// <exception cref="VortexMemoryException">The directory's free space or the host's scratch budget does not take them.</exception>
    internal ValueTask<long> AppendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        long length = bytes.Length;
        if (!_claims.TryClaim(_directory, length))
        {
            throw _scope.Memory.Exceeded("spill of a group by", -1, length, scratch: true);
        }

        if (_budget is { } budget && !budget.TryReserve(length))
        {
            _claims.Release(length);
            throw GroupCore.ScratchExceeded(budget, "spill of a group by", length);
        }

        return _scratch.AppendAsync(bytes, cancellationToken);
    }

    /// <summary>Reads <paramref name="destination"/>'s length of bytes from <paramref name="offset"/>; several readers at once.</summary>
    internal ValueTask ReadAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        _scope.Read(destination.Length);
        return _scratch.ReadAsync(offset, destination, cancellationToken);
    }

    public void Dispose()
    {
        _budget?.Release(_claims.ReleaseAll());
        _scratch.Dispose();
        _scope.Memory.LetGo(_page);
        _page = 0;
    }
}

/// <summary>
/// One run: what a lane's table, or a distinct count's set, held when it went to the scratch, in
/// <see cref="Sections"/> sections one after the other in its file, a section the groups or values whose
/// hash has its top byte, the cut a merge in parts nests in. A part of 2^b of them is a stretch of
/// sections, one read.
/// </summary>
internal sealed class SpillRun(SpillFile file)
{
    /// <summary>The sections of a run: the top byte of a hash.</summary>
    internal const int Sections = 256;

    /// <summary>The bits a run's sections take of a hash.</summary>
    internal const int SectionBits = 8;

    /// <summary>What a run holds in memory for as long as the query reads it: where its sections start, and their entries.</summary>
    internal const int PlacesBytes = ((Sections + 1) * sizeof(long)) + (Sections * sizeof(int));

    /// <summary>
    /// The fewest bytes of groups worth a run: sixteen times its places. A share of the budget alone let the least fall with
    /// it: 32 questions short of memory wrote runs of 64 rows, 118,000 of them, whose places held 370 MiB of the gibibyte.
    /// </summary>
    internal const int LeastBytes = 16 * PlacesBytes;

    internal SpillFile File { get; } = file;

    /// <summary>Where each section starts in the file, then where the last ends.</summary>
    internal long[] Starts { get; } = new long[Sections + 1];

    /// <summary>The entries of each section.</summary>
    internal int[] Counts { get; } = new int[Sections];

    /// <summary>Whether a distinct count's set held the value of zero bits, which no section holds.</summary>
    internal bool Zero { get; set; }

    /// <summary>The bytes of the run.</summary>
    internal long Bytes => Starts[Sections] - Starts[0];

    /// <summary>The sections of part <paramref name="part"/> of 2^<paramref name="bits"/>: [first, past).</summary>
    internal static (int First, int Past) Of(int part, int bits) => (part << (SectionBits - bits), (part + 1) << (SectionBits - bits));

    /// <summary>
    /// <paramref name="count"/> entries written to <paramref name="file"/> as a run, a section after the other: a byte an entry
    /// for its section, then the entries placed section by section, as many sections at a time as there is room for the places
    /// of, one at least.
    /// </summary>
    /// <param name="file">The file the run goes to.</param>
    /// <param name="count">The entries.</param>
    /// <param name="sectionsOf">Gives each entry its section.</param>
    /// <param name="write">Writes a section's entries: those of the places given, from a first, so many of them.</param>
    /// <param name="memory">The memory of the query, which what writing takes never waits for (<see cref="QueryMemory.Tool"/>).</param>
    /// <param name="lanes">The lanes that write.</param>
    /// <param name="cancellationToken">Stops the writes.</param>
    internal static async ValueTask<SpillRun> WriteAsync(
        SpillFile file, int count, Action<byte[]> sectionsOf, Action<int[], int, int, SpillBuffer> write, QueryMemory memory, int lanes, CancellationToken cancellationToken)
    {
        SpillRun run = new SpillRun(file);
        SpillBuffer buffer = SpillBuffer.Writing(memory, lanes);
        long scratch = memory.Tool(count, count);
        try
        {
            byte[] sections = new byte[count];
            sectionsOf(sections);
            foreach (byte section in sections)
            {
                run.Counts[section]++;
            }

            long places = memory.Tool((long)count * sizeof(int), (long)run.Counts.Max() * sizeof(int));
            scratch += places;
            int[] placed = new int[places / sizeof(int)];
            int past;
            for (int first = 0; first < Sections; first = past)
            {
                past = Place(sections, run.Counts, first, placed);
                int at = 0;
                for (int section = first; section < past; section++)
                {
                    run.Starts[section] = file.Length + buffer.Length;
                    write(placed, at, run.Counts[section], buffer);
                    at += run.Counts[section];
                    if (buffer.Full)
                    {
                        await file.AppendAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
                        buffer.Clear();
                    }
                }
            }

            run.Starts[Sections] = file.Length + buffer.Length;
            if (buffer.Length > 0)
            {
                await file.AppendAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
                buffer.Clear();
            }

            return run;
        }
        finally
        {
            memory.LetGo(scratch);
            buffer.Release();
        }
    }

    /// <summary>
    /// The entries of the sections from <paramref name="first"/> on, as many whole sections as <paramref name="placed"/> holds,
    /// placed there section by section in their order: the first section not placed.
    /// </summary>
    private static int Place(ReadOnlySpan<byte> sections, ReadOnlySpan<int> counts, int first, Span<int> placed)
    {
        Span<int> next = stackalloc int[Sections];
        int past = first;
        for (int held = 0; past < counts.Length && counts[past] <= placed.Length - held; past++)
        {
            next[past] = held;
            held += counts[past];
        }

        for (int entry = 0; entry < sections.Length; entry++)
        {
            int section = sections[entry];
            if (section >= first && section < past)
            {
                placed[next[section]++] = entry;
            }
        }

        return past;
    }

    /// <summary>The entries of sections [<paramref name="first"/>, <paramref name="past"/>).</summary>
    internal long Entries(int first, int past)
    {
        long entries = 0;
        for (int section = first; section < past; section++)
        {
            entries += Counts[section];
        }

        return entries;
    }
}

/// <summary>
/// The bytes of a spill on their way to its file, or read back from it: a page, appended to the file once
/// full, grown past it only for a section that must be written whole, and counted in the query's memory,
/// past its budget if it must, given back when it is let go. Its bytes are the pool's: a table that goes to the scratch
/// takes one, as does each part read back, and 32 questions short of memory made 2.4 GiB of new arrays of them.
/// </summary>
internal sealed class SpillBuffer
{
    private readonly QueryMemory? _memory;
    private readonly MemoryStep? _step;
    private readonly bool _writes;
    private byte[] _bytes = [];
    private int _length;

    /// <summary>A buffer of a page of <see cref="PageOf"/>'s bytes, taken now, from what <paramref name="step"/> holds ahead first.</summary>
    internal SpillBuffer(QueryMemory memory, MemoryStep step)
    {
        _memory = memory;
        _step = step;
        Page = PageOf(memory, lanes: 1);
        Grow(Page);
    }

    private SpillBuffer(QueryMemory? memory, int page)
    {
        _memory = memory;
        _writes = true;
        Page = page;
        _bytes = Blocks.Rent<byte>(page).Bytes!;
    }

    /// <summary>
    /// A buffer that writes what gives memory back: a page of <see cref="PageOf"/>'s bytes, less of them for want of room
    /// (<see cref="QueryMemory.Tool"/>), and as many as a section past its page takes, a 256th of what is written.
    /// </summary>
    internal static SpillBuffer Writing(QueryMemory? memory, int lanes = 1)
    {
        int page = PageOf(memory, lanes);
        return new SpillBuffer(memory, (int)(memory?.Tool(page, LeastPage) ?? page));
    }

    /// <summary>A buffer that reads back a page at a time what a piece of work begun goes on with, never refused either: as <see cref="Writing"/>'s.</summary>
    internal static SpillBuffer Reading(QueryMemory memory, int lanes) => Writing(memory, lanes);

    private SpillBuffer(QueryMemory memory) => _memory = memory;

    /// <summary>A buffer that takes its bytes as they are written, for what stays in memory and is never cut in pages for a file.</summary>
    internal static SpillBuffer Growing(QueryMemory memory) => new SpillBuffer(memory);

    /// <summary>
    /// The bytes a lane writes or reads at a time: a 64th of the budget's ceiling shared by the lanes, and by the questions
    /// that hold memory under it, a power of two from 4 KiB to a megabyte. Taken past the budget while the lane gives back
    /// what it spills, every lane's at once is a sixty-fourth of the ceiling at most.
    /// </summary>
    /// <remarks>
    /// Shared by the lanes alone, the pages of 32 questions of eight lanes held 256 MiB of the 600 that a limit of a gibibyte
    /// left them, from their first run to their end, and the tables had the rest to fold in.
    /// </remarks>
    internal static int PageOf(QueryMemory? memory, int lanes)
    {
        long share = (memory?.Ceiling ?? (1L << 26)) / 64 / Math.Max(1, lanes) / Math.Max(1, memory?.Budget.ActiveQueries ?? 1);
        return (int)BitOperations.RoundUpToPowerOf2((ulong)Math.Clamp(share, LeastPage, 1 << 20));
    }

    private const int LeastPage = 4096;

    /// <summary>The bytes of its page.</summary>
    internal int Page { get; }

    internal int Length => _length;

    /// <summary>The bytes it holds of its query's memory.</summary>
    internal long Held => _bytes.Length;

    /// <summary>Whether its page is full: what it holds goes to the file before more is written.</summary>
    internal bool Full => _length >= Page;

    /// <summary>What was written, the first byte first.</summary>
    internal ReadOnlyMemory<byte> Written => _bytes.AsMemory(0, _length);

    /// <summary>The room left in its page, written next, then <see cref="Advance"/>.</summary>
    internal Span<byte> Room => _bytes.AsSpan(_length, Math.Max(0, Page - _length));

    /// <summary><paramref name="bytes"/> of <see cref="Room"/> written.</summary>
    internal void Advance(int bytes) => _length += bytes;

    /// <summary>The bytes read back into it.</summary>
    internal ReadOnlySpan<byte> Span(int length) => _bytes.AsSpan(0, length);

    internal void Clear() => _length = 0;

    /// <summary>Room for <paramref name="length"/> bytes, from the first, what it held before lost.</summary>
    internal Memory<byte> Ensure(int length)
    {
        Grow(length);
        return _bytes.AsMemory(0, length);
    }

    /// <summary><paramref name="bytes"/> more, written next: the room checked here, grown out of line.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> Take(int bytes)
    {
        int at = _length;
        if (at + bytes > _bytes.Length)
        {
            Grow(at + bytes);
        }

        _length = at + bytes;
        return _bytes.AsSpan(at, bytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Write<T>(T value)
        where T : unmanaged => MemoryMarshal.Write(Take(Unsafe.SizeOf<T>()), in value);

    /// <summary>Bytes after their length, one room taken for both.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteBytes(ReadOnlySpan<byte> value)
    {
        Span<byte> taken = Take(sizeof(int) + value.Length);
        MemoryMarshal.Write(taken, value.Length);
        value.CopyTo(taken[sizeof(int)..]);
    }

    /// <summary>Writes <paramref name="value"/> again at <paramref name="at"/>, written before: a count known once what it counts is written.</summary>
    internal void Patch<T>(int at, T value)
        where T : unmanaged => MemoryMarshal.Write(_bytes.AsSpan(at), in value);

    /// <summary>The buffer let go, its bytes given back.</summary>
    internal void Release()
    {
        byte[] bytes = _bytes;
        _bytes = [];
        _length = 0;
        _memory?.LetGo(bytes.Length);
        Blocks.ReturnBytes(bytes);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Grow(int length)
    {
        if (length <= _bytes.Length)
        {
            return;
        }

        int grown = (int)Blocks.BytesFor<byte>(Scratch.Capacity(length, _bytes.Length));
        long more = grown - _bytes.Length;
        if (_writes)
        {
            _ = _memory?.Tool(more, more);
        }
        else
        {
            if (_step is null)
            {
                _memory?.HoldOn(more);
            }
            else if (_step.TryGrow(more))
            {
                _memory?.Measure(more);
            }
            else
            {
                // Its step starts again, once what it reads into is let go.
                throw _memory!.Exceeded("group by", -1, more);
            }
        }

        byte[] larger;
        try
        {
            larger = Blocks.Rent<byte>(grown).Bytes!;
        }
        catch (OutOfMemoryException failure) when (_memory is not null)
        {
            _memory.LetGo(more);
            throw _memory.HeapExceeded("group by", more, again: false, failure);
        }

        _bytes.AsSpan(0, _length).CopyTo(larger);
        Blocks.ReturnBytes(_bytes);
        _bytes = larger;
    }
}

/// <summary>The bytes of a section read back, a value after the other, in the order they were written.</summary>
internal ref struct SpillReader(ReadOnlySpan<byte> bytes) : IWordSource
{
    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private int _at;

    /// <summary>The next word, a sketch's as it wrote them.</summary>
    public long NextWord() => Read<long>();

    internal T Read<T>()
        where T : unmanaged
    {
        T value = MemoryMarshal.Read<T>(_bytes[_at..]);
        _at += Unsafe.SizeOf<T>();
        return value;
    }

    /// <summary>The next <paramref name="length"/> bytes as they lie.</summary>
    internal ReadOnlySpan<byte> Bytes(int length)
    {
        ReadOnlySpan<byte> bytes = _bytes.Slice(_at, length);
        _at += length;
        return bytes;
    }

    /// <summary>Bytes written after their length (<see cref="SpillBuffer.WriteBytes"/>).</summary>
    internal ReadOnlySpan<byte> Bytes() => Bytes(Read<int>());

    /// <summary>The next values, copied into <paramref name="into"/>.</summary>
    internal void Read<T>(Span<T> into)
        where T : unmanaged => Bytes(into.Length * Unsafe.SizeOf<T>()).CopyTo(MemoryMarshal.AsBytes(into));
}

/// <summary>
/// The parts of a group by whose lanes wrote their tables to the scratch, read back from the runs: a part
/// is a stretch of every run's sections, each section's groups made into slots of their own and merged
/// into the part's table as a lane's table merges into a part's. The table grows from an account of its own
/// under the query's memory, each array reserved before it comes: runs that share keys count more
/// entries than the part holds groups. The files go once the last part is merged.
/// </summary>
internal sealed class RunMerge(
    RunStream[] streams, GroupKeys kind, AggregationPlan plan, AggregateSlot?[] settled, int[] inputs, ScanSource source, QueryMemory memory, SpillScope spill,
    int bits, int readBytes, RunsAhead? ahead) : PartSource
{
    // The hashes of each part: a stretch of the sections each at first, then the halves cut from a part refused, at the end.
    private readonly List<HashSpan> _spans = SpansOf(bits);

    internal override int Parts
    {
        get
        {
            lock (_spans)
            {
                return _spans.Count;
            }
        }
    }

    private static List<HashSpan> SpansOf(int bits)
    {
        List<HashSpan> spans = new List<HashSpan>(1 << bits);
        for (int part = 0; part < 1 << bits; part++)
        {
            (int first, int past) = SpillRun.Of(part, bits);
            spans.Add(HashSpan.Of(first, past));
        }

        return spans;
    }

    /// <summary>The hashes of part <paramref name="part"/>, those left once halved.</summary>
    private HashSpan SpanOf(int part)
    {
        lock (_spans)
        {
            return _spans[part];
        }
    }

    /// <summary>Part <paramref name="part"/> left the first half of its hashes, the others a part at the end, which whoever merges next takes.</summary>
    private void Halve(int part)
    {
        lock (_spans)
        {
            HashSpan half = _spans[part].Half;
            _spans[part] = half;
            _spans.Add(half.Next);
        }
    }

    internal (GroupKeys Keys, AggregateSlot[] Slots) Empty() => (kind.ForSpill(null), AggregationPartition.NewSlots(plan, settled, source));

    // Whether the plan counts distinct pairs (AggregateSlot.CountsPairs), known at the first merge.
    private bool? _countsPairs;

    /// <summary>The most passes a part's distinct pairs are merged in, each a read of the part's runs.</summary>
    internal const int MostPasses = 1024;

    /// <summary>
    /// A part merged in one pass, as its runs hold it. Refused memory, it gives back what it took and waits for that much and
    /// the block it was refused, then reads its runs again (<see cref="MemoryStep"/>). Once no other work under the budget
    /// would make the room, it keeps half its hashes and leaves the others to a part of their own (<see cref="Halve"/>), a
    /// part of a section's when a section's are too many, read with the section's others and kept apart from them. One group
    /// that outweighs the budget by its distinct values is merged in four times as many passes, and so on, each a read of
    /// the part's runs that keeps a share of the values alone (<see cref="PairPass"/>). A heap that runs out refuses it as
    /// the budget does.
    /// </summary>
    /// <remarks>
    /// Halves make the part's tables smaller, passes its tables and the distinct pairs of the section it reads, neither the
    /// page its runs are read through nor a section's other states: once what they make smaller weighs a sixteenth of the
    /// budget, with the block refused, the part goes past it in its turn, the one work under the budget that does. Weighed
    /// without that block, tables of a sixteenth took 900 KiB past 4 MiB at once, and without the pairs read, a part of one
    /// group 3 276. A page refused under a limit others held whole made 1024 passes of tables still empty, thirty seconds for
    /// a million rows; tables lighter than their page went past it at once, a group's pairs to twice the budget.
    /// </remarks>
    internal override async ValueTask<(GroupKeys Keys, AggregateSlot[] Slots, long Reserved, long Measured)> MergeAsync(int part, CancellationToken cancellationToken)
    {
        using MemoryStep step = memory.Step();
        int passes = 1;
        bool past = false;
        while (true)
        {
            // What the attempt held when it was refused, everything given back since. The states each section is read into,
            // counted under an account of their own and given back at each section's end, the part's account holding its table
            // alone: made on none and never given back, fifty runs of 256 sections left 12 800 sets of slots to the collector,
            // uncounted, as the query ran short of memory.
            Attempt attempt = new Attempt { GoesPast = past, Reading = new TableArrays(memory) { Exact = true, Step = step, Overdraws = past } };
            try
            {
                return await MergeAsync(SpanOf(part), passes, step, attempt, cancellationToken).ConfigureAwait(false);
            }
            catch (OutOfMemoryException failure) when (past)
            {
                throw memory.HeapExceeded("group by", 0, again: false, failure);
            }
            catch (Exception failure) when (failure is OutOfMemoryException or VortexMemoryException { Asked: > 0 })
            {
                ahead?.Release();
                long asked = memory.Ceiling;
                if (failure is VortexMemoryException refused)
                {
                    asked = refused.Asked;
                }
                else
                {
                    // The heap ran out on an object of its own, a section's states: no count tells what it lacks, and the whole
                    // budget is asked for, as for a block (QueryMemory.HeapExceeded).
                    QueryMemoryBudget.Process.MakeRoom();
                }

                step.Refused(attempt.Held, asked);
                if (await step.RoomAsync(step.Asked, cancellationToken).ConfigureAwait(false))
                {
                    continue;
                }

                long least = memory.Ceiling / 16;
                if (attempt.Tables > least && attempt.Groups > 1 && SpanOf(part).Width > 1)
                {
                    Halve(part);
                    step.Smaller();
                }
                else if (attempt.Tables + attempt.PairsRead > least && passes < MostPasses && CountsPairs())
                {
                    passes *= 4;
                    step.Smaller();
                    spill.Passed(passes);
                }
                else if (!await step.HoldAsync(step.Asked, cancellationToken).ConfigureAwait(false))
                {
                    past = true;
                }
            }
        }
    }

    /// <summary>One read of a part's runs: what it held of the query's memory when it was refused more, and what its tables did of it.</summary>
    private sealed class Attempt
    {
        internal long Held { get; set; }

        /// <summary>What its tables held, with the block they were refused if one of theirs was (<see cref="TableArrays.Refused"/>).</summary>
        internal long Tables { get; set; }

        /// <summary>
        /// What the states of the section it read held, with the block they were refused if one of theirs was, when distinct
        /// pairs are the most of them: a pass reads those of its share alone. 0 when they are not, or between two sections.
        /// </summary>
        internal long PairsRead { get; private set; }

        /// <summary>What the states of the section it read held.</summary>
        internal long StatesRead { get; private set; }

        /// <summary>The account of the states each section is read into.</summary>
        internal required TableArrays Reading { get; init; }

        /// <summary>The groups its tables held.</summary>
        internal int Groups { get; set; }

        /// <summary>Refused memory as it read a section into <paramref name="states"/>, or merged them: what they held, before they are given back.</summary>
        internal void Refused(AggregateSlot[] states)
        {
            StatesRead = Reading.Reserved;
            long pairs = 0;
            foreach (AggregateSlot slot in states)
            {
                pairs += slot.CountsPairs ? slot.Footprint : 0;
            }

            PairsRead = 2 * pairs >= StatesRead ? StatesRead + Reading.Refused : 0;
        }

        /// <summary>Whether it is refused nothing, what it takes counted past what the process may hold.</summary>
        internal bool GoesPast { get; init; }
    }

    /// <summary>Whether a slot of the plan counts distinct pairs.</summary>
    private bool CountsPairs() =>
        _countsPairs ??= Array.Exists(AggregationPartition.NewSlots(plan, settled, source), static slot => slot.CountsPairs);

    private async ValueTask<(GroupKeys Keys, AggregateSlot[] Slots, long Reserved, long Measured)> MergeAsync(
        HashSpan span, int passes, MemoryStep step, Attempt attempt, CancellationToken cancellationToken)
    {
        (int first, int past) = span.Sections;

        // Each array reserved alone, nothing ahead: a quarter of a megabyte ahead a part outweighs the
        // small parts of a small budget.
        TableArrays account = new TableArrays(memory) { Exact = true, Step = step, Overdraws = attempt.GoesPast };
        GroupKeys keys = kind.ForSpill(account);
        AggregateSlot[] slots = AggregationPartition.NewSlots(plan, settled, source, out _, account);

        SpillBuffer? buffer = null;
        try
        {
            buffer = attempt.GoesPast ? SpillBuffer.Reading(memory, lanes: 1) : new SpillBuffer(memory, step);
            for (int pass = 0; pass < passes; pass++)
            {
                PairPass which = new PairPass(pass, passes);
                for (int r = 0; r < streams.Length; r++)
                {
                    // As many of the stream's sections at a time as a read of readBytes takes, one at least.
                    RunStream stream = streams[r];
                    int section = first;
                    while (section < past)
                    {
                        int end = section + 1;
                        while (end < past && stream.Starts[end + 1] - stream.Starts[section] <= readBytes)
                        {
                            end++;
                        }

                        int length = checked((int)(stream.Starts[end] - stream.Starts[section]));
                        if (length > readBytes && stream.Runs.Length > 1)
                        {
                            // A section past a read, one of every run of the stream: a run's at a time.
                            await MergeSectionAsync(stream, section, span, buffer, keys, slots, which, attempt, cancellationToken).ConfigureAwait(false);
                        }
                        else if (length > 0)
                        {
                            ReadOnlyMemory<byte> bytes = ahead is null
                                ? default
                                : await ahead.ReadAsync(r, stream.Starts[section], length, cancellationToken).ConfigureAwait(false);
                            if (bytes.IsEmpty)
                            {
                                Memory<byte> into = buffer.Ensure(length);
                                await stream.File.ReadAsync(stream.Starts[section], into, cancellationToken).ConfigureAwait(false);
                                bytes = into;
                            }

                            MergeStretch(stream, section, end, span, bytes.Span, keys, slots, which, attempt);
                        }

                        section = end;
                    }
                }

                // The pass's pairs forgotten, their counts kept; the last's arrays given back, the counts all that answers.
                if (passes > 1)
                {
                    foreach (AggregateSlot slot in slots)
                    {
                        if (slot.CountsPairs)
                        {
                            slot.PassDone(last: pass == passes - 1);
                        }
                    }
                }
            }

            buffer.Release();
            buffer = null;
            attempt.Reading.LetGo();
            if (!memory.LineIsEmpty)
            {
                ahead?.Release();
            }

            // What the account holds goes to the part, which gives it back once its batches are done with, their own blocks
            // counted as they are rented: the account forgets it, and the part's arrays go back to the pool counted nowhere.
            // Kept by both, each part was given back twice, its arrays when built and its reservation when read, and the
            // query's memory fell below zero in every spilled group by, the budget counting less than the query held until
            // it ended.
            long reserved = account.Reserved;
            long measured = account.Out;
            account.Forget();
            return (keys, slots, reserved, measured);
        }
        catch
        {
            attempt.Tables = account.Reserved + account.Refused;
            attempt.Groups = keys.Count;
            attempt.Held = account.Reserved + attempt.StatesRead + (buffer?.Held ?? 0);
            buffer?.Release();
            attempt.Reading.LetGo();
            account.LetGo();
            throw;
        }
    }

    /// <summary>Section <paramref name="section"/> of a stream, read through <paramref name="buffer"/> and merged a run after the other.</summary>
    private async ValueTask MergeSectionAsync(
        RunStream stream, int section, HashSpan span, SpillBuffer buffer, GroupKeys keys, AggregateSlot[] slots, PairPass pass, Attempt attempt, CancellationToken cancellationToken)
    {
        long at = stream.Starts[section];
        foreach (SpillRun run in stream.Runs)
        {
            int length = checked((int)(run.Starts[section + 1] - run.Starts[section]));
            if (length > 0)
            {
                Memory<byte> into = buffer.Ensure(length);
                await stream.File.ReadAsync(at, into, cancellationToken).ConfigureAwait(false);
                MergeSections(run, section, section + 1, span, into.Span, keys, slots, pass, attempt);
                at += length;
            }
        }
    }

    /// <summary>Sections [<paramref name="first"/>, <paramref name="past"/>) of a stream, read back into <paramref name="bytes"/>, merged a run after the other, each section's in the runs' order.</summary>
    private void MergeStretch(RunStream stream, int first, int past, HashSpan span, ReadOnlySpan<byte> bytes, GroupKeys keys, AggregateSlot[] slots, PairPass pass, Attempt attempt)
    {
        if (stream.Runs is [SpillRun alone])
        {
            MergeSections(alone, first, past, span, bytes, keys, slots, pass, attempt);
            return;
        }

        for (int section = first; section < past; section++)
        {
            foreach (SpillRun run in stream.Runs)
            {
                int length = (int)(run.Starts[section + 1] - run.Starts[section]);
                if (length > 0)
                {
                    MergeSections(run, section, section + 1, span, bytes[..length], keys, slots, pass, attempt);
                    bytes = bytes[length..];
                }
            }
        }
    }

    /// <summary>
    /// The groups of sections [<paramref name="first"/>, <paramref name="past"/>) of a run, read back into
    /// <paramref name="bytes"/>, merged into the part's table: in a pass past the first (<paramref name="pass"/>), the
    /// distinct pairs of its share alone, the other states merged once already; of a part of a section
    /// (<see cref="HashSpan.Partial"/>), the groups <paramref name="span"/> holds alone.
    /// </summary>
    private void MergeSections(SpillRun run, int first, int past, HashSpan span, ReadOnlySpan<byte> bytes, GroupKeys keys, AggregateSlot[] slots, PairPass pass, Attempt attempt)
    {
        SpillReader reader = new SpillReader(bytes);
        ScratchBlock<int> map = default;
        try
        {
            MergeSections(run, first, past, span, ref reader, keys, slots, pass, ref map, attempt);
        }
        finally
        {
            Scratch.Return(ref map);
        }
    }

    private void MergeSections(
        SpillRun run, int first, int past, HashSpan span, ref SpillReader reader, GroupKeys keys, AggregateSlot[] slots, PairPass pass, ref ScratchBlock<int> map, Attempt attempt)
    {
        for (int section = first; section < past; section++)
        {
            int count = run.Counts[section];
            if (count == 0)
            {
                continue;
            }

            // The section's keys, each to its group in the part; then its states into slots of their own,
            // groups 0 on, records first, then what each slot keeps apart; then merged.
            Scratch.Grow(ref map, span.Partial ? 2 * count : count);
            Span<int> into = map.AsSpan(0, count);
            ReadOnlySpan<int> chosen = Numbers.Upto(count);
            if (span.Partial)
            {
                Span<int> places = map.AsSpan(count, count);
                int held = ReadChosen(ref reader, span, keys, into, places, attempt.Reading);
                into = into[..held];
                chosen = places[..held];
            }
            else
            {
                keys.ReadKeys(ref reader, into);
            }

            InjectedRefusals.FailHeap();
            AggregateSlot[] read = AggregationPartition.NewSlots(plan, settled, source, out GroupRecords? records, attempt.Reading);
            try
            {
                records?.Read(ref reader, count);
                for (int i = 0; i < read.Length; i++)
                {
                    if (inputs[i] != AggregationPartition.Settled && read[i].StateBytes == 0)
                    {
                        read[i].ReadStates(ref reader, count, pass);
                    }
                }

                for (int i = 0; i < slots.Length; i++)
                {
                    slots[i].EnsureGroups(keys.Count);
                    if (inputs[i] != AggregationPartition.Settled && (pass.Pass == 0 || slots[i].CountsPairs))
                    {
                        slots[i].MergeFrom(read[i], chosen, into);
                    }
                }
            }
            catch (VortexMemoryException)
            {
                attempt.Refused(read);
                throw;
            }
            finally
            {
                // The section's states back to their account, the shared answers of settled slots left alone.
                records?.Release();
                for (int i = 0; i < read.Length; i++)
                {
                    if (inputs[i] != AggregationPartition.Settled)
                    {
                        read[i].Release();
                    }
                }
            }
        }
    }

    /// <summary>
    /// A section's keys, as many as <paramref name="into"/> holds, those whose hash <paramref name="span"/> holds added to
    /// <paramref name="keys"/>: their places in the section into <paramref name="places"/>, and their groups in
    /// <paramref name="keys"/> into <paramref name="into"/>, as many as it returns.
    /// </summary>
    private int ReadChosen(ref SpillReader reader, HashSpan span, GroupKeys keys, Span<int> into, Span<int> places, TableArrays reading)
    {
        GroupKeys section = kind.ForSpill(reading);
        Block<ulong> hashes = default;
        Block<int> groups = default;
        try
        {
            section.ReadKeys(ref reader, into);
            hashes = Blocks.Rent<ulong>(into.Length);
            groups = Blocks.Rent<int>(into.Length);
            section.Hashes(into, hashes.AsSpan(0, into.Length));
            int held = 0;
            for (int i = 0; i < into.Length; i++)
            {
                if (span.Holds(hashes[i]))
                {
                    groups[held] = into[i];
                    places[held++] = i;
                }
            }

            section.MergeInto(keys, groups.AsSpan(0, held), into[..held]);
            return held;
        }
        finally
        {
            Blocks.Return(hashes);
            Blocks.Return(groups);
            section.Release();
        }
    }

    /// <summary>The runs' files closed and gone.</summary>
    internal override void Release()
    {
        ahead?.Release();
        spill.Dispose();
    }

    /// <summary>The part's keys and slots back to the pool, counted nowhere: what they held is the part's to give back.</summary>
    internal override void LetPartGo(GroupKeys keys, AggregateSlot[] slots)
    {
        keys.Release();
        AggregationPartition.ReleaseSlots(slots);
    }

    internal override AggregationRun Finished(AggregationRun run) => run.Spilled(spill);
}
