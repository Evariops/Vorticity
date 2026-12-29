using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Diagnostics;

namespace Vorticity.Execution;

/// <summary>
/// Work that waits on the store or the disk and computes little: started beside the session's degree, on no lane, since a
/// lane held while a request is out does nothing the degree is for. What it computes once the bytes are in, it computes
/// on whatever lane its caller holds.
/// </summary>
/// <remarks>
/// Every start of work beside its caller goes through <see cref="Lanes"/>; one that waits goes through here, so that what
/// computes and what waits are told apart by where they start. Each is a method its caller awaits, which leaves the
/// caller's thread by <see cref="Lanes.LeaveFromTask"/>, but for the upkeep of what no session owns.
/// </remarks>
internal static class Waits
{
    /// <summary>
    /// Runs <paramref name="body"/> for each of items <c>[0, count)</c>, <paramref name="fanOut"/> at once at most, each
    /// waiting on a request: the requests in flight together, as many as the store answers well at once. The first failure
    /// cancels the others and is thrown.
    /// </summary>
    /// <remarks>Completed with the body's own task when there is one item.</remarks>
    internal static ValueTask ForAsync(int count, int fanOut, Func<int, CancellationToken, ValueTask> body, CancellationToken cancellationToken)
    {
        if (count <= 0)
        {
            return default;
        }

        if (count == 1)
        {
            return body(0, cancellationToken);
        }

        int workers = Math.Clamp(fanOut, 1, count);
        return workers == 1
            ? Lanes.InTurnAsync(count, body, cancellationToken)
            : Lanes.SideBySideAsync(null, count, workers, body, cancellationToken);
    }

    /// <summary>
    /// What a read of the disk that holds its thread awaits first, to go on beside its caller on a thread of the pool and on
    /// no lane: a <c>pread</c> on macOS, whose system serves no read without waiting and ends none through a completion of
    /// its own, as the framework's asynchronous read there runs one on a thread of the pool. For a method whose frame the
    /// process keeps, as <see cref="Lanes.Leave"/> is.
    /// </summary>
    internal static Lanes.Departure LeaveForDisk() => Lanes.Leave();

    /// <summary>Starts <paramref name="work"/>, which waits on a request, beside the caller: its task.</summary>
    internal static async Task StartAsync(Func<ValueTask> work)
    {
        HeldLane.MakeCurrent(null);
        await Lanes.LeaveFromTask();
        await work().ConfigureAwait(false);
    }

    /// <summary>Starts <paramref name="work"/>, which waits on a request, beside the caller: its task.</summary>
    internal static async Task<T> StartAsync<T>(Func<ValueTask<T>> work)
    {
        HeldLane.MakeCurrent(null);
        await Lanes.LeaveFromTask();
        return await work().ConfigureAwait(false);
    }

    /// <summary>
    /// Starts <paramref name="work"/> on <paramref name="state"/> beside the caller and under no caller's context: the upkeep
    /// of what no session owns, which writes to the disk or gives memory back to the system, such as a cache's writes or the
    /// process's held memory relieved. The work handles the failures it expects itself, and says them where it must
    /// (<see cref="VortexEventSource.UpkeepFailed"/>): what escapes it ends the process
    /// (<see cref="Environment.FailFast(string, Exception)"/>), as an exception on a thread of the pool did, with the dump
    /// the host writes on a crash. Left in a task nobody reads, an out-of-memory or a broken invariant would leave no trace,
    /// and the state the work kept, such as the turn of a budget's reservations, held for good.
    /// </summary>
    /// <remarks>
    /// The one start that may go unawaited, since what starts it, a release or a cancellation, has nothing to wait in. It
    /// takes no context: it outlives the flow that started it, whose activity it must not join.
    /// </remarks>
    internal static Task UpkeepAsync<TState>(Action<TState> work, TState state, string holder)
    {
        if (ExecutionContext.IsFlowSuppressed())
        {
            return UpkeepOfAsync(work, state, holder);
        }

        using (ExecutionContext.SuppressFlow())
        {
            return UpkeepOfAsync(work, state, holder);
        }
    }

    private static async Task UpkeepOfAsync<TState>(Action<TState> work, TState state, string holder)
    {
        await Lanes.LeaveFromTask();
        try
        {
            work(state);
        }
        catch (Exception e)
        {
            Environment.FailFast("The upkeep of the " + holder + " failed, and nothing awaits it to hear of it.", e);
        }
    }
}
