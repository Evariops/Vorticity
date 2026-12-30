using System;
using System.Threading;
using Vorticity.Execution;

namespace Vorticity.Buffers;

/// <summary>
/// Refusals of counted memory drawn at random, for tests: armed over a flow of work, a take of a query's budget is refused
/// one time in <c>oneIn</c>, as a budget with no room would refuse it, so that every path a refusal takes is walked, not
/// only those a budget set just short of a peak reaches. Unarmed, as in production, a take reads one static field.
/// </summary>
/// <remarks>
/// The refusals reach the work the arming flow starts, which inherits its execution context: tests beside it in the
/// process are not refused. Each take draws from the count of takes before it, so a flow run on one lane is refused at
/// the same takes from one run to the next.
/// </remarks>
internal sealed class InjectedRefusals : IDisposable
{
    private static readonly AsyncLocal<InjectedRefusals?> s_current = new AsyncLocal<InjectedRefusals?>();

    /// <summary>How many arming flows are open: none, and a take asks no further.</summary>
    private static int s_armed;

    private readonly int _oneIn;
    private readonly ulong _seed;
    private readonly bool _past;
    private readonly bool _heap;
    private readonly InjectedRefusals? _outer;
    private long _asked;
    private long _refused;
    private int _heapFailed;
    private bool _disposed;

    private InjectedRefusals(int oneIn, int seed, bool past, bool heap)
    {
        _oneIn = oneIn;
        _past = past;
        _heap = heap;
        _seed = (ulong)seed;
        _outer = s_current.Value;
    }

    /// <summary>The takes asked while armed.</summary>
    internal long Asked => Atomic.Read(ref _asked);

    /// <summary>The times the heap ran out (<see cref="FailHeap"/>).</summary>
    internal int HeapFailed => Volatile.Read(ref _heapFailed);

    /// <summary>The takes refused.</summary>
    internal long Refused => Atomic.Read(ref _refused);

    /// <summary>
    /// Refuses one take in <paramref name="oneIn"/> of the work this flow runs, until disposed: the draws follow
    /// <paramref name="seed"/>. With <paramref name="past"/>, the takes past a budget's ceiling are refused as often too, as in a
    /// process that has no room left of its own (<see cref="RefusePast"/>). With <paramref name="heap"/>, the heap itself runs
    /// out as often where work that starts again makes objects of its own (<see cref="FailHeap"/>).
    /// </summary>
    internal static InjectedRefusals Arm(int oneIn, int seed, bool past = false, bool heap = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(oneIn, 1);
        InjectedRefusals armed = new InjectedRefusals(oneIn, seed, past, heap);
        s_current.Value = armed;
        Interlocked.Increment(ref s_armed);
        return armed;
    }

    /// <summary>
    /// Whether this take is refused: never, unless the flow it runs in is armed and its draw falls. Work the flow started
    /// keeps its context once the flow disarmed, a timer's, a cached task's: disposed, the arming refuses it nothing.
    /// </summary>
    internal static bool Refuse() =>
        Volatile.Read(ref s_armed) > 0 && s_current.Value is { } armed && !Volatile.Read(ref armed._disposed) && armed.Draw();

    /// <summary>Whether this take past a budget's ceiling is refused, as <see cref="Refuse"/> says of those within it.</summary>
    internal static bool RefusePast() =>
        Volatile.Read(ref s_armed) > 0 && s_current.Value is { _past: true } armed && !Volatile.Read(ref armed._disposed) && armed.Draw();

    /// <summary>Throws as a heap with no room does, when this flow is armed for it and its draw falls.</summary>
    internal static void FailHeap()
    {
        if (Volatile.Read(ref s_armed) > 0 && s_current.Value is { _heap: true } armed && !Volatile.Read(ref armed._disposed) && armed.Draw())
        {
            Interlocked.Increment(ref armed._heapFailed);

            // Longer than any array may be: the runtime throws the very exception of a heap with no room.
            GC.KeepAlive(new byte[int.MaxValue]);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        s_current.Value = _outer;
        Interlocked.Decrement(ref s_armed);
    }

    private bool Draw()
    {
        ulong asked = (ulong)Atomic.Increment(ref _asked);

        // A mix of the seed and the take's number (splitmix64): the same takes refused for the same seed.
        ulong mixed = (_seed * 0x9E3779B97F4A7C15UL) + (asked * 0xBF58476D1CE4E5B9UL);
        mixed = (mixed ^ (mixed >> 30)) * 0xBF58476D1CE4E5B9UL;
        mixed = (mixed ^ (mixed >> 27)) * 0x94D049BB133111EBUL;
        mixed ^= mixed >> 31;
        if (mixed % (ulong)_oneIn != 0)
        {
            return false;
        }

        Atomic.Increment(ref _refused);
        return true;
    }
}
