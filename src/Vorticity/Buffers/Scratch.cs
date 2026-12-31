using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Vorticity.Buffers;

/// <summary>
/// Buffers a slot keeps from one batch to the next, grown and never shrunk, so a batch allocates nothing
/// once warm: blocks of the pool, a power of two long, the one they replace given back to it, so that the
/// next query's grow into the bytes this one's left.
/// </summary>
internal static class Scratch
{
    /// <summary>Makes <paramref name="block"/> hold at least <paramref name="length"/> elements; a grown block starts zeroed, its old content is not copied.</summary>
    internal static void Grow<T>(ref ScratchBlock<T> block, int length)
        where T : unmanaged
    {
        if (block.Length < length)
        {
            int capacity = Capacity(length, block.Length);

            // Emptied before the rent, which may fail: the owner would give back a second time bytes the pool lends again.
            Blocks.ReturnBytes(block.Bytes);
            block = default;
            block = ScratchBlock<T>.Rent(capacity);
        }
    }

    /// <summary>Makes <paramref name="block"/> hold at least <paramref name="length"/> elements, its content copied into a grown block.</summary>
    internal static void GrowKeeping<T>(ref ScratchBlock<T> block, int length)
        where T : unmanaged
    {
        if (block.Length < length)
        {
            ScratchBlock<T> grown = ScratchBlock<T>.Rent(Capacity(length, block.Length));
            block.AsSpan().CopyTo(grown.AsSpan());
            Blocks.ReturnBytes(block.Bytes);
            block = grown;
        }
    }

    /// <summary>Gives <paramref name="block"/> back to the pool, its owner done with it, and leaves it empty.</summary>
    internal static void Return<T>(ref ScratchBlock<T> block)
        where T : unmanaged
    {
        Blocks.ReturnBytes(block.Bytes);
        block = default;
    }

    /// <summary>
    /// The length an array of <paramref name="current"/> elements grows to so that it holds
    /// <paramref name="needed"/>: twice its length at least, rounded up to a power of two. A group by
    /// that streams holds, at each batch, the open group of the last besides its own: sized exactly
    /// by the first batch, every array would grow again at the second.
    /// </summary>
    internal static int Capacity(int needed, int current)
    {
        long wanted = Math.Max(needed, 2L * current);
        return wanted > 1L << 30 ? Array.MaxLength : (int)BitOperations.RoundUpToPowerOf2((uint)wanted);
    }
}

/// <summary>
/// A block of the pool a holder keeps as scratch from one batch to the next, held as its bytes alone: a field of 8 bytes
/// where a <see cref="Block{T}"/> takes 16, on the slots, keys and masks a query makes for every lane and every sub-table
/// of its core, by the thousand. Its length is every element its bytes hold, as a scratch's is its capacity.
/// </summary>
/// <typeparam name="T">The element type.</typeparam>
[DebuggerDisplay("ScratchBlock<{typeof(T).Name,nq}>[{Length}]")]
internal readonly struct ScratchBlock<T>
    where T : unmanaged
{
    private readonly byte[]? _bytes;

    private ScratchBlock(byte[]? bytes) => _bytes = bytes;

    /// <summary>A block of <paramref name="length"/> elements at least, from the pool, every byte zeroed.</summary>
    internal static ScratchBlock<T> Rent(int length)
    {
        byte[]? bytes = Blocks.Rent<byte>(checked(length * Unsafe.SizeOf<T>())).Bytes;
        bytes?.AsSpan().Clear();
        return new ScratchBlock<T>(bytes);
    }

    /// <summary>
    /// The scratch over <paramref name="block"/>'s bytes, which the block holds whole, its length all they hold: a block of a
    /// power of two of elements of a power of two of bytes, from the pool's smallest class up.
    /// </summary>
    internal static ScratchBlock<T> Whole(Block<T> block)
    {
        Debug.Assert(block.IsDefault || block.Length == block.Capacity, "The block holds its bytes whole.");
        return new ScratchBlock<T>(block.Bytes);
    }

    /// <summary>Every element the bytes hold.</summary>
    public int Length => _bytes is null ? 0 : _bytes.Length / Unsafe.SizeOf<T>();

    /// <summary>Whether the scratch holds no bytes: never grown, or given back.</summary>
    internal bool IsDefault => _bytes is null;

    /// <summary>The bytes, which the pool takes back.</summary>
    internal byte[]? Bytes => _bytes;

    /// <summary>The scratch as a block of <see cref="Length"/> elements.</summary>
    internal Block<T> Block => Block<T>.Over(_bytes, Length);

    /// <summary>Element <paramref name="index"/>.</summary>
    /// <exception cref="IndexOutOfRangeException"><paramref name="index"/> lies past <see cref="Length"/>.</exception>
    public ref T this[int index]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get
        {
            byte[]? bytes = _bytes;
            if (bytes is null || ((ulong)(uint)index + 1) * (ulong)Unsafe.SizeOf<T>() > (ulong)bytes.Length)
            {
                ThrowIndex();
            }

            return ref Unsafe.Add(ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(bytes!)), (nint)(uint)index);
        }
    }

    /// <summary>Every element, as a span.</summary>
    public Span<T> AsSpan() => _bytes is null ? default : MemoryMarshal.Cast<byte, T>(_bytes.AsSpan(0, Length * Unsafe.SizeOf<T>()));

    /// <summary>The elements from <paramref name="start"/> on, as a span.</summary>
    public Span<T> AsSpan(int start) => AsSpan()[start..];

    /// <summary><paramref name="length"/> elements from <paramref name="start"/>, as a span.</summary>
    public Span<T> AsSpan(int start, int length) => AsSpan().Slice(start, length);

    /// <summary>A reference to element 0; for a vector load from a computed offset.</summary>
    /// <exception cref="NullReferenceException">The scratch holds no bytes.</exception>
    public ref T GetReference() => ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(_bytes!));

    /// <summary>Zeroes every element.</summary>
    public void Clear() => _bytes?.AsSpan().Clear();

    public static implicit operator Span<T>(ScratchBlock<T> block) => block.AsSpan();

    public static implicit operator ReadOnlySpan<T>(ScratchBlock<T> block) => block.AsSpan();

    public static implicit operator Block<T>(ScratchBlock<T> block) => block.Block;

    [DoesNotReturn]
    private static void ThrowIndex() => throw new IndexOutOfRangeException();
}

