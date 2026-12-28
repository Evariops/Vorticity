// A source whose reads are round trips, over a file of this machine: what a test of what a reader waits for reads through.
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.IO;
using Vorticity.Serialization.Schemas;

namespace Vorticity.Tests;

/// <summary>A source that copies nothing and is read as one over a network: each of its reads a round trip, of as many segments.</summary>
internal sealed class RoundTrips(ISegmentReader inner, Rounds<int>? rounds) : ISegmentReader
{
    public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => inner.GetLengthAsync(cancellationToken);

    public async ValueTask<SegmentOwner> ReadAsync(SegmentSpec spec, CancellationToken cancellationToken)
    {
        await HeldAsync(1, cancellationToken);
        return await inner.ReadAsync(spec, cancellationToken);
    }

    public async ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
    {
        await HeldAsync(requests.Count, cancellationToken);
        await inner.ReadManyAsync(requests, cancellationToken);
    }

    public async ValueTask<SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken)
    {
        await HeldAsync(1, cancellationToken);
        return await inner.ReadRangeAsync(offset, length, alignment, cancellationToken);
    }

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    private Task HeldAsync(int segments, CancellationToken cancellationToken) =>
        rounds?.HoldAsync(segments, cancellationToken) ?? Task.CompletedTask;
}
