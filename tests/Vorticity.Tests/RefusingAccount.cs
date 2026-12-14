using System.Threading;
using Vorticity.Buffers;

namespace Vorticity.Tests;

/// <summary>
/// An account that counts what its blocks hold, as <see cref="TestAccount"/> does, and refuses one take: the
/// <c>refuseAt</c>-th, counted from 1. A test walks that rank over every take of a path to see each refusal leave the
/// account at zero once the path gave back what it held: a block given back twice drives it below.
/// </summary>
internal sealed class RefusingAccount(int refuseAt) : MemoryAccount
{
    private int _takes;
    private long _held;
    private long _peak;

    /// <summary>The bytes its blocks hold now.</summary>
    internal long Held => Interlocked.Read(ref _held);

    /// <summary>The most bytes its blocks held at once.</summary>
    internal long Peak => Interlocked.Read(ref _peak);

    /// <summary>Whether the take it refuses came.</summary>
    internal bool HasRefused => Volatile.Read(ref _takes) >= refuseAt;

    internal override bool TryTake(long bytes)
    {
        if (Interlocked.Increment(ref _takes) == refuseAt)
        {
            return false;
        }

        long held = Interlocked.Add(ref _held, bytes);
        long peak = Interlocked.Read(ref _peak);
        while (held > peak)
        {
            long seen = Interlocked.CompareExchange(ref _peak, held, peak);
            if (seen == peak)
            {
                break;
            }

            peak = seen;
        }

        return true;
    }

    internal override void Give(long bytes) => Interlocked.Add(ref _held, -bytes);

    internal override VortexMemoryException Refused(long bytes) => new VortexMemoryException($"This test's account refuses its take number {refuseAt}, of {bytes} bytes.");
}
