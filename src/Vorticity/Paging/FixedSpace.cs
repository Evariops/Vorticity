using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;

namespace Vorticity.Paging;

/// <summary>
/// The memory of the batch a lane decodes: one place at an address that does not move, which never goes to disk. The decoder
/// fills it and stops at the row that no longer fits, as a table does, so that it is never refused halfway through a batch.
/// </summary>
/// <remarks>
/// <para>
/// A batch is a page being filled: the lengths of its values are read first, the rows that fit follow from them, and nothing
/// is guessed. A value longer than a page gets a place of its own length.
/// </para>
/// <para>
/// The places of every lane together keep to half of the memory, since they cannot go. A lane asks for the next one only
/// once it let go of the last: it waits for batches under way alone, which end.
/// </para>
/// </remarks>
internal sealed class FixedSpace : MemoryHolder, IDisposable
{
    /// <summary>What a batch done with is filled with in tests, as a block given back is (<see cref="Blocks.PoisonsGiven"/>).</summary>
    private const byte Poison = 0xDB;

    private readonly Account _account;
    private BlockOwner? _place;
    private int _used;
    private long _granted;

    /// <summary>The batches of a lane of <paramref name="work"/> (<see cref="Work.OpenFixed"/>).</summary>
    internal FixedSpace(Work work)
        : base(work) => _account = new Account(this);

    /// <summary>The bytes of the place; 0 while there is none.</summary>
    internal int Capacity => _place?.Length ?? 0;

    /// <summary>The bytes the batch needs whatever happens: 0, but for a value longer than a page.</summary>
    internal int Least { get; private set; }

    /// <summary>
    /// Makes sure of a place for the next batch: a page, or this lane's part of the memory if that is less, and
    /// <paramref name="least"/> bytes in any case, which a value longer than that needs by itself.
    /// </summary>
    /// <remarks>Between two batches only: the place there was may go, with whatever it held.</remarks>
    /// <exception cref="VortexMemoryException"><paramref name="least"/> passes half of the engine's whole memory.</exception>
    internal async ValueTask FitAsync(int least, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(least);
        if (_place is not null && Capacity >= least && Capacity <= Engine.PageBytes && !(Capacity < Engine.PageBytes && Engine.HasMoreFor(this)))
        {
            _used = 0;
            return;
        }

        LetGo();
        Least = least;
        if (!await Engine.TurnAsync(this, laysOut: false, cancellationToken).ConfigureAwait(false))
        {
            throw new VortexMemoryException(string.Create(
                CultureInfo.InvariantCulture,
                $"A value of {least:N0} bytes needs a place of its own, more than half of the {Engine.Ceiling:N0} bytes the whole memory has, or than one array holds."));
        }

        try
        {
            _place = Place();
        }
        finally
        {
            // What the place did not take: all of it when the heap refused one.
            long rest = _granted;
            _granted = 0;
            if (rest != 0)
            {
                Engine.Release(this, rest);
            }
        }
    }

    /// <summary>
    /// The next <paramref name="bytes"/> of the place, aligned for any type, and <paramref name="writable"/> to fill them:
    /// valid until the next batch.
    /// </summary>
    /// <exception cref="InvalidOperationException">The batch is longer than its place: its rows were not counted.</exception>
    internal VortexBuffer Rent(int bytes, out Span<byte> writable)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        if (_place is not { } place || bytes > place.Length - _used)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"The batch asks for {bytes:N0} bytes past the {_used:N0} it has of a place of {Capacity:N0}."));
        }

        int at = _used;
        _used = Math.Min(place.Length, at + Rounded(bytes));
        writable = place.WritableSpan.Slice(at, bytes);
        return place.Buffer.Slice(at, bytes);
    }

    /// <summary>What <paramref name="bytes"/> rented at once take of the place (<see cref="Rent"/>): what a decoder counts its rows with.</summary>
    internal static int Rounded(int bytes) => (int)Math.Min(int.MaxValue, Alignment.AlignUp(bytes, VortexLimits.MaxAlignment));

    /// <summary>
    /// The batch is done with: the next one takes its place, which goes back instead when others wait and this lane has more
    /// than its part.
    /// </summary>
    internal void Reset()
    {
        _used = 0;
        if (Capacity > Engine.PageBytes || Engine.OutgrowsPart(this))
        {
            LetGo();
        }
        else if (Blocks.PoisonsGiven && _place is { } place)
        {
            place.WritableSpan.Fill(Poison);
        }
    }

    /// <summary>Gives the place back. One a reader still holds leaves the count when the reader lets go of it.</summary>
    public void Dispose()
    {
        Engine.End(this);
        _place?.Dispose();
        _place = null;
    }

    /// <summary>
    /// The bytes to count for the place asked for: a page, or <paramref name="part"/> if that is less, and <see cref="Least"/>
    /// in any case; as many as the pool of pinned blocks cuts at once, or a whole array past what it does. More than any memory
    /// has for what no array holds.
    /// </summary>
    internal long Needs(long part)
    {
        int bytes = Math.Max(Least, (int)Math.Min(Engine.PageBytes, part));
        BlockPool pool = MemoryAccount.Pool;
        if (bytes <= pool.MaxPooledLength)
        {
            return pool.CapacityFor(bytes);
        }

        long padded = (long)bytes + VortexLimits.MaxAlignment - 1;
        return padded > Array.MaxLength - Regions.LargeBytes
            ? long.MaxValue
            : Math.Max(padded, Regions.ArrayBytes(Regions.SpanFor(padded)));
    }

    /// <summary>The engine grants <paramref name="bytes"/>, which it counted. Under its lock.</summary>
    internal void Grant(long bytes)
    {
        _granted = bytes;
        Wanted = 0;
    }

    /// <summary>
    /// A block of the bytes granted. Past the pool's classes, an array of its own: the one such block the pool keeps can be
    /// longer than what was counted.
    /// </summary>
    private BlockOwner Place()
    {
        if (_granted <= MemoryAccount.Pool.MaxPooledLength)
        {
            return _account.Rent((int)_granted, VortexLimits.MaxAlignment);
        }

        BlockOwner place = BlockOwner.Apart((int)Math.Min(Array.MaxLength, _granted) - VortexLimits.MaxAlignment + 1, VortexLimits.MaxAlignment);
        _granted -= place.Capacity;
        place.Charge(_account);
        return place;
    }

    private void LetGo()
    {
        _used = 0;
        BlockOwner? place = _place;
        _place = null;
        place?.Release();
    }

    /// <summary>
    /// Whom the places are counted for in the pool of pinned blocks: the engine counted them before the pool was asked, and
    /// hears of each as its last holder lets go of it.
    /// </summary>
    private sealed class Account(FixedSpace space) : MemoryAccount
    {
        internal override bool TryTake(long bytes)
        {
            if (bytes > space._granted)
            {
                return false;
            }

            space._granted -= bytes;
            return true;
        }

        internal override void Give(long bytes) => space.Engine.Release(space, bytes);

        internal override VortexMemoryException Refused(long bytes) =>
            new VortexMemoryException(string.Create(CultureInfo.InvariantCulture, $"The heap has no room for {bytes:N0} bytes that the memory's ceiling allows."));
    }
}
