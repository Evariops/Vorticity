using System;
using System.Globalization;
using System.Threading;
using Vorticity.Execution;

namespace Vorticity;

/// <summary>
/// The memory the process is held to, as the host sets it: <see cref="SetLimit"/>, or the <c>VORTICITY_MEMORY_LIMIT</c>
/// environment variable read when the library first needs a limit. A limit set is taken as a container's limit of that
/// size would be, and in a container the least of the two holds.
/// </summary>
/// <remarks>
/// <para>
/// The collector's heap is held to three quarters of the limit, what the runtime gives itself in a container: past it, the
/// collector runs full collections before it lets an allocation fail. The library's own work, the blocks of the questions
/// and the jobs, is held below that by its budgets (<see cref="QueryMemoryBudget"/>), which read what the process uses
/// every second, its resident memory outside a container and what the machine has left, as they read a container's. The quarter left is for what the
/// collector does not hold: the runtime, the stacks of the threads, the native allocator.
/// </para>
/// <para>
/// Without a limit set, outside a container, the process is held to the collector's limit: the machine's memory, or the
/// heap's hard limit the host configured. Either way, what the other programs of the machine hold is read every second and
/// leaves the library's work that much less.
/// </para>
/// <para>
/// A 32-bit process is held to 2 GiB at the most, whatever the machine's memory: what it addresses. Its collector takes no
/// limit once it runs, so a limit set there holds the library's own work alone.
/// </para>
/// </remarks>
public static class VortexMemory
{
    /// <summary>The environment variable read for a limit when none was set: bytes, or a count of <c>k</c>, <c>m</c>, <c>g</c> or <c>t</c>, such as <c>4g</c>.</summary>
    public const string LimitVariable = "VORTICITY_MEMORY_LIMIT";

    /// <summary>The share of the limit, one in this many, the collector's heap leaves to the rest of the process: a quarter, as the runtime leaves in a container.</summary>
    private const int NativeShare = 4;

    /// <summary>
    /// What a 32-bit process is reckoned to address, 2 GiB: what every system gives it, where some give up to four. The
    /// collector there may name the machine's memory, which such a process never holds.
    /// </summary>
    private const long Addressable32 = 2L << 30;

    private static readonly Lock Gate = new Lock();

    // What the collector may commit when the process started: a hard limit configured, its share of a container's, or the
    // machine's memory; what it may commit now, once a limit set held it to less.
    private static readonly long s_collectorAtStart = Available();
    private static long s_collector = s_collectorAtStart;

    // The limit set; 0 for none.
    private static long s_limit;

    // Whether a limit set holds the collector's heap.
    private static bool s_heapHeld;

    // 1 once the variable was read, its limit held or what is wrong with it kept, or once a limit set made it moot.
    private static int s_variableRead;

    // What was wrong with the variable when it was read, null when nothing was; a limit set clears it.
    private static string? s_variableError;

    /// <summary>The limit the host set, through <see cref="SetLimit"/> or <see cref="LimitVariable"/>; null when it set none.</summary>
    /// <exception cref="InvalidOperationException"><see cref="LimitVariable"/> is not a count of bytes.</exception>
    public static long? LimitBytes
    {
        get
        {
            ReadVariable();
            return Atomic.Read(ref s_limit) is > 0 and long set ? set : null;
        }
    }

    /// <summary>What the collector may commit now: a hard limit, its share of a container's limit, or the machine's memory.</summary>
    /// <exception cref="InvalidOperationException"><see cref="LimitVariable"/> is not a count of bytes.</exception>
    internal static long CollectorBytes
    {
        get
        {
            ReadVariable();
            return Atomic.Read(ref s_collector);
        }
    }

    /// <summary>
    /// Holds the process to the limit <see cref="LimitVariable"/> names, the first time the library needs a limit and none
    /// was set. A value that is no count of bytes, or a limit whose share of heap the collector already holds more than,
    /// fails that need, and each one after, with the same message: thrown from the type's initializer, it left the type
    /// unusable, and its message behind a <see cref="TypeInitializationException"/>, for the life of the process.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="LimitVariable"/> is not a count of bytes, or the collector already holds more than three quarters of it.</exception>
    private static void ReadVariable()
    {
        if (VariableError() is { } error)
        {
            throw new InvalidOperationException(error);
        }
    }