/// <summary>
/// Values of <typeparamref name="T"/> a holder keeps from one call to the next, grown and never shrunk, for a type that
/// may hold references: the bytes of a block of the pool when it holds none, an array of the holder's own when it does,
/// or when a record reads the values as an array, which no block can be. One field, the bytes or the array.
/// </summary>
/// <typeparam name="T">The values' type.</typeparam>
internal struct ValueScratch<T>
{
    private Array? _held;

    /// <summary>Every value the scratch has room for, as many as it was grown to at least.</summary>
    internal readonly Span<T> Values
    {
        get
        {
            Array? held = _held;
            if (held is null)
            {
                return default;
            }

            if (Owns(held))
            {
                return Unsafe.As<T[]>(held);
            }

            byte[] bytes = Unsafe.As<byte[]>(held);
            return MemoryMarshal.CreateSpan(ref Unsafe.As<byte, T>(ref MemoryMarshal.GetArrayDataReference(bytes)), bytes.Length / Unsafe.SizeOf<T>());
        }
    }

    /// <summary>The values as the array of the holder's own they lie in, for a record that reads them so: the scratch grown <c>owned</c>.</summary>
    internal readonly T[] Owned => (T[])_held!;

    /// <summary>
    /// Room for <paramref name="length"/> values at least, counted in <paramref name="account"/> when given; what the scratch
    /// held let go first, the new values zeroed. An array of the holder's own when <paramref name="owned"/>, for a record that
    /// reads the values as one.
    /// </summary>
    /// <exception cref="VortexMemoryException">The account refuses the values: the scratch holds none.</exception>
    internal void Grow(int length, bool owned = false, MemoryAccount? account = null)
    {
        int held = Values.Length;
        if (length <= held)
        {
            return;
        }

        Return(account);
        int capacity = Scratch.Capacity(length, held);
        long bytes = (long)capacity * Unsafe.SizeOf<T>();
        if (owned || RuntimeHelpers.IsReferenceOrContainsReferences<T>())
        {
            if (account is not null && bytes >= Blocks.LeastCounted && !account.TryTake(bytes))
            {
                throw account.Refused(bytes);
            }

            _held = new T[capacity];
            return;
        }

        byte[] rented = (account is null ? Blocks.Rent<byte>(checked((int)bytes)) : Blocks.Rent<byte>(account, checked((int)bytes))).Bytes!;
        rented.AsSpan().Clear();
        _held = rented;
    }

    /// <summary>Lets the values go, the pool's bytes given back, and to the <paramref name="account"/> they were counted in.</summary>
    internal void Return(MemoryAccount? account = null)
    {
        Array? held = _held;
        _held = null;
        if (held is null)
        {
            return;
        }

        if (Owns(held) && typeof(T) != typeof(byte))
        {
            long bytes = (long)held.Length * Unsafe.SizeOf<T>();
            if (bytes >= Blocks.LeastCounted)
            {
                account?.Give(bytes);
            }

            return;
        }

        Block<byte> block = Block<byte>.Over(Unsafe.As<byte[]>(held), held.Length);
        if (account is null)
        {
            Blocks.Return(block);
        }
        else
        {
            Blocks.Return(account, block);
        }
    }

    /// <summary>Whether <paramref name="held"/> is an array of the values' own type: always for a type that holds references; for one that holds none, an array grown owned.</summary>
    private static bool Owns(Array held) => RuntimeHelpers.IsReferenceOrContainsReferences<T>() || held.GetType() == typeof(T[]);
}
