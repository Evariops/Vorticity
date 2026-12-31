using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Paging;

namespace Vorticity.Dataset;

/// <summary>
/// The memory of one compaction job, a work under the jobs' budget of the session: its inputs' scans take theirs in rooms of
/// it, its merge and its writers in others. And the copies of its inputs in the local scratch, which it reads them from once
/// they are large enough (<see cref="JobInputs"/>).
/// </summary>
/// <remarks>
/// <para>
/// Nothing of a job is priced before it runs. An input's scan that lacks room for its next batch, on the flow that drives the
/// job, has the job give back what it holds past what it needs to go on, a level at a time (<see cref="MakeRoomAsync"/>): at
/// 0, its writers copy the runs they keep of the inputs done, which go; at 1, the blocks in flight on its writers' lines
/// land; at 2, the slices merged ahead are given up and the batches decoded ahead given back; at 3, its writers end their
/// group of rows, each column writing what it gathered. The scan then waits for the other works of the session. Work started
/// ahead, a window decoded ahead, a slice merged ahead, a block in flight, is not started while there is no room for it.
/// </para>
/// <para>
/// Once nobody has anything left to give back, the merge ends at the key it reached and the job commits what it merged: the
/// object it was writing is sealed when every row left lies past the last key written, which the next key of the input that
/// found no room, read in its file, says (<see cref="IMergedRuns.Stopped"/>). A job so ended before it sealed an object
/// commits nothing, and its handle plans again, smaller, until nothing makes it smaller: it then runs in its turn, one such
/// job at a time in the process, and takes what it cannot go on without whether there is room or not
/// (<see cref="Room.Owing"/>).
/// </para>
/// <para>
/// What the merge makes of its inputs, its keys and its windows, and what a lane of its writers takes in the middle of a
/// chunk, is refused nothing: neither can be left half done. The writer waits on the job's flow alone, between two blocks or
/// before a chunk leaves for its emission, which changes nothing of what it writes (<see cref="WriterMemory"/>).
/// </para>
/// </remarks>
internal sealed class JobMemory : IAsyncDisposable
{
    private readonly VortexDataset _dataset;
    private readonly WorkOwner _owner;
    private readonly Room _merge;
    private JobInputs? _copies;

    /// <summary>
    /// The memory of a job of <paramref name="dataset"/>, under its session's jobs' budget. With <paramref name="past"/>, a job
    /// that nothing makes smaller any more, in its turn.
    /// </summary>
    internal JobMemory(VortexDataset dataset, bool past = false)
    {
        _dataset = dataset;
        Past = past;
        _owner = new WorkOwner(QueryMemoryBudget.JobsOf(dataset.Session).Begin(dataset.Session));
        _merge = Work.OpenRoom();
        Writer = new WriterMemory(Work) { GiveBackAhead = () => GiveBackAhead is { } giveBack ? giveBack() : ValueTask.CompletedTask };
    }

    /// <summary>The job's work.</summary>
    internal Work Work => _owner.Work;

    /// <summary>Whether the job takes what it cannot go on without whether there is room or not.</summary>
    internal bool Past { get; }

    /// <summary>What its merge's keys, its windows and its first pass's counts are counted in.</summary>
    internal MemoryAccount MergeAccount => _merge.Owing;

    /// <summary>What its objects' writers and their sinks take theirs as a part of (<see cref="WriterMemory.Part"/>).</summary>
    internal WriterMemory Writer { get; }

    /// <summary>Whether there is room for <paramref name="bytes"/> more, for work that can wait: a window decoded ahead, a slice merged ahead.</summary>
    internal bool HasRoomFor(long bytes) => _merge.HasRoomFor(bytes);

    /// <summary>Whether anyone waits for memory the job may give back.</summary>
    internal bool IsShort => _merge.IsShort;

    /// <summary>
    /// What the job's inputs give back of what they started ahead, for a writer that lacks room once it let all it had in the
    /// air land: the slices merged ahead and the batches decoded ahead. Set by the merge under way, on whose flow the writer
    /// asks; null while none runs.
    /// </summary>
    internal Func<ValueTask>? GiveBackAhead { get; set; }

    /// <summary>
    /// What the job's flow gives back of what it started ahead at a level, set by the merge under way: its writers' part,
    /// then the merge's own (<see cref="IMergedRuns.GiveBackAsync"/>); false for a level that gives nothing back. Null
    /// while no merge runs.
    /// </summary>
    internal Func<int, ValueTask<bool>>? GiveBack { get; set; }

