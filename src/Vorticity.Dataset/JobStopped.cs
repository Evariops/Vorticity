using System;
using System.Globalization;

namespace Vorticity.Dataset;

/// <summary>
/// A compaction job whose merge ended short of room with nothing the job may commit: it had taken no row yet, or part of an
/// object it takes whole or not at all. Its objects are gone and its blocks given back; the handle that ran it kept what
/// each of its inputs held open as its file said it (<see cref="DatasetCompactor"/>), and the caller plans again, which
/// counts them at that, rather than run the same job twice.
/// </summary>
/// <remarks>
/// A merge short of room that took rows it may commit commits them, a piece of itself, and ends as any job does: this is what
/// is left of a job given up, for the kinds of job that cannot commit part way. It is no failure, and nothing throws it.
/// </remarks>
/// <param name="Job">The job that ended.</param>
/// <param name="Held">The most its blocks held.</param>
/// <param name="Budget">The jobs' budget it ran under.</param>
/// <param name="Refusal">The refusal it ended on: a reservation not granted, or a block no reservation covers.</param>
internal sealed record JobStopped(CompactionJob Job, long Held, long Budget, Exception Refusal)
{
    /// <summary>The reservation that was not granted, and what its inputs and its writer held then, for the job's activity.</summary>
    internal string? Reason { get; init; }

    /// <summary>
    /// Whether the handle kept, of an input of the job, that it holds more open than it was counted at
    /// (<see cref="VortexDataset.LearnOpenBytes"/>): the next plan then counts it so, and takes fewer inputs open at once.
    /// </summary>
    internal bool Learned { get; init; }

    /// <summary>Whether it ran past its budget in its turn already: what ended it is no want of room under it.</summary>
    internal bool Past { get; init; }

    /// <summary>What the job came to, said once.</summary>
    internal string Summary => string.Create(
        CultureInfo.InvariantCulture,
        $"A compaction of {Job.Inputs.Count} objects and {Job.Rows:N0} rows ended short of room before it could commit a row, its blocks holding {Held:N0} bytes at most under a jobs' budget of {Budget:N0}.");
}

/// <summary>What one compaction job came to: its result once it committed or abandoned, or how it ended short of room.</summary>
/// <param name="Compacted">The job's result; null when it stopped.</param>
/// <param name="Stopped">How it ended short of room with nothing it may commit; null when it ran to its end.</param>
internal readonly record struct JobRun(CompactionResult? Compacted, JobStopped? Stopped);
