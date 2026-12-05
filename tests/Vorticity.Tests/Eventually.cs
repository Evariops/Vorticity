// The one wait of the tests that reads a condition again and again.
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Tests;

/// <summary>
/// Reads a condition again until it holds: for a state nothing signals, reached by work the test does not hold. A test that has
/// a signal, a task, a progress or a counter it listens to, awaits the signal instead; a test that checks something does not
/// happen waits for nothing here.
/// </summary>
internal static class Eventually
{
    /// <summary>How long a condition is given: far past what a busy machine takes, short of hanging a run.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>The longest pause between two readings: a condition met is seen within it.</summary>
    private const int MostPauseMilliseconds = 20;

    /// <summary>Whether <paramref name="condition"/> held within <see cref="Patience"/>.</summary>
    internal static Task<bool> HoldsAsync(Func<bool> condition, CancellationToken cancellationToken) =>
        HoldsAsync(() => ValueTask.FromResult(condition()), cancellationToken);

    /// <summary>Whether <paramref name="condition"/> held within <see cref="Patience"/>, read again after a pause that grows to 20 ms.</summary>
    internal static async Task<bool> HoldsAsync(Func<ValueTask<bool>> condition, CancellationToken cancellationToken)
    {
        long deadline = Environment.TickCount64 + (long)Patience.TotalMilliseconds;
        int pause = 1;
        while (!await condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                return false;
            }

            await Task.Delay(pause, cancellationToken);
            pause = Math.Min(pause * 2, MostPauseMilliseconds);
        }

        return true;
    }
}
