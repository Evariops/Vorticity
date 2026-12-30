using System;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Vorticity.Aggregating;
using Vorticity.Execution;

namespace Vorticity.Buffers;

/// <summary>
/// The pool's typed face: every array of elements that hold no reference the library rents, a table's,
/// a decoder's, a writer's scratch, as a <see cref="Block{T}"/> over a block of bytes of a class's size:
/// powers of two from 16 bytes to 64 KiB, then eight sizes an octave up to a gigabyte. The bytes are the
/// unit it keeps and counts, so a block given back by one type serves the next of another, and what it
/// keeps is one number.
/// </summary>
/// <remarks>
/// <para>
/// The blocks are ordinary arrays, never pinned: a pinned small array goes through the lock the runtime
/// takes for the pinned heap, which lanes renting at once wait on. What needs an address that does not
/// move, a segment, is a <see cref="BlockOwner"/> of <see cref="BlockPool"/>.
/// </para>
/// <para>
/// Each class is one stack under one lock. A rent is met once per operation, not once per row: code that
/// needs a block at every batch takes it from what owns its work, a lane, a scan's context, a writer's
/// workspace, which keeps it from one batch to the next and gives it back when the work ends. Nothing is
/// cleared: a block holds whatever its last renter left.
/// </para>
/// <para>
/// The pool frees nothing: it lets go, and the collector takes. It keeps every block given back, and the registry of
/// kept memory (<see cref="HeldMemory"/>) takes back what it keeps above its floors: after each collection of the
/// oldest generation and at each turn of the registry's slow timer, the blocks of each class that sat kept since the
/// time before; everything above the floors when a reservation needs the room or the machine's memory load is high.
/// </para>
/// </remarks>
internal static class Blocks
{
    /// <summary>The smallest block: 16 bytes.</summary>
    private const int MinShift = 4;

    /// <summary>The largest block kept: a gigabyte. A longer one is allocated at its length and let go when given back.</summary>
    private const int MaxShift = 30;

    /// <summary>
    /// The power of two past which the classes step by an eighth of their octave, <see cref="StepBits"/>: 64 KiB. Powers of
    /// two all the way, a table a lane reserves at an eighth past its groups, 2 242 KiB, took a block of 4 MiB: a group by
    /// of a million groups at 14 lanes allocated 30 % more than arrays of their length did, ran background collections they
    /// did not, and took 8.2 ms where they took 7.4 (2026-11-16). An eighth an octave wastes an eighth of a block at most.
    /// </summary>
    private const int StepShift = 16;

    /// <summary>The classes an octave holds past <see cref="StepShift"/>, as a power of two: eight.</summary>
    private const int StepBits = 3;

    /// <summary>The classes of powers of two, from 16 bytes to 2^<see cref="StepShift"/>.</summary>
    private const int PowerClasses = StepShift - MinShift + 1;

    /// <summary>
    /// The bytes each class keeps whatever the registry asks: 4 096 blocks of 16 bytes, one of 64 KiB, none larger.
    /// 448 rents of 16 bytes to 64 KiB took 9 to 10 µs from blocks kept, 42 to 46 µs allocated anew
    /// (<c>--micro poolrent</c>, Apple M4 Pro, 2026-11-16).
    /// </summary>
    internal const int FloorBytesPerClass = 64 * 1024;

    /// <summary>The least block a query's memory counts, a page: smaller ones go uncounted both ways.</summary>
    internal const long LeastCounted = 4096;

    private static readonly Stack[] s_classes = NewClasses();

    /// <summary>What the registry of kept memory sees of the pool's typed face, held here for as long as the process runs.</summary>
    internal static IHeldMemory Holder { get; } = Kept.Register();

    /// <summary>Whether a block given back is filled with garbage first, in tests: a reader that kept a view of it reads garbage, and fails.</summary>
    internal static bool PoisonsGiven { get; set; }

    /// <summary>The byte a block given back is filled with when <see cref="PoisonsGiven"/>.</summary>
    private const byte Poison = 0xDB;

