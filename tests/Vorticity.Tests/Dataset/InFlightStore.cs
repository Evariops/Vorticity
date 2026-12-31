// A store whose reads of data objects answer late and are counted as they overlap: what a test of reads ahead puts around
// the in-memory store, which answers at once, to see that reads went side by side rather than in turn.
using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.IO;

namespace Vorticity.Tests.Dataset;

/// <summary>A store whose reads of data objects each take a few milliseconds, and which counts how many are in flight at once.</summary>
/// <param name="inner">The store that does the work; this one never disposes it.</param>
internal sealed class InFlightStore(IObjectStore inner, int milliseconds = 5) : ForwardingStore(inner)
{
    private int _inFlight;
    private int _most;
    private long _reads;

    /// <summary>The reads of data objects in flight now.</summary>
    internal int InFlight => Volatile.Read(ref _inFlight);

    /// <summary>The most reads of data objects that were in flight at once.</summary>
    internal int MostInFlight => Volatile.Read(ref _most);

    /// <summary>The reads of data objects so far.</summary>
    internal long DataReads => Interlocked.Read(ref _reads);

    public override async ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
    {
        if (!key.StartsWith("data/", StringComparison.Ordinal))
        {
            return await Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
        }

        return await HeldAsync(() => Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken));
    }

    public override async ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (!key.StartsWith("data/", StringComparison.Ordinal))
        {
            return await Inner.ReadTailAsync(key, destination, cancellationToken);
        }

        return await HeldAsync(() => Inner.ReadTailAsync(key, destination, cancellationToken));
    }

    private async ValueTask<ObjectRead> HeldAsync(Func<ValueTask<ObjectRead>> read)
    {
        Interlocked.Increment(ref _reads);
        int now = Interlocked.Increment(ref _inFlight);
        for (int most = Volatile.Read(ref _most); now > most; most = Volatile.Read(ref _most))
        {
            if (Interlocked.CompareExchange(ref _most, now, most) == most)
            {
                break;
            }
        }

        try
        {
            await Task.Delay(milliseconds);
            return await read();
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }
}
