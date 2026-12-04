// A store that holds reads and heads in rounds: what a test of round trips counts by, rather than by a latency, which a busy
// machine moves.
using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;

namespace Vorticity.Tests.Dataset;

/// <summary>
/// A store that holds each read and head, while <see cref="Holding"/>, until the test lets the round go (<see cref="Rounds{TKind}"/>):
/// requests sent without waiting for one another are held together however late a busy thread sends the last, and a request
/// sent once an answer is in waits for the next round.
/// </summary>
internal sealed class RoundStore(IObjectStore inner) : ForwardingStore(inner)
{
    /// <summary>How long a round waits for its requests.</summary>
    internal static readonly TimeSpan Patience = Rounds.Patience;

    private readonly Rounds<ObjectOperation> _rounds = new Rounds<ObjectOperation>();

    /// <summary>Whether reads and heads are held; set it with nothing in flight.</summary>
    internal bool Holding
    {
        get => _rounds.Holding;
        set => _rounds.Holding = value;
    }

    /// <summary>Waits until <paramref name="count"/> requests are held, lets the round go, and returns their kinds, in the enumeration's order.</summary>
    internal Task<ObjectOperation[]> ReleaseAsync(int count, CancellationToken cancellationToken) => _rounds.ReleaseAsync(count, cancellationToken);

    /// <summary>
    /// Runs <paramref name="work"/> holding its requests in rounds of <paramref name="sizes"/>, one after another: fails when a
    /// round lacks a request, or when one more comes once they are all let go.
    /// </summary>
    internal Task<T> RoundsAsync<T>(Func<Task<T>> work, int[] sizes, CancellationToken cancellationToken) =>
        _rounds.RoundsAsync(work, sizes, cancellationToken);

    public override async ValueTask<ObjectRead> ReadAsync(
        string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
    {
        await _rounds.HoldAsync(ObjectOperation.Read, cancellationToken);
        return await Inner.ReadAsync(key, offset, destination, ifToken, cancellationToken);
    }

    public override async ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken)
    {
        await _rounds.HoldAsync(ObjectOperation.Read, cancellationToken);
        return await Inner.ReadTailAsync(key, destination, cancellationToken);
    }

    public override async ValueTask<ObjectHead?> HeadAsync(string key, CancellationToken cancellationToken)
    {
        await _rounds.HoldAsync(ObjectOperation.Head, cancellationToken);
        return await Inner.HeadAsync(key, cancellationToken);
    }

    public override ValueTask DisposeAsync()
    {
        _rounds.Dispose();
        return ValueTask.CompletedTask;
    }
}