    /// <summary>
    /// Holds the process to the limit <see cref="LimitVariable"/> names, once: what is wrong with its value, or null when it
    /// names a count of bytes the process is held to, or nothing. The answer is kept: a limit the heap passes is not tried
    /// again at each need, a full collection each time.
    /// </summary>
    private static string? VariableError()
    {
        if (Volatile.Read(ref s_variableRead) != 0)
        {
            return Volatile.Read(ref s_variableError);
        }

        lock (Gate)
        {
            if (s_variableRead != 0)
            {
                return s_variableError;
            }

            string? error = null;
            if (Environment.GetEnvironmentVariable(LimitVariable) is { Length: > 0 } text)
            {
                if (ParseBytes(text) is not long bytes)
                {
                    error = $"{LimitVariable} is '{text}', which is not a count of bytes: 4294967296, 4096m and 4g are the same limit.";
                }
                else
                {
                    try
                    {
                        HoldLocked(bytes);
                    }
                    catch (InvalidOperationException held)
                    {
                        // The heap passes the limit's share already: a host that loaded the library late, past what it asks.
                        error = $"{LimitVariable} is '{text}': {held.Message}";
                    }
                }
            }

            s_variableError = error;
            Volatile.Write(ref s_variableRead, 1);
            return error;
        }
    }

    /// <summary>
    /// Holds the process to <paramref name="bytes"/> from now on, as a container's limit of that size would: the collector's
    /// heap to three quarters of it, the library's work within what the process leaves of it. Set again, the new limit
    /// replaces the last; in a container, the container's holds when it is less.
    /// </summary>
    /// <param name="bytes">The memory the process may use, in bytes.</param>
    /// <exception cref="ArgumentOutOfRangeException">The limit is not positive.</exception>
    /// <exception cref="InvalidOperationException">The collector already holds more than three quarters of the limit.</exception>
    public static void SetLimit(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        Hold(bytes);
        QueryMemoryBudget.Process.ReadMemory();
    }

    /// <summary>Holds the collector's heap to its share of <paramref name="bytes"/>, then the library to the limit: the variable's no more.</summary>
    private static void Hold(long bytes)
    {
        lock (Gate)
        {
            HoldLocked(bytes);
            s_variableError = null;
            Volatile.Write(ref s_variableRead, 1);
        }
    }

    /// <summary>Under <see cref="Gate"/>: holds the collector's heap to its share of <paramref name="bytes"/>, then the library to the limit.</summary>
    private static void HoldLocked(long bytes)
    {
        long heap = HeapOf(bytes);
        if (heap < s_collectorAtStart)
        {
            HoldHeap(heap, bytes);
            s_heapHeld = true;
        }
        else if (s_heapHeld)
        {
            // A limit whose heap passes the collector's own: the collector's own again.
            HoldHeap(s_collectorAtStart, bytes);
            s_heapHeld = false;
        }

        // The collector of a 32-bit process takes no limit once it runs: the library's own work is held to the heap's all the same.
        Atomic.Write(ref s_collector, IntPtr.Size == sizeof(long) ? Available() : Math.Min(Available(), heap));
        Atomic.Write(ref s_limit, bytes);
    }

    /// <summary>The heap a process held to <paramref name="limit"/> bytes keeps: three quarters of it, what the runtime gives itself in a container.</summary>
    internal static long HeapOf(long limit) => limit - (limit / NativeShare);

    /// <summary>What the collector says it may commit, and in a 32-bit process no more than that addresses.</summary>
    private static long Available()
    {
        long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        if (IntPtr.Size == sizeof(long))
        {
            return available;
        }

        return CutLimit(available, ContainerMemory.Read()) is null ? Math.Min(available, Addressable32) : Addressable32;
    }

    /// <summary>
    /// Whether what holds the process is nearly full, as the collector judged it at its last collection: the machine's
    /// memory, or a container's limit. Read after a collection, not by the work.
    /// </summary>
    internal static bool LoadIsHigh()
    {
        GCMemoryInfo memory = GC.GetGCMemoryInfo();
        return IntPtr.Size != sizeof(long) && CutLimit(memory.TotalAvailableMemoryBytes, ContainerMemory.Read()) is { } container
            ? NearlyFull(container)
            : memory.MemoryLoadBytes >= memory.HighMemoryLoadThresholdBytes;
    }

    /// <summary>
    /// <paramref name="container"/> when the collector of a 32-bit process on Linux, which says it has
    /// <paramref name="available"/> bytes, kept the low 32 bits of its limit; null when it read it whole. In a container of
    /// 14,338,224,128 bytes it names 1,453,322,240, and judges a use of 1.7 GB past the whole: the memory kept went at each
    /// full collection, and a container of a little more than 4 GiB would leave the work next to nothing (2026-12-26).
    /// </summary>
    internal static ContainerMemory? CutLimit(long available, ContainerMemory? container) =>
        container is { Limit: > uint.MaxValue } && available == (container.Limit & uint.MaxValue) ? container : null;