    /// <summary>The first byte of a poisoned block the pool keeps, until it lends it again: one given back with it may be kept already.</summary>
    private const byte Keeping = 0xDC;

    /// <summary>A block of <paramref name="length"/> elements, holding whatever its last renter left.</summary>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="length"/> is negative, or its bytes would pass the longest array.</exception>
    internal static Block<T> Rent<T>(int length)
        where T : unmanaged
    {
        if (length <= 0)
        {
            return length == 0 ? default : ThrowNegative<T>();
        }

        long bytes = (long)length * Unsafe.SizeOf<T>();
        if (bytes > 1L << MaxShift)
        {
            return new Block<T>(Outsized(bytes), length);
        }

        int index = ClassOf(bytes);
        return new Block<T>(s_classes[index].Take() ?? Made((int)SizeOf(index)), length);
    }

    /// <summary>
    /// A new array of <paramref name="bytes"/>. When the heap has no room for it, what the process keeps for its next work goes
    /// first, and the array is asked for once more: the collector took all it could before it refused, and what the pools and
    /// the caches keep is what it could not take. A 32-bit process meets this well before its budget: its addresses run out in
    /// one piece while its heap holds a few hundred megabytes, which no count of bytes tells.
    /// </summary>
    /// <exception cref="OutOfMemoryException">Even then the heap has no room for it.</exception>
    private static byte[] Made(int bytes)
    {
        // The blocks kept that serve no rent of this size give way to it when the process has no room for both.
        using QueryMemoryBudget.Way way = bytes >= FloorBytesPerClass ? QueryMemoryBudget.MakeWay(bytes) : default;
        byte[] made;
        try
        {
            made = GC.AllocateUninitializedArray<byte>(bytes);
        }
        catch (OutOfMemoryException)
        {
            QueryMemoryBudget.Process.MakeRoom();
            made = GC.AllocateUninitializedArray<byte>(bytes);
        }

        ProcessHeap.Allocated(bytes);
        return made;
    }

    /// <summary>
    /// An array of <paramref name="length"/> elements that is no block, for what holds one: made as a block is, the pool's
    /// giving way to it, and asked for once more when the heap refuses it (<see cref="Made"/>). The collector takes it.
    /// </summary>
    internal static T[] Plain<T>(int length)
        where T : unmanaged
    {
        long bytes = (long)length * Unsafe.SizeOf<T>();
        using QueryMemoryBudget.Way way = bytes >= FloorBytesPerClass ? QueryMemoryBudget.MakeWay(bytes) : default;
        T[] made;
        try
        {
            made = GC.AllocateUninitializedArray<T>(length);
        }
        catch (OutOfMemoryException)
        {
            QueryMemoryBudget.Process.MakeRoom();
            made = GC.AllocateUninitializedArray<T>(length);
        }

        ProcessHeap.Allocated(bytes);
        return made;
    }

    /// <summary><see cref="Rent{T}(int)"/>, every element zeroed.</summary>
    internal static Block<T> RentCleared<T>(int length)
        where T : unmanaged
    {
        Block<T> block = Rent<T>(length);
        block.Clear();
        return block;
    }

    /// <summary>
    /// A block of <paramref name="length"/> elements that no pool lent, zeroed, at its exact size: for a
    /// result a caller keeps, held where rented blocks are, or a table's first room. Given back, it is a
    /// rented block's like: its bytes join the pool when their length is a class's, so no view of it may
    /// be read after.
    /// </summary>
    internal static Block<T> Allocate<T>(int length)
        where T : unmanaged
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        if (length == 0)
        {
            return default;
        }

