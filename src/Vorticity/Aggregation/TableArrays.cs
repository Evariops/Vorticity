using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// What a lane's tables hold of its state's memory (<see cref="Workspace"/>), and the blocks of the pool they hold it in: an
/// account, not a pool. A block a table rents comes from <see cref="Blocks"/> and goes back there; its bytes are the
/// workspace's for as long as the table has it.
/// </summary>
/// <remarks>
/// <para>
/// A table rents within a step of its lane alone, and reads its blocks within one: between two steps the engine may have the
/// whole state laid out in pages. A block there is no room for throws <see cref="NoRoomException"/> before anything changed;
/// the lane ends its step, waits, and makes it again. Two blocks that grow together are therefore each compared to their own
/// length, or the second would stay short once the first had grown.
/// </para>
/// <para>
/// It keeps a few small blocks for its tables' next ones, taken back with no lock: a quantile's stores take and give blocks of
/// a few lengths as they grow, and at 32 clients they met every other lane on the pool's lock. A table that doubles takes its
/// new block while it still holds the old one: what the copy holds, no more.
/// </para>
/// <para>
/// An array that holds references, which no block can, is the table's own: allocated, and counted as a block of its bytes
/// would be (<see cref="Own{T}"/>). An account of no workspace counts nothing: the tables of a step outside a query's memory.
/// </para>
/// </remarks>
internal sealed class TableArrays
{
    // The small blocks a lane keeps, and the most they hold together; what is small.
    private const int Spares = 8;
    private const long SpareBytes = 64 * 1024;
    private const long LargestSpare = 4096;

    private readonly Workspace? _space;

    // The small blocks the lane's tables gave back, for their next ones.
    private byte[]?[]? _spares;
    private long _spareBytes;

    /// <summary>The account of the tables of <paramref name="space"/>'s state; of none, one that counts nothing.</summary>
    internal TableArrays(Workspace? space) => _space = space;

    /// <summary>The account that counts nothing, for tables outside a query's memory.</summary>
    internal static TableArrays Uncounted { get; } = new TableArrays(space: null);

    /// <summary>The state's memory; null for an account that counts nothing.</summary>
    internal Workspace? Space => _space;

    /// <summary>The query's work the blocks are counted in; null for tables nothing counts.</summary>
    internal Work? Work => _space?.Work;

    /// <summary>The bytes its tables hold.</summary>
    internal long Out { get; private set; }

    /// <summary>The blocks the tables rented, one after the other, and their bytes.</summary>
    internal long Handed { get; private set; }

    /// <summary>The bytes of <see cref="Handed"/>.</summary>
    internal long HandedBytes { get; private set; }

    /// <summary>The bytes the tables copied as they grew.</summary>
    internal long CopiedBytes { get; private set; }

    /// <summary>A block of <paramref name="length"/> elements, zeroed when <paramref name="zeroed"/>.</summary>
    /// <exception cref="NoRoomException">There is no room for it: nothing was taken.</exception>
    /// <exception cref="VortexMemoryException">The heap has no room for it, though the budget has, and the tables hold nothing that could go: nothing was taken.</exception>
    internal Block<T> Rent<T>(int length, bool zeroed)
        where T : unmanaged
    {
        long bytes = Blocks.BytesFor<T>(length);
        Take(bytes);
        Block<T> block;
        try
        {
            block = bytes > 0 && bytes < LargestSpare && TakeSpare(bytes) is { } spare ? new Block<T>(spare, length) : Blocks.Rent<T>(length);
        }
        catch (OutOfMemoryException failure)
        {
            Give(bytes);
            throw HeapIsFull(bytes, failure);
        }

        if (zeroed)
        {
            block.Clear();
        }

        return block;
    }

    /// <summary>Gives <paramref name="block"/> back.</summary>
    internal void Return<T>(Block<T> block)
        where T : unmanaged
    {
        if (block.Bytes is not { } bytes)
        {
            return;
        }

        Give(bytes.Length);
        if (_space is null || bytes.Length >= LargestSpare || !KeepSpare(bytes))
        {
            Blocks.ReturnBytes(bytes);
        }
    }

    /// <summary>
    /// <paramref name="block"/> grown, or cut, to <paramref name="length"/> elements: a new block, the elements of both copied,
    /// those past the old one zeroed.
    /// </summary>
    /// <exception cref="NoRoomException">There is no room for it: the block is as it was.</exception>
    internal static void Resize<T>(TableArrays arrays, ref Block<T> block, int length)
        where T : unmanaged
    {
        Block<T> grown = arrays.Rent<T>(length, zeroed: true);
        int copied = Math.Min(block.Length, length);
        block.AsSpan(0, copied).CopyTo(grown.AsSpan());
        arrays.Copied((long)copied * Unsafe.SizeOf<T>());
        arrays.Return(block);
        block = grown;
    }

    /// <summary>An array of the table's own, for elements that hold references, counted as a block of its bytes would be.</summary>
    /// <exception cref="NoRoomException">There is no room for it: nothing was taken.</exception>
    internal T[] Own<T>(int length)
    {
        if (length == 0)
        {
            return [];
        }

        long bytes = (long)length * Unsafe.SizeOf<T>();
        Take(bytes);
        ProcessHeap.Allocated(bytes);
        try
        {
            return new T[length];
        }
        catch (OutOfMemoryException)
        {
            QueryMemoryBudget.Process.MakeRoom();
        }

        try
        {
            return new T[length];
        }
        catch (OutOfMemoryException failure)
        {
            Give(bytes);
            ProcessHeap.LetGo(bytes);
            throw HeapIsFull(bytes, failure);
        }
    }