    /// <summary>
    /// Has the job give back what it started ahead at <paramref name="level"/>, from 0: what an input that lacks room asks,
    /// level after level, until it has it. On the flow that drives the job.
    /// </summary>
    /// <returns>False once no such level is left: the job holds what it needs to go on and nothing else.</returns>
    internal ValueTask<bool> MakeRoomAsync(int level) =>
        GiveBack is { } giveBack ? giveBack(level) : new ValueTask<bool>(false);

    // The inputs the job's merges opened, each with what its scan tells of it, and the rows of its batches.
    private readonly List<(ObjectEntry Entry, Scanning.BatchHandover Handover, int BatchRows)> _opened = [];

    /// <summary>Notes a scan of the job's input <paramref name="entry"/>, in batches of <paramref name="batchRows"/> rows, which <paramref name="handover"/> hands over.</summary>
    internal void Opened(ObjectEntry entry, Scanning.BatchHandover handover, int batchRows)
    {
        lock (_opened)
        {
            _opened.Add((entry, handover, batchRows));
        }
    }

    /// <summary>
    /// The inputs whose scan needed more than there would ever be room for beside the others: each with what it needed in
    /// all, and the rows of its batches.
    /// </summary>
    internal List<(ObjectEntry Entry, long Needed, int BatchRows)> LackedRoom()
    {
        List<(ObjectEntry, long, int)> lacked = [];
        lock (_opened)
        {
            foreach ((ObjectEntry entry, Scanning.BatchHandover handover, int rows) in _opened)
            {
                if (handover.Needed > 0)
                {
                    lacked.Add((entry, handover.Needed, rows));
                }
            }
        }

        return lacked;
    }

    /// <summary>The inputs its first pass counted from their path directories alone, reading none of their rows.</summary>
    internal int InputsToldByDirectories => Volatile.Read(ref _toldByDirectories);

    private int _toldByDirectories;

    /// <summary>Notes an input its first pass counted from its directories alone, from the lane that counted it.</summary>
    internal void ToldByDirectories() => Interlocked.Increment(ref _toldByDirectories);

    /// <summary>The inputs its first pass counted in parts of their rows, side by side, and the parts.</summary>
    internal (int Inputs, int Parts) CensusParts { get; set; }

    /// <summary>How far the slices of the job's merge came, for its activity; null for a merge in one piece.</summary>
    internal Func<string>? Slices { get; set; }

    /// <summary>The most bytes its blocks held at once.</summary>
    internal long Peak => Work.Peak;

    /// <summary>The bytes of its inputs it copied to the scratch; none for a job that reads them from the store.</summary>
    internal long CopiedBytes => _copies?.CopiedBytes ?? 0;

    /// <summary>
    /// Reads the inputs of <paramref name="job"/> through the local scratch when they are large enough
    /// (<see cref="JobInputs.FromBytes"/>), each copied once as the first pass asks for it; but those it reads a part of,
    /// <paramref name="partly"/>, from the store, a range of their rows each time.
    /// </summary>
    internal void ReadThroughScratch(CompactionJob job, IReadOnlySet<string>? partly = null)
    {
        long whole = 0;
        foreach (CompactionInput input in job.Inputs)
        {
            whole += partly is not null && partly.Contains(input.Entry.Key) ? 0 : input.Entry.Bytes;
        }

        _partly = partly;
        _copies ??= JobInputs.For(_dataset, job, whole);
    }

    // The inputs the job reads a part of, from the store rather than from a copy; null for none.
    private IReadOnlySet<string>? _partly;

    /// <summary>
    /// A lease of the job's input <paramref name="entry"/>: from its copy in the scratch, or from the store, where one the job reads
    /// every row of and that goes little past its tail is opened whole.
    /// </summary>
    internal ValueTask<ObjectLease> RentAsync(ObjectEntry entry, CancellationToken cancellationToken) =>
        _copies is { } copies && _partly?.Contains(entry.Key) != true
            ? copies.RentAsync(entry, cancellationToken)
            : _dataset.RentAsync(entry, cancellationToken, rows: _partly?.Contains(entry.Key) != true);

    /// <summary>Closes the copies and removes them, and gives back all the job's blocks still hold.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_copies is { } copies)
        {
            _copies = null;
            await copies.DisposeAsync().ConfigureAwait(false);
        }

        GiveBack = null;
        GiveBackAhead = null;
        Writer.Dispose();
        _merge.Dispose();
        _owner.Dispose();
    }
}