        return new Block<T>(Zeroed(checked(length * Unsafe.SizeOf<T>())), length);
    }

    /// <summary>
    /// A new array of <paramref name="bytes"/>, zeroed, asked for once more when the heap refuses it, as <see cref="Made"/>'s is:
    /// the words a core reads its parts back by were the collector's alone, and failed a question under a heap others filled.
    /// </summary>
    private static byte[] Zeroed(int bytes)
    {
        byte[] made;
        if (bytes >= FloorBytesPerClass)
        {
            made = Made(bytes);
            made.AsSpan().Clear();
            return made;
        }

        try
        {
            made = new byte[bytes];
        }
        catch (OutOfMemoryException)
        {
            QueryMemoryBudget.Process.MakeRoom();
            made = new byte[bytes];
        }

        ProcessHeap.Allocated(bytes);
        return made;
    }

    /// <summary>
    /// Gives <paramref name="block"/> back: neither it nor any copy of it may be read after. Its bytes join
    /// the pool when their length is a class's, wherever they came from; others, and the default, are let go.
    /// </summary>
    internal static void Return<T>(Block<T> block)
        where T : unmanaged => ReturnBytes(block.Bytes);

    /// <summary>
    /// Gives back the bytes behind a block, for a holder that kept them alone, its own offset and length beside: the
    /// buffers a blob queues, which are many and small. Bytes whose length is no class's, or null, are let go.
    /// </summary>
    internal static void ReturnBytes(byte[]? bytes)
    {
        if (bytes is null)
        {
            return;
        }

        int length = bytes.Length;
        int index = length < 1 << MinShift || length > 1 << MaxShift ? -1 : ClassOf(length);
        if (index < 0 || SizeOf(index) != length)
        {
            ProcessHeap.LetGo(length);
            return;
        }

        if (PoisonsGiven)
        {
            // Kept twice, it would be lent to two renters at once. Looked for in its class's stacks when it is marked alone, as
            // an array the collector made where a kept one lay may be too: a small budget gives thousands of small blocks
            // back unwritten, and looking for each of them took most of a question's time.
            if (bytes[0] == Keeping && bytes.AsSpan(1).IndexOfAnyExcept(Poison) < 0 && s_classes[index].Keeps(bytes))
            {
                throw new InvalidOperationException($"A block of {length} bytes was given back twice: the pool keeps it already.");
            }

            bytes.AsSpan().Fill(Poison);
            bytes[0] = Keeping;
        }

        s_classes[index].Give(bytes);
    }

    /// <summary>
    /// <paramref name="block"/> grown or shrunk to <paramref name="length"/> elements, those it held kept
    /// and the new ones zeroed, as <see cref="Array.Resize{T}"/> does: within its bytes when they have
    /// room, otherwise into a block rented for it, the old one given back.
    /// </summary>
    internal static void Resize<T>(ref Block<T> block, int length)
        where T : unmanaged
    {
        int kept = block.Length;
        Grow(ref block, length);
        if (length > kept)
        {
            block.AsSpan(kept).Clear();
        }
    }

    /// <summary>
    /// The length a block of <paramref name="held"/> elements grows to for <paramref name="needed"/>: twice it at least,
    /// <paramref name="least"/> at the fewest, and a power of two, so that the bytes are a class's whole and the next
    /// growth as far finds them again. Past 2^30 elements, where the next power of two is no array's length, the longest
    /// array's, or <paramref name="needed"/> when it passes that, which the rent then refuses with the bytes it asked.
    /// </summary>
    internal static int Grown(int needed, int held, int least = 1_024)
    {
        long wanted = Math.Max(needed, Math.Max(least, 2L * held));
        return wanted <= 1 << 30 ? (int)BitOperations.RoundUpToPowerOf2((uint)wanted) : Math.Max(needed, Array.MaxLength);
    }

    /// <summary>
    /// <paramref name="block"/> made <paramref name="length"/> elements long at least, what it held let go: within its
    /// bytes when they have room, as long as they go, otherwise a block rented for it, the old one given back.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The block's bytes would pass the longest array: the block is empty then.</exception>
    internal static void Ensure<T>(ref Block<T> block, int length)
        where T : unmanaged
    {
        if (length <= block.Length)
        {
            return;
        }

        if (length <= block.Capacity)
        {
            block = block.WithLength(block.Capacity);
            return;
        }

        // Emptied before the rent, which may fail: the owner would give back a second time bytes the pool lends again.
        Return(block);
        block = default;
        block = Rent<T>(length);
    }

    /// <summary>
    /// <paramref name="block"/> grown or shrunk to <paramref name="length"/> elements, those it held kept
    /// and the new ones whatever the bytes held: within its bytes when they have room, otherwise into a
    /// block rented for it, the old one given back.
    /// </summary>
    internal static void Grow<T>(ref Block<T> block, int length)
        where T : unmanaged
    {
        if (length <= block.Capacity)
        {
            block = block.WithLength(length);
            return;
        }

        Block<T> grown = Rent<T>(length);
        block.AsSpan(0, Math.Min(block.Length, length)).CopyTo(grown.AsSpan());
        Return(block);
        block = grown;
    }

    /// <summary>
    /// A block of <paramref name="length"/> elements for the little a result is put in order with beside the groups it holds
    /// already, counted under <paramref name="memory"/> when its bytes reach a page: past what the budget grants rather than
    /// fail the question that holds them (<see cref="QueryMemory.HoldOn"/>).
    /// </summary>
    internal static Block<T> RentOn<T>(QueryMemory? memory, int length)
        where T : unmanaged
    {
        if (TryRent(memory, length, out Block<T> block))
        {
            return block;
        }

        block = Rent<T>(length);
        memory!.HoldOn(BytesFor<T>(length));
        return block;
    }

    /// <summary><see cref="RentOn{T}(QueryMemory?, int)"/>, from what <paramref name="step"/> holds ahead first.</summary>
    internal static Block<T> RentOn<T>(QueryMemory? memory, MemoryStep? step, int length)
        where T : unmanaged
    {
        long bytes = BytesFor<T>(length);
        if (memory is null || step is null || bytes < LeastCounted || !step.TryGrow(bytes))
        {
            return RentOn<T>(memory, length);
        }

        memory.Measure(bytes);
        try
        {
            return Rent<T>(length);
        }
        catch
        {
            memory.LetGo(bytes);
            throw;
        }
    }

    /// <summary>
    /// A block of <paramref name="length"/> elements, reserved first under <paramref name="memory"/> at the bytes it holds, when
    /// they reach a page. For a caller that has a way of its own when the budget does not grant the block, or the heap has no
    /// room for it: false then, nothing reserved and <paramref name="block"/> empty.
    /// </summary>
    internal static bool TryRent<T>(QueryMemory? memory, int length, out Block<T> block)
        where T : unmanaged
    {
        long bytes = BytesFor<T>(length);
        if (memory is null || bytes < LeastCounted)
        {
            block = Rent<T>(length);
            return true;
        }

        if (!memory.TryGrow(bytes))
        {
            block = default;
            return false;
        }

        memory.Measure(bytes);
        try
        {
            block = Rent<T>(length);
        }
        catch (OutOfMemoryException)
        {
            // The heap refused what the budget granted: a refusal as the budget's own, for a caller that has a way of its own.
            memory.Shrink(bytes);
            memory.Measure(-bytes);
            block = default;
            return false;
        }
        catch
        {
            // The heap or the longest array refused what the budget granted: the bytes go back with the failure.
            memory.Shrink(bytes);
            memory.Measure(-bytes);
            throw;
        }

        return true;
    }

    /// <summary>A block <see cref="TryRent{T}(QueryMemory?, int, out Block{T})"/> handed out, given back, its bytes given back to <paramref name="memory"/>.</summary>
    internal static void Return<T>(QueryMemory? memory, Block<T> block)
        where T : unmanaged
    {
        if (memory is not null && block.Bytes is { Length: >= (int)LeastCounted } bytes)
        {
            memory.Shrink(bytes.Length);
            memory.Measure(-bytes.Length);
        }

        Return(block);
    }

    /// <summary>
    /// A block of <paramref name="length"/> elements counted in <paramref name="account"/> at the bytes it holds, when they
    /// reach a page, until <see cref="Return{T}(MemoryAccount, Block{T})"/> gives it back: what a writer's builders grow
    /// their records in, refused as the account refuses rather than failing the heap. Counted nowhere, the entries of a
    /// column's counts filled a heap held to 1.5 GiB, and the job died of an <see cref="OutOfMemoryException"/> rather
    /// than giving way (2026-11-16).
    /// </summary>
    /// <exception cref="VortexMemoryException">The account refuses the block.</exception>
    internal static Block<T> Rent<T>(MemoryAccount account, int length)
        where T : unmanaged
    {
        long bytes = BytesFor<T>(length);
        if (bytes < LeastCounted)
        {
            return Rent<T>(length);
        }

        if (!account.TryTake(bytes))
        {
            throw account.Refused(bytes);
        }

        try
        {
            return Rent<T>(length);
        }
        catch
        {
            // The heap or the longest array refused what the account granted: the bytes go back with the failure.
            account.Give(bytes);
            throw;
        }
    }

    /// <summary>A block <see cref="Rent{T}(MemoryAccount, int)"/> handed out, given back, its bytes given back to <paramref name="account"/>.</summary>
    internal static void Return<T>(MemoryAccount account, Block<T> block)
        where T : unmanaged
    {
        if (block.Bytes is { Length: >= (int)LeastCounted } bytes)
        {
            account.Give(bytes.Length);
        }

        Return(block);
    }

    /// <summary><see cref="Grow{T}(ref Block{T}, int)"/> for a block counted in <paramref name="account"/>.</summary>
    /// <exception cref="VortexMemoryException">The account refuses the larger block: the block stays as it was.</exception>
    internal static void Grow<T>(MemoryAccount account, ref Block<T> block, int length)
        where T : unmanaged
    {
        if (length <= block.Capacity)
        {
            block = block.WithLength(length);
            return;
        }

        Block<T> grown = Rent<T>(account, length);
        block.AsSpan(0, Math.Min(block.Length, length)).CopyTo(grown.AsSpan());
        Return(account, block);
        block = grown;
    }

    /// <summary><see cref="Resize{T}(ref Block{T}, int)"/> for a block counted in <paramref name="account"/>.</summary>
    /// <exception cref="VortexMemoryException">The account refuses the larger block: the block stays as it was.</exception>
    internal static void Resize<T>(MemoryAccount account, ref Block<T> block, int length)
        where T : unmanaged
    {
        int kept = block.Length;
        Grow(account, ref block, length);
        if (length > kept)
        {
            block.AsSpan(kept).Clear();
        }
    }

    /// <summary><see cref="Ensure{T}(ref Block{T}, int)"/> for a block counted in <paramref name="account"/>.</summary>
    /// <exception cref="VortexMemoryException">The account refuses the larger block: the block is empty then.</exception>
    internal static void Ensure<T>(MemoryAccount account, ref Block<T> block, int length)
        where T : unmanaged
    {
        if (length <= block.Length)
        {
            return;
        }

        if (length <= block.Capacity)
        {
            block = block.WithLength(block.Capacity);
            return;
        }

        Return(account, block);
        block = default;
        block = Rent<T>(account, length);
    }

    /// <summary>The bytes a block of <paramref name="length"/> elements holds: its class's size, or past the largest, its own.</summary>
    internal static long BytesFor<T>(int length)
        where T : unmanaged
    {
        long bytes = (long)Math.Max(length, 0) * Unsafe.SizeOf<T>();
        return bytes == 0 ? 0 : bytes <= 1L << MaxShift ? SizeOf(ClassOf(bytes)) : bytes;
    }

    /// <summary>
    /// The bytes the pool keeps for the next rents, as counted beside the classes: read by every reservation the process
    /// weighs, where the classes' stacks are two thousand counts.
    /// </summary>
    internal static long KeptBytes
    {
        get
        {
            long kept = 0;
            foreach (ref readonly KeptCount count in s_kept.AsSpan())
            {
                kept += Atomic.Read(in count.Bytes);
            }

            return Math.Max(0, kept);
        }
    }

    // What the stacks keep, counted by the thread that takes or gives as they are, each count on cache lines of its own: a
    // block taken from another thread's stack leaves one count above what its stack keeps and one below.
    private static readonly KeptCount[] s_kept = new KeptCount[Stack.Stripes];

    /// <summary>One thread's count of the bytes the pool keeps, alone on its cache lines.</summary>
    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct KeptCount
    {
        [FieldOffset(64)]
        internal long Bytes;
    }

    /// <summary>The pool keeps <paramref name="bytes"/> more, or less.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Keep(long bytes) => Atomic.Add(ref s_kept[Environment.CurrentManagedThreadId & (Stack.Stripes - 1)].Bytes, bytes);

    /// <summary>The bytes the pool keeps for the next rents, each class read as it stands.</summary>
    internal static long HeldBytes
    {
        get
        {
            long held = 0;
            foreach (Stack stack in s_classes)
            {
                held += stack.Bytes;
            }

            return held;
        }
    }

    /// <summary>Lets go of every block the pool keeps, floors included: for the tests and the benchmarks, which start from nothing.</summary>
    internal static void Trim()
    {
        foreach (Stack stack in s_classes)
        {
            stack.LetGo(int.MaxValue, aboveFloor: false);
        }
    }

    /// <summary>Lets go of up to <paramref name="bytes"/> of the blocks kept above the floors, the largest classes first: the bytes let go.</summary>
    internal static long GiveBack(long bytes)
    {
        long given = 0;
        for (int i = s_classes.Length - 1; i >= 0 && given < bytes; i--)
        {
            long size = SizeOf(i);
            given += s_classes[i].LetGo(BlockPool.BlocksFor(bytes - given, size), aboveFloor: true) * size;
        }

        return given;
    }

    /// <summary>Lets go, in each class, of the blocks that sat kept since the last time, above the floors: the bytes let go.</summary>
    internal static long LetGoUnused()
    {
        long let = 0;
        for (int i = 0; i < s_classes.Length; i++)
        {
            Stack stack = s_classes[i];
            let += stack.LetGo(stack.Unused(), aboveFloor: true) * SizeOf(i);
        }

        return let;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ShiftOf(int bytes) => bytes <= 1 << MinShift ? MinShift : BitOperations.Log2((uint)bytes - 1) + 1;

    /// <summary>The class of the least block that holds <paramref name="bytes"/>, from 1 byte to a gigabyte.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ClassOf(long bytes)
    {
        if (bytes <= 1L << StepShift)
        {
            return ShiftOf((int)bytes) - MinShift;
        }

        // Past 2^s and up to 2^(s+1), by steps of an eighth of 2^s: the first that reaches the bytes.
        int octave = BitOperations.Log2((ulong)(bytes - 1));
        int stepShift = octave - StepBits;
        int step = (int)((bytes - (1L << octave) + (1L << stepShift) - 1) >> stepShift);
        return PowerClasses + ((octave - StepShift) << StepBits) + step - 1;
    }

    /// <summary>The bytes of a block of class <paramref name="index"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long SizeOf(int index)
    {
        if (index < PowerClasses)
        {
            return 1L << (index + MinShift);
        }

        int past = index - PowerClasses;
        int octave = StepShift + (past >> StepBits);
        return (1L << octave) + ((long)((past & ((1 << StepBits) - 1)) + 1) << (octave - StepBits));
    }

    private static byte[] Outsized(long bytes) =>
        bytes <= Array.MaxLength
            ? Made((int)bytes)
            : throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "A block holds at most the bytes of the longest array.");

    [DoesNotReturn]
    private static Block<T> ThrowNegative<T>()
        where T : unmanaged =>
        throw new ArgumentOutOfRangeException("length", "A block's length is not negative.");

    private static Stack[] NewClasses()
    {
        Stack[] classes = new Stack[PowerClasses + ((MaxShift - StepShift) << StepBits)];
        for (int i = 0; i < classes.Length; i++)
        {
            int size = (int)SizeOf(i);
            classes[i] = new Stack(size, FloorBytesPerClass / size);
        }

        return classes;
    }

    /// <summary>
    /// One class: its blocks in stacks by thread, each under its own lock, above a floor the registry leaves the class.
    /// </summary>
    /// <remarks>
    /// A rent takes from the stack of the thread it runs on, and from the others' only when that one is empty; a block
    /// given back goes to the thread's. One stack under one lock was what every lane of every question rented a batch's
    /// blocks from: 32 lanes renting and giving back a batch's two blocks took 7 µs a batch where one lane took 40 ns. A
    /// lane that rents and gives back on its thread meets no other lane, and rents again the block it gave back, warm in
    /// its caches. By processor rather than by thread, a lane whose thread moved from one processor to another stole from
    /// the stack it left, and one lane alone took a batch 30 % longer. The class keeps the blocks it
    /// kept, spread over its stacks rather than in one, and the floor and the counts are the class's: what is let go is
    /// let go from the stacks that keep the most.
    /// </remarks>
    private sealed class Stack(int size, int floor)
    {
        /// <summary>The stacks of a class, a power of two.</summary>
        internal static readonly int Stripes = (int)Math.Min(64, BitOperations.RoundUpToPowerOf2((uint)Environment.ProcessorCount));

        private static readonly int s_mask = Stripes - 1;

        // Made all at once at the class's first block given back, each with room for a few blocks, so that no thread's first
        // block given back allocates: a class no one gave a block to has none.
        private Stripe[]? _stripes;

        /// <summary>The bytes the class keeps, read without its locks: a count, for the memory report.</summary>
        internal long Bytes
        {
            get
            {
                long count = 0;
                foreach (Stripe stripe in Volatile.Read(ref _stripes) ?? [])
                {
                    count += stripe.Count;
                }

                return count * size;
            }
        }

        internal byte[]? Take()
        {
            int home = Environment.CurrentManagedThreadId & s_mask;
            if (Volatile.Read(ref _stripes) is not { } stripes)
            {
                return null;
            }

            if (stripes[home].Take() is { } bytes)
            {
                Keep(-size);
                return bytes;
            }

            // The other threads' stacks, those that hold a block, once each.
            for (int step = 1; step < stripes.Length; step++)
            {
                if (stripes[(home + step) & s_mask] is { Count: > 0 } other && other.Take() is { } stolen)
                {
                    Keep(-size);
                    return stolen;
                }
            }

            return null;
        }

        internal void Give(byte[] bytes)
        {
            int home = Environment.CurrentManagedThreadId & s_mask;
            (Volatile.Read(ref _stripes) ?? Made())[home].Give(bytes);
            Keep(size);
        }

        /// <summary>Whether one of the class's stacks keeps <paramref name="bytes"/>, looked for under each stack's lock.</summary>
        internal bool Keeps(byte[] bytes)
        {
            foreach (Stripe stripe in Volatile.Read(ref _stripes) ?? [])
            {
                if (stripe.Keeps(bytes))
                {
                    return true;
                }
            }

            return false;
        }

        private Stripe[] Made()
        {
            Stripe[] made = new Stripe[s_mask + 1];
            for (int i = 0; i < made.Length; i++)
            {
                made[i] = new Stripe();
            }

            return Interlocked.CompareExchange(ref _stripes, made, null) ?? made;
        }

        /// <summary>
        /// How many blocks sat kept since the class was last asked, the fewest each stack kept in between summed, and from now
        /// on counted again from what they keep.
        /// </summary>
        internal int Unused()
        {
            int unused = 0;
            foreach (Stripe stripe in Volatile.Read(ref _stripes) ?? [])
            {
                unused += stripe.Unused();
            }

            return unused;
        }

        /// <summary>Lets go of up to <paramref name="count"/> blocks, above the class's floor or all of them: how many.</summary>
        internal int LetGo(int count, bool aboveFloor)
        {
            Stripe[] stripes = Volatile.Read(ref _stripes) ?? [];
            int kept = 0;
            foreach (Stripe stripe in stripes)
            {
                kept += stripe.Count;
            }

            int left = Math.Min(count, aboveFloor ? Math.Max(0, kept - floor) : kept);
            int gone = 0;
            while (left > 0)
            {
                // The stack that keeps the most first.
                Stripe? fullest = null;
                foreach (Stripe stripe in stripes)
                {
                    if (stripe.Count > 0 && (fullest is null || stripe.Count > fullest.Count))
                    {
                        fullest = stripe;
                    }
                }

                if (fullest is null)
                {
                    break;
                }

                int taken = fullest.LetGo(left);
                if (taken == 0)
                {
                    break;
                }

                gone += taken;
                left -= taken;
            }

            if (gone > 0)
            {
                Keep(-(long)gone * size);
                ProcessHeap.LetGo((long)gone * size);
            }

            return gone;
        }
    }

    /// <summary>One thread's stack of a class's blocks, threads sharing one past the stacks' count, under its own lock.</summary>
    private sealed class Stripe
    {
        private readonly Lock _gate = new Lock();
        private byte[]?[] _items = new byte[]?[4];
        private int _count;

        /// <summary>The fewest blocks the stack kept since it was last asked what it did not use: none of them was taken.</summary>
        private int _fewest;

        /// <summary>The blocks it keeps, read without its lock.</summary>
        internal int Count => Volatile.Read(ref _count);

        internal byte[]? Take()
        {
            lock (_gate)
            {
                if (_count == 0)
                {
                    return null;
                }

                byte[] bytes = _items[--_count]!;
                _items[_count] = null;
                if (PoisonsGiven)
                {
                    bytes[0] = Poison;
                }

                if (_count < _fewest)
                {
                    _fewest = _count;
                }

                return bytes;
            }
        }

        internal void Give(byte[] bytes)
        {
            lock (_gate)
            {
                if (_count == _items.Length)
                {
                    Array.Resize(ref _items, Math.Max(4, _items.Length * 2));
                }

                _items[_count++] = bytes;
            }
        }

        internal bool Keeps(byte[] bytes)
        {
            lock (_gate)
            {
                return Array.IndexOf(_items, bytes, 0, _count) >= 0;
            }
        }

        internal int Unused()
        {
            lock (_gate)
            {
                int unused = _fewest;
                _fewest = _count;
                return unused;
            }
        }

        /// <summary>Lets go of up to <paramref name="count"/> blocks: how many.</summary>
        internal int LetGo(int count)
        {
            lock (_gate)
            {
                int gone = Math.Min(count, _count);
                if (gone <= 0)
                {
                    return 0;
                }

                Array.Clear(_items, _count - gone, gone);
                _count -= gone;
                _fewest = Math.Min(_fewest, _count);

                // An array grown for a burst goes with its blocks.
                if (_count == 0 && _items.Length > 64)
                {
                    _items = [];
                }

                return gone;
            }
        }
    }

    /// <summary>What the registry of kept memory and the memory report see of the typed face.</summary>
    private sealed class Kept : IHeldMemory
    {
        internal static Kept Register()
        {
            Kept kept = new Kept();
            HeldMemory.Register(kept);
            return kept;
        }

        public string Holder => "pool";

        public bool Pools => true;

        public long HeldBytes => Blocks.HeldBytes;

        public long GiveBack(KeptKind kind, long bytes) => kind == KeptKind.Blocks && bytes > 0 ? Blocks.GiveBack(bytes) : 0;

        public long LetGoUnused(bool collection) => Blocks.LetGoUnused();
    }
}
