using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;

namespace Vorticity.Dataset;

/// <summary>
/// Reads one flow begins ahead of their use, at most <c>most</c> at once, handed back in the order it began them: what a
/// walk that asks the next objects' indexes, or the next parts of a range, while it hands out the first, holds. Each read is
/// begun on <see cref="Token"/>, linked to the caller's; each is awaited once, here, by <see cref="NextAsync"/> or, for those
/// nobody took when the walk failed or its caller stopped, by <see cref="DisposeAsync"/>, which calls them off first and
/// counts their failures: a read begun is never left running past the walk.
/// </summary>
/// <remarks>
/// A read already done when it is begun, as one a cache answers, takes no task: the window keeps its value task as it came
/// (<see cref="Begun{T}"/>), and allocates its ring of places at the first read it keeps, a larger one as it fills. A window
/// may start narrower than its most, and is then one wider for each read taken: a walk that stops early has asked about as
/// many reads more as it used.
/// </remarks>
/// <typeparam name="TTurn">What the walk keeps beside each read: the object, the part, the unit it is for.</typeparam>
/// <typeparam name="T">What a read gives.</typeparam>
internal sealed class Ahead<TTurn, T> : IAsyncDisposable
{
    /// <summary>The places of the first ring.</summary>
    private const int FirstPlaces = 16;

    private readonly int _most;
    private readonly string _site;
    private readonly CancellationTokenSource _stop;
    private (TTurn Turn, Begun<T> Read)[]? _ring;
    private int _head;
    private int _count;
    private int _width;

    /// <summary>
    /// A window of <paramref name="most"/> reads at once, on a token linked to <paramref name="cancellationToken"/>, whose
    /// reads nobody took are counted under <paramref name="site"/>.
    /// </summary>
    internal Ahead(int most, string site, CancellationToken cancellationToken)
        : this(most, most, site, cancellationToken)
    {
    }

    /// <summary>A window of <paramref name="first"/> reads at once, one more for each read taken, up to <paramref name="most"/>.</summary>
    internal Ahead(int first, int most, string site, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(first);
        ArgumentOutOfRangeException.ThrowIfLessThan(most, first);
        _width = first;
        _most = most;
        _site = site;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    }

    /// <summary>The token each read is begun on: the caller's, and the window's stop once it is disposed.</summary>
    internal CancellationToken Token => _stop.Token;

    /// <summary>The reads begun and not taken yet.</summary>
    internal int Count => _count;

    /// <summary>Whether another read may be begun before the oldest is taken.</summary>
    internal bool HasRoom => _count < _width;

    /// <summary>Keeps <paramref name="read"/>, begun on <see cref="Token"/> for <paramref name="turn"/>, behind those begun before.</summary>
    /// <exception cref="InvalidOperationException">The window is full: the oldest read is taken first.</exception>
    internal void Begin(TTurn turn, ValueTask<T> read)
    {
        if (_count == _most)
        {
            throw new InvalidOperationException($"{_most} reads are ahead already: the oldest is taken before another is begun.");
        }

        if (_ring is null || _count == _ring.Length)
        {
            Grow();
        }

        ref (TTurn Turn, Begun<T> Read) place = ref _ring[(_head + _count) % _ring.Length];
        place.Turn = turn;
        place.Read.Keep(read);
        _count++;
    }

    /// <summary>The oldest read begun, awaited, with its turn.</summary>
    /// <exception cref="InvalidOperationException">No read is ahead.</exception>
    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    internal async ValueTask<(TTurn Turn, T Read)> NextAsync()
    {
        (TTurn turn, ValueTask<T> read) = Take();
        _width = Math.Min(_width + 1, _most);
        return (turn, await Execution.HeldLane.AwaitAsync(read).ConfigureAwait(false));
    }

    /// <summary>Makes the ring, or one twice as long, never past the reads the window holds, its reads moved to its start in their order.</summary>
    [MemberNotNull(nameof(_ring))]
    private void Grow()
    {
        (TTurn Turn, Begun<T> Read)[] ring = new (TTurn, Begun<T>)[Math.Min(_most, _ring is null ? FirstPlaces : 2 * _ring.Length)];
        if (_ring is { } full)
        {
            int before = Math.Min(_count, full.Length - _head);
            Array.Copy(full, _head, ring, 0, before);
            Array.Copy(full, 0, ring, before, _count - before);
        }

        _ring = ring;
        _head = 0;
    }

    /// <summary>Calls off the reads nobody took and awaits each, its failure counted unless it is the stop.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_count > 0)
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            while (_count > 0)
            {
                Task read = Take().Read.AsTask();
                await read.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                VortexTelemetry.Ended(read, _site);
            }
        }

        _stop.Dispose();
    }

    /// <summary>The oldest read begun, its place cleared.</summary>
    private (TTurn Turn, ValueTask<T> Read) Take()
    {
        if (_count == 0)
        {
            throw new InvalidOperationException("No read is ahead.");
        }

        ref (TTurn Turn, Begun<T> Read) place = ref _ring![_head];
        TTurn turn = place.Turn;
        ValueTask<T> read = place.Read.TakeAsync();
        place.Turn = default!;
        _head = (_head + 1) % _ring!.Length;
        _count--;
        return (turn, read);
    }
}
