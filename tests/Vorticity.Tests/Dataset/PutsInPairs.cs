// A store that tells works that put their objects side by side from works that wait for each: the first never answers the second's
// first put.
using System;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;

namespace Vorticity.Tests.Dataset;

/// <summary>
/// A store that holds the first put of an object under <paramref name="prefix"/>, a data object, while <see cref="Holding"/>,
/// until another is asked, and fails after ten seconds when none is; that refuses the put of the one numbered
/// <see cref="Fails"/>; and that holds the next commit until told.
/// </summary>
internal sealed class PutsInPairs(IObjectStore inner, string prefix = "data/") : ForwardingStore(inner)
{
    private readonly TaskCompletionSource _second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _commit;
    private int _held;
    private int _puts;
    private int _inFlight;

    /// <summary>The puts of those objects the store has not answered.</summary>
    internal int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>Whether the first put is held until a second is asked.</summary>
    internal bool Holding { get; set; }

    /// <summary>The put refused, by its number from one; 0 for none.</summary>
    internal int Fails { get; set; }

    /// <summary>Holds every commit from now on until the source returned is set.</summary>
    internal TaskCompletionSource HoldCommits() => _commit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public override async ValueTask<PutOutcome> PutAsync(string key, PipeReader content, long length, PutCondition condition, CancellationToken cancellationToken)
    {
        if (!key.StartsWith(prefix, StringComparison.Ordinal))
        {
            if (_commit is { } held)
            {
                await held.Task.WaitAsync(cancellationToken);
            }

            return await Inner.PutAsync(key, content, length, condition, cancellationToken);
        }

        Interlocked.Increment(ref _inFlight);
        try
        {
            if (Fails > 0 && Interlocked.Increment(ref _puts) == Fails)
            {
                TimeoutException refused = new TimeoutException("The store takes no more.");
                await content.CompleteAsync(refused);
                throw refused;
            }

            if (Holding && Interlocked.Increment(ref _held) == 1)
            {
                await _second.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            else if (Holding)
            {
                _second.TrySetResult();
            }

            return await Inner.PutAsync(key, content, length, condition, cancellationToken);
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}
