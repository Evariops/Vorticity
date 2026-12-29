using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Vorticity.Layouts;

namespace Vorticity.Dataset;

internal static partial class DatasetCompactor
{
    /// <summary>
    /// The jobs run side by side at most: each waits for the store in turn at its inputs' opens, their reads, its puts and
    /// its commit, and computes on a lane of the session's it gives back meanwhile.
    /// </summary>
    internal const int JobsTogether = 16;

    /// <summary>
    /// Runs <paramref name="jobs"/>, which share no input, side by side: as many as the jobs' budget holds at the most each
    /// is counted to hold (<see cref="MostBytes"/>), <see cref="JobsTogether"/> at most, started in their order, a job
    /// counted past what the others leave alone. Those that end while another commits commit together (<see cref="JobCommits"/>).
    /// </summary>
    /// <param name="dataset">The dataset.</param>
    /// <param name="jobs">The jobs.</param>
    /// <param name="runs">
    /// Receives what each job came to, at its place; nothing for a job that failed, or was not started, one before it having
    /// ended short of room or failed: those started run to their end and commit.
    /// </param>
    /// <param name="cancellationToken">Cancels the jobs.</param>
    /// <param name="past">Whether the jobs go past their budget in their turn, one after the other (<see cref="VortexDataset.StoppedShort"/>).</param>
    /// <remarks>
    /// Run one after the other, each job paid its own round trips, some eight: a consolidation of 24 partitions of a few
    /// thousand rows waited 170 times for a store 20 ms away, four seconds, for a tenth of a second of work.
    /// </remarks>
    /// <exception cref="Exception">The failure of the first job in their order that failed, once every job started has ended.</exception>
    internal static async ValueTask RunTogetherAsync(
        VortexDataset dataset, IReadOnlyList<CompactionJob> jobs, JobRun?[] runs, CancellationToken cancellationToken, bool past = false)
    {
        if (jobs.Count <= 1)
        {
            if (jobs.Count == 1)
            {
                runs[0] = await RunAsync(dataset, jobs[0], null, past, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        JobCommits commits = new JobCommits(dataset, cancellationToken);
        int most = past ? 1 : Math.Min(JobsTogether, dataset.Session.Options.MaxConcurrentReads);
        long budget = JobBudget(dataset);
        Task?[] started = new Task?[jobs.Count];
        List<(int Job, long Bytes)> running = [];
        long held = 0;
        bool going = true;
        for (int next = 0; next < jobs.Count; next++)
        {
            long bytes = MostBytes(dataset, jobs[next]);
            LetGo();
            while (going && running.Count > 0 && (running.Count >= most || held > budget - bytes))
            {
                await Task.WhenAny(running.ConvertAll(run => started[run.Job]!)).ConfigureAwait(false);
                LetGo();
            }

            if (!going || cancellationToken.IsCancellationRequested)
            {
                break;
            }

            int job = next;
            started[job] = Waits.StartAsync(async () => runs[job] = await RunAsync(dataset, jobs[job], commits, past, cancellationToken).ConfigureAwait(false));
            running.Add((next, bytes));
            held += bytes;
        }

        // Every job started ends before any failure is thrown: one left running would commit behind its caller's back.
        foreach ((int job, _) in running)
        {
            await started[job]!.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        LetGo();
        if (going && started[^1] is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        foreach (Task? run in started)
        {
            if (run is not null)
            {
                await run.ConfigureAwait(false);
            }
        }

        // Lets go of the jobs that ended, and starts no other once one of them failed or ended short of room.
        void LetGo()
        {
            for (int i = running.Count - 1; i >= 0; i--)
            {
                if (started[running[i].Job]!.IsCompleted)
                {
                    going &= runs[running[i].Job] is { Stopped: null };
                    held -= running[i].Bytes;
                    running.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// The first of <paramref name="jobs"/> and those after it the jobs' budget holds beside it, counted at the most each
    /// holds: what a loop runs before it plans again. The first alone when it may take the whole budget, so that what a
    /// writer appended while it ran is planned next.
    /// </summary>
    internal static IReadOnlyList<CompactionJob> HeldTogether(VortexDataset dataset, IReadOnlyList<CompactionJob> jobs)
    {
        List<CompactionJob> together = [];
        long left = JobBudget(dataset);
        foreach (CompactionJob job in jobs)
        {
            left -= MostBytes(dataset, job);
            if (together.Count == JobsTogether || (together.Count > 0 && left < 0))
            {
                break;
            }

            together.Add(job);
        }

        return together;
    }

    /// <summary>
    /// The most <paramref name="job"/> holds, within the jobs' budget: every input it reads open at once, in batches as long
    /// as a job reads them, and its writer (<see cref="WriterCost"/>). The whole budget for a merge cut in slices, which
    /// merges as many ahead as the budget holds and fills the session's lanes alone.
    /// </summary>
    private static long MostBytes(VortexDataset dataset, CompactionJob job)
    {
        DatasetSchema schema = dataset.Snapshot.Schema;
        long budget = JobBudget(dataset);
        if (Merges(schema, job) && KeyRanges.SlicesOf(dataset, job) >= 2)
        {
            return budget;
        }

        long bytes = WriterCost(dataset, schema, job, null);
        foreach (CompactionInput input in job.Inputs)
        {
            bytes += Window(dataset, schema, input.Entry, FlatLayoutReader.WindowRows);
            if (bytes >= budget)
            {
                return budget;
            }
        }

        return bytes;
    }
}

/// <summary>
/// The commits of jobs run side by side (<see cref="DatasetCompactor.RunTogetherAsync"/>): one at a time, each of every
/// replacement that came while the one before it was made. Made at once they would race for the same version, each loser
/// reading the winner's and working its own out again; made one by one, each would wait for the store in turn, and write the
/// pages the next rewrites.
/// </summary>
internal sealed class JobCommits(VortexDataset dataset, CancellationToken cancellationToken)
{
    private readonly Lock _gate = new Lock();
    private List<Waiting> _waiting = [];
    private bool _committing;

    /// <summary>The replacement of a job that waits for its commit, how long the job rebases for, and its commit once made.</summary>
    private sealed record Waiting(DatasetOperation.ReplaceObjects Replacement, TimeSpan Patience)
    {
        internal LaneSignal<CommitResult> Made { get; } = new LaneSignal<CommitResult>();
    }

    /// <summary>
    /// Commits <paramref name="replacement"/>, alone or with those of other jobs: the version that holds it, and its own outcome.
    /// </summary>
    internal async ValueTask<CommitResult> CommitAsync(DatasetOperation.ReplaceObjects replacement, TimeSpan patience)
    {
        Waiting waiting = new Waiting(replacement, patience);
        bool commits;
        lock (_gate)
        {
            _waiting.Add(waiting);
            commits = !_committing;
            _committing = true;
        }

        // The job that found no commit being made makes them until none waits: its own first, and those that came meanwhile.
        while (commits)
        {
            List<Waiting> taken;
            lock (_gate)
            {
                taken = _waiting;
                if (taken.Count == 0)
                {
                    _committing = false;
                    break;
                }

                _waiting = [];
            }

            await MakeAsync(taken).ConfigureAwait(false);
        }

        return await waiting.Made.ResultAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Commits <paramref name="taken"/> as one version. One a guard refuses, its objects too old or sealed under a key
    /// replaced, refuses the commit before anything is put: each is then committed alone, and the one refused fails its job
    /// and no other. Any other failure is every job's.
    /// </summary>
    private async ValueTask MakeAsync(List<Waiting> taken)
    {
        try
        {
            DatasetOperation[] replacements = new DatasetOperation[taken.Count];
            TimeSpan patience = TimeSpan.Zero;
            for (int i = 0; i < taken.Count; i++)
            {
                replacements[i] = taken[i].Replacement;
                patience = taken[i].Patience > patience ? taken[i].Patience : patience;
            }

            CommitResult made = await dataset.CommitJobAsync(replacements, patience, cancellationToken).ConfigureAwait(false);
            for (int i = 0; i < taken.Count; i++)
            {
                taken[i].Made.Set(made with { Outcomes = [made.Outcomes[i]] });
            }
        }
        catch (DatasetIntegrityException) when (taken.Count > 1)
        {
            foreach (Waiting one in taken)
            {
                await MakeAsync([one]).ConfigureAwait(false);
            }
        }
        catch (Exception failure)
        {
            foreach (Waiting one in taken)
            {
                one.Made.Fail(failure);
            }
        }
    }
}
