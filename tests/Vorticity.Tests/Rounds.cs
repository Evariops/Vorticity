// Requests held in rounds: what a test of round trips counts by, rather than by a latency, which a busy machine moves.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests;

/// <summary>What every <see cref="Rounds{TKind}"/> shares.</summary>
internal static class Rounds
{
    /// <summary>How long a round waits for its requests, which only a caller that waits for an answer before it sends the next reaches.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Holds each request a double hands it, while <see cref="Holding"/>, until the test lets the round go: requests sent without
/// waiting for one another are held together however late a busy thread sends the last, and a request sent once an answer is
/// in waits for the next round. A round's structure is then exact, where a latency makes it a race.
/// </summary>
/// <typeparam name="TKind">What a held request is, as a round reports it.</typeparam>
internal sealed class Rounds<TKind> : IDisposable
{
    private readonly Lock _gate = new Lock();
    private readonly SemaphoreSlim _arrived = new SemaphoreSlim(0);
    private readonly List<TKind> _held = [];
    private TaskCompletionSource _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Whether requests are held; set it with nothing in flight.</summary>
    internal bool Holding { get; set; }

    /// <summary>Waits until <paramref name="count"/> requests are held, lets the round go, and returns their kinds, in order.</summary>
    internal async Task<TKind[]> ReleaseAsync(int count, CancellationToken cancellationToken)
    {
        for (int i = 0; i < count; i++)
        {
            if (!await _arrived.WaitAsync(Rounds.Patience, cancellationToken))
            {
                Assert.Fail($"{i} of the round's {count} requests went out before an answer came back.");
            }
        }

        return Release();
    }

    /// <summary>
    /// Runs <paramref name="work"/> holding its requests in rounds of <paramref name="sizes"/>, one after another: fails when a
    /// round lacks a request, or when one more comes once they are all let go.
    /// </summary>
    internal async Task<T> RoundsAsync<T>(Func<Task<T>> work, int[] sizes, CancellationToken cancellationToken)
    {
        Holding = true;
        try
        {
            Task<T> running = work();
            foreach (int size in sizes)
            {
                await ReleaseAsync(size, cancellationToken);
            }

            if (await ArrivesBeforeAsync(running, cancellationToken))
            {
                Release();
                Assert.Fail($"A request went out past the {sizes.Length} rounds of {string.Join(", ", sizes)}.");
            }

            return await running;
        }
        finally
        {
            // What a round that failed still holds goes on, or whoever closes what it reads would wait for it for ever.
            Holding = false;
            Release();
        }
    }

    /// <summary>Holds a request of <paramref name="kind"/> until its round goes, while <see cref="Holding"/>.</summary>
    internal Task HoldAsync(TKind kind, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (!Holding)
            {
                return Task.CompletedTask;
            }

            _held.Add(kind);
            _arrived.Release();
            return _release.Task.WaitAsync(cancellationToken);
        }
    }

    public void Dispose() => _arrived.Dispose();

    /// <summary>Whether a request is held before <paramref name="running"/> ends, the wait for it given up when it does not come.</summary>
    private async Task<bool> ArrivesBeforeAsync(Task running, CancellationToken cancellationToken)
    {
        using CancellationTokenSource waiting = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<bool> arrived = _arrived.WaitAsync(Rounds.Patience, waiting.Token);
        if (await Task.WhenAny(arrived, running) == arrived)
        {
            return await arrived;
        }

        await waiting.CancelAsync();
        await ((Task)arrived).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        cancellationToken.ThrowIfCancellationRequested();
        return arrived.IsCompletedSuccessfully && await arrived;
    }

    private TKind[] Release()
    {
        lock (_gate)
        {
            TKind[] round = [.. _held.Order()];
            _held.Clear();
            TaskCompletionSource release = _release;
            _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            release.SetResult();
            return round;
        }
    }
}