    /// <summary>
    /// The heap refused <paramref name="bytes"/> the budget had: more is in it than the library knows of. As a refusal of the
    /// budget's to tables that can go to pages, which they then do; a failure to others.
    /// </summary>
    private Exception HeapIsFull(long bytes, OutOfMemoryException failure) =>
        _space?.HeapRefused(bytes) == true ? new NoRoomException(bytes) : new VortexMemoryException(string.Create(CultureInfo.InvariantCulture, $"The heap of the process has no room for a block of {bytes:N0} bytes that the memory budget has room for."), failure);

    /// <summary>Lets go of an array of the table's own (<see cref="Own{T}"/>).</summary>
    internal void Disown<T>(T[] array)
    {
        long bytes = (long)array.Length * Unsafe.SizeOf<T>();
        Give(bytes);
        ProcessHeap.LetGo(bytes);
    }

    /// <summary>As <see cref="Resize{T}"/>, for an array of the table's own.</summary>
    /// <exception cref="NoRoomException">There is no room for it: the array is as it was.</exception>
    internal static void ResizeOwned<T>(TableArrays arrays, ref T[] array, int length)
    {
        T[] grown = arrays.Own<T>(length);
        int copied = Math.Min(array.Length, length);
        array.AsSpan(0, copied).CopyTo(grown);
        arrays.Copied((long)copied * Unsafe.SizeOf<T>());
        arrays.Disown(array);
        array = grown;
    }

    /// <summary>
    /// Room for <paramref name="bytes"/> in blocks rented next, all of them or none: for blocks that go together, of which a
    /// refusal in between would leave some.
    /// </summary>
    /// <exception cref="NoRoomException">There is none: nothing was taken.</exception>
    internal void Ahead(long bytes)
    {
        if (_space is { } space)
        {
            if (!space.TryTake(bytes))
            {
                throw new NoRoomException(bytes);
            }

            space.Give(bytes);
        }
    }

    /// <summary>
    /// Whether there is room now for <paramref name="bytes"/> in blocks rented next, which are then not refused: for one that
    /// the tables can do without. Refused, nothing waits for it.
    /// </summary>
    internal bool TryAhead(long bytes) => _space is null || _space.TryStock(bytes);

    /// <summary>The tables do without the block just refused: nothing waits for it.</summary>
    internal void AsksNothing() => _space?.AsksNothing();

    /// <summary>Counts <paramref name="bytes"/> the tables hold in objects of their own, outside any block or array of theirs.</summary>
    /// <exception cref="NoRoomException">There is no room for them: nothing was taken.</exception>
    internal void Take(long bytes)
    {
        if (_space is { } space)
        {
            if (!space.TryTake(bytes))
            {
                throw new NoRoomException(bytes);
            }

            Handed++;
            HandedBytes += bytes;
            Out += bytes;
        }
    }

    /// <summary>
    /// Counts <paramref name="now"/> bytes of objects the tables hold beside their blocks, <paramref name="told"/> of them
    /// counted before.
    /// </summary>
    /// <exception cref="NoRoomException">There is no room for them: those counted stay as many.</exception>
    internal void Weigh(ref long told, long now)
    {
        if (now > told)
        {
            Take(now - told);
        }
        else if (now < told)
        {
            Give(told - now);
        }

        told = now;
    }

    /// <summary>The bytes of <see cref="Take"/> are free again.</summary>
    internal void Give(long bytes)
    {
        if (_space is { } space)
        {
            space.Give(bytes);
            Out -= bytes;
        }
    }

    /// <summary>The tables are let go of: the small blocks kept for their next ones go back to the pool.</summary>
    internal void LetGo() => GiveSpares();

    private void Copied(long bytes) => CopiedBytes += _space is null ? 0 : bytes;

    /// <summary>A small block of <paramref name="bytes"/> bytes a lane's tables gave back, kept on the lane; null for none.</summary>
    private byte[]? TakeSpare(long bytes)
    {
        if (_spares is not { } spares)
        {
            return null;
        }

        for (int i = 0; i < spares.Length; i++)
        {
            if (spares[i] is { } spare && spare.Length == bytes)
            {
                spares[i] = null;
                _spareBytes -= spare.Length;
                return spare;
            }
        }

        return null;
    }

    /// <summary>Keeps <paramref name="bytes"/>, a small block a lane's table gave back, on the lane when there is room; whether it did.</summary>
    private bool KeepSpare(byte[] bytes)
    {
        if (_spareBytes + bytes.Length > SpareBytes)
        {
            return false;
        }

        byte[]?[] spares = _spares ??= new byte[Spares][];
        for (int i = 0; i < spares.Length; i++)
        {
            if (spares[i] is null)
            {
                if (Blocks.PoisonsGiven)
                {
                    bytes.AsSpan().Fill(0xDB);
                }

                spares[i] = bytes;
                _spareBytes += bytes.Length;
                return true;
            }
        }

        return false;
    }

    /// <summary>The small blocks kept on a lane given back to the pool: its tables are let go or delivered.</summary>
    private void GiveSpares()
    {
        if (_spares is not { } spares)
        {
            return;
        }

        for (int i = 0; i < spares.Length; i++)
        {
            Blocks.ReturnBytes(spares[i]);
            spares[i] = null;
        }

        _spareBytes = 0;
    }
}
