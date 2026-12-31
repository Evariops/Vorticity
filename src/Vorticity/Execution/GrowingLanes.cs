using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Paging;

namespace Vorticity.Execution;

/// <summary>
/// The flows of a piece of work that shares its pieces among as many lanes as it may use: it begins on those of the session's
/// that are free then, and takes one more as another work gives it back, until its pieces are all taken.
/// </summary>
/// <remarks>
/// A flow of the work looks for a free lane between two of its pieces, or of its batches (<see cref="Grow"/>): two reads while
/// there is none. As many as were free when it began were all it had to its end: sixteen group bys that began together ran on
/// a lane each, and the last three still did for five seconds, on a machine whose thirteen other cores had nothing to do.
/// </remarks>
/// <param name="lanes">The session's lanes.</param>
/// <param name="most">The flows at once at most, the caller's included when it runs one (<see cref="BeginAsync"/>).</param>
/// <param name="worker">A flow's work, given its number: the caller's is 0.</param>
/// <param name="grows">Whether the work has a piece left for one more flow.</param>
/// <param name="memory">The work whose memory each flow takes a part of, which is to have one for one more; null for flows that take little.</param>
internal sealed class GrowingLanes(LaneBudget lanes, int most, Func<int, Task> worker, Func<bool> grows, Work? memory = null) : IDisposable
{
    private readonly Lock _gate = new Lock();
    private readonly Task[] _flows = new Task[most];
    private long[] _entered = [];
    private int _count;
    private bool _ended;

    /// <summary>The flows started, the caller's included.</summary>
    internal int Count => Volatile.Read(ref _count);

    /// <summary>Starts a flow on each lane free now, none on the caller's, which may start more later.</summary>
    internal void Begin()
    {
        lock (_gate)
        {
            while (_count < most && lanes.TryEnter(out long entered))
            {
                Add(entered);
            }
        }
    }

    /// <summary>
    /// Takes the lanes free now, beside the caller's, for the flows <see cref="BeginAsync"/> starts, and says how many flows
    /// that makes, the caller's among them: for work that is to know before any begins.
    /// </summary>
    internal int Enter()
    {
        _entered = Lanes.Take(lanes, most - 1);
        return _entered.Length + 1;
    }

    /// <summary>Starts the caller's flow, and one beside it on each lane taken (<see cref="Enter"/>): the caller's, to await.</summary>
    internal Task BeginAsync()
    {
        lock (_gate)
        {
            // Counted before any begins: each may start one more as it goes.
            Volatile.Write(ref _count, 1);
            long[] entered = _entered;
            _entered = [];
            foreach (long lane in entered)
            {
                Add(lane);
            }
        }

        return _flows[0] = worker(0);
    }

    /// <summary>
    /// Starts one more flow where a lane is free that no other work waits for, and the work has a piece left for it: one at a
    /// time, so that the works that go on share the lanes that come free.
    /// </summary>
    internal void Grow()
    {
        int count = Volatile.Read(ref _count);
        if (count >= most || !lanes.HasFree || !grows() || memory?.HasRoomForOneMore(count) == false)
        {
            return;
        }

        lock (_gate)
        {
            if (!_ended && _count < most && lanes.TryEnter(out long entered))
            {
                Add(entered);
            }
        }
    }

    /// <summary>Ends once every flow has, those started meanwhile too, and none starts after; throws the first failure among them.</summary>
    internal async Task EndedAsync()
    {
        while (true)
        {
            int count;
            Task ended;
            lock (_gate)
            {
                count = _count;
                ended = Task.WhenAll(_flows.AsSpan(0, count));
            }

            await ended.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            lock (_gate)
            {
                _ended = count == _count;
            }

            if (_ended)
            {
                await ended.ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>The lanes taken for flows that never began go back.</summary>
    public void Dispose()
    {
        foreach (long lane in _entered)
        {
            lanes.Exit(lane);
        }

        _entered = [];
    }

    /// <summary>Under the gate: one more flow, on the lane taken at <paramref name="entered"/>, counted before it begins.</summary>
    private void Add(long entered)
    {
        int number = _count;
        Volatile.Write(ref _count, number + 1);
        _flows[number] = Lanes.RunOnAsync(lanes, entered, () => new ValueTask(worker(number)));
    }
}