    /// <summary>Whether <paramref name="container"/> uses nine tenths of its limit, the share past which the collector finds a load high.</summary>
    internal static bool NearlyFull(ContainerMemory container) => container.WorkingSet >= container.Limit - (container.Limit / 10);

    /// <summary>
    /// Holds the collector's heap to <paramref name="heap"/>: a full collection first when it holds more than that, and a
    /// failure, the heap's limit as it was, when it still does.
    /// </summary>
    private static void HoldHeap(long heap, long limit)
    {
        object? previous = AppContext.GetData("GCHeapHardLimit");
        AppContext.SetData("GCHeapHardLimit", (ulong)heap);
        try
        {
            GC.RefreshMemoryLimit();
        }
        catch (InvalidOperationException)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            try
            {
                GC.RefreshMemoryLimit();
            }
            catch (InvalidOperationException e)
            {
                AppContext.SetData("GCHeapHardLimit", previous);
                throw new InvalidOperationException($"The collector holds {GC.GetGCMemoryInfo().TotalCommittedBytes} bytes, more than the {heap} bytes of heap a limit of {limit} bytes leaves it.", e);
            }
        }
    }

    /// <summary>
    /// What the process uses against its limit now: the container's reading, under the limit set when that is less; outside a
    /// container, the limit set or the machine's memory (<see cref="Weigh"/>). Null when nothing tells the process's use but
    /// the collector.
    /// </summary>
    /// <remarks>
    /// A variable that is no count of bytes leaves the process held by its container alone here: what fails is each need
    /// of the limit, <see cref="LimitBytes"/> and the budgets', not the budget's type as it is made nor its timer.
    /// </remarks>
    internal static ContainerMemory? Read()
    {
        _ = VariableError();
        long set = Atomic.Read(ref s_limit);
        if (ContainerMemory.Read() is { } container)
        {
            return set <= 0 || container.Limit <= set ? container : container with { Limit = set };
        }

        return Weigh(set, set > 0 ? ResidentBytes() : 0, MachineMemory.Read());
    }

    /// <summary>
    /// The bytes of the machine's memory the process holds of its own now: what it wrote to and the system left it, without the
    /// pages of the files it maps, which the system takes back as it needs them, where it tells them apart.
    /// </summary>
    internal static long ResidentBytes() => MachineMemory.ReadOwn() ?? Environment.WorkingSet;

    /// <summary>
    /// What holds a process outside a container: the limit <paramref name="set"/>, 0 for none, against which it holds
    /// <paramref name="resident"/> bytes, on <paramref name="machine"/>. The limit is the least of the one set and the
    /// machine's memory; what counts against it is what leaves the process no more room than the machine has left, whoever
    /// took the rest. Null when neither is known.
    /// </summary>
    internal static ContainerMemory? Weigh(long set, long resident, MachineMemory? machine)
    {
        if (machine is null)
        {
            return set > 0 ? new ContainerMemory(set, resident) : null;
        }

        long limit = set > 0 ? Math.Min(set, machine.Total) : machine.Total;
        return new ContainerMemory(limit, Math.Max(resident, limit - Math.Min(limit, machine.Available)));
    }

    /// <summary>
    /// A count of bytes as a host writes it: digits, then at most a unit among <c>k</c>, <c>m</c>, <c>g</c> and <c>t</c> in
    /// either case, powers of 1 024, followed or not by <c>i</c> and <c>b</c>, as <c>4g</c>, <c>4G</c>, <c>4Gi</c> and
    /// <c>4GiB</c> are; null for what does not parse.
    /// </summary>
    internal static long? ParseBytes(string text)
    {
        ReadOnlySpan<char> span = text.AsSpan().Trim();
        int digits = 0;
        while (digits < span.Length && char.IsAsciiDigit(span[digits]))
        {
            digits++;
        }

        if (digits == 0 || !long.TryParse(span[..digits], NumberStyles.None, CultureInfo.InvariantCulture, out long count))
        {
            return null;
        }

        ReadOnlySpan<char> unit = span[digits..].TrimStart();
        int shift = unit.IsEmpty ? 0 : char.ToLowerInvariant(unit[0]) switch
        {
            'k' => 10,
            'm' => 20,
            'g' => 30,
            't' => 40,
            'b' when unit.Length == 1 => 0,
            _ => -1,
        };
        if (shift < 0 || !(unit.Length <= 1 || unit[1..] is "i" or "I" or "b" or "B" or "ib" or "iB" or "IB" or "Ib"))
        {
            return null;
        }

        return count > 0 && count <= long.MaxValue >> shift >> 1 ? count << shift : null;
    }
}
