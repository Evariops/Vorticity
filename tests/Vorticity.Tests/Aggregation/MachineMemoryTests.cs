// What the process reads of its machine's memory outside a container: what is left of it, whoever took the rest, lowers what
// the library's work may hold, whether a limit is set or not.
using System;
using System.IO.MemoryMappedFiles;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>It weighs what the machine has left before and after it takes some: nothing else runs beside it.</summary>
[Collection(nameof(CountedMemoryCollection))]
[Trait("Category", "RunsAlone")]
public sealed class MachineMemoryTests
{
    private const long Gib = 1L << 30;

    [Fact]
    public void LinuxsCountsAreReadInBytes()
    {
        const string Text = "MemTotal:       64914064 kB\nMemFree:        27143536 kB\nMemAvailable:   39447644 kB\nBuffers:           4 kB\n";
        Assert.Equal(new MachineMemory(64_914_064L << 10, 39_447_644L << 10), MachineMemory.Parse(Text));

        // What an older kernel does not tell, or what is no count, is not known.
        Assert.Null(MachineMemory.Parse("MemTotal:       64914064 kB\nMemFree:        27143536 kB\n"));
        Assert.Null(MachineMemory.Parse("MemTotal:       none\nMemAvailable:   39447644 kB\n"));
        Assert.Null(MachineMemory.Parse(string.Empty));
    }

    /// <summary>What the process holds of its own: its pages, less those of files, from the counts Linux tells.</summary>
    [Fact]
    public void AProcesssOwnPagesAreCountedWithoutItsFiles()
    {
        Assert.Equal((1511L - 1322) * 4096, MachineMemory.ParseOwn("4139 1511 1322 2023 0 94 0\n", 4096));
        Assert.Equal(0, MachineMemory.ParseOwn("4139 1322 1511 2023 0 94 0\n", 4096));
        Assert.Null(MachineMemory.ParseOwn("4139 1511", 4096));
        Assert.Null(MachineMemory.ParseOwn(string.Empty, 4096));
    }

    /// <summary>A heap in the machine's memory whole, one with blocks no one wrote to, and one past what the machine counts.</summary>
    [Fact]
    public void WhatIsUsedBesideTheHeapIsAllButWhatTheHeapHolds()
    {
        Assert.Equal(4 * Gib, QueryMemoryBudget.BesideHeap(used: 10 * Gib, committed: 6 * Gib, resident: 7 * Gib));
        Assert.Equal(8 * Gib, QueryMemoryBudget.BesideHeap(used: 10 * Gib, committed: 6 * Gib, resident: 2 * Gib));
        Assert.Equal(0, QueryMemoryBudget.BesideHeap(used: 1 * Gib, committed: 6 * Gib, resident: 2 * Gib));
    }

    /// <summary>
    /// A block the heap committed and no one wrote to is no memory of the machine's: it hides nothing of what the others hold.
    /// Tried several times, since another program may give some back between two readings.
    /// </summary>
    [Fact]
    public void ABlockNoOneWroteToHidesNothingOfTheRest()
    {
        Assert.SkipWhen(MachineMemory.ReadOwn() is null, "The system does not tell a process's own pages apart.");
        const int Untouched = 512 << 20;
        const int Times = 20;
        QueryMemoryBudget process = QueryMemoryBudget.Process;
        long least = long.MaxValue;
        for (int i = 0; i < Times && least > Untouched / 4; i++)
        {
            // What an earlier block left of its pages goes back to the system first.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            process.ReadMemory();
            long before = process.RestParts.Container;
            byte[] block = GC.AllocateUninitializedArray<byte>(Untouched);
            GC.Collect();
            process.ReadMemory();
            least = Math.Min(least, before - process.RestParts.Container);
            GC.KeepAlive(block);
        }

        Assert.True(least <= Untouched / 4, $"{least >> 20} MiB fewer counted at the least beside {Untouched >> 20} MiB no one wrote to, {Times} times");
    }

    /// <summary>Of a machine of 64 GiB: no limit, one under what is left, one past it, and one past the machine.</summary>
    [Fact]
    public void AProcessHasNoMoreRoomThanItsMachineHasLeft()
    {
        MachineMemory machine = new MachineMemory(64 * Gib, 10 * Gib);
        Assert.Equal(new ContainerMemory(64 * Gib, 54 * Gib), VortexMemory.Weigh(0, 0, machine));
        Assert.Equal(new ContainerMemory(8 * Gib, 2 * Gib), VortexMemory.Weigh(8 * Gib, 2 * Gib, machine));
        Assert.Equal(new ContainerMemory(32 * Gib, 22 * Gib), VortexMemory.Weigh(32 * Gib, 2 * Gib, machine));
        Assert.Equal(new ContainerMemory(64 * Gib, 54 * Gib), VortexMemory.Weigh(long.MaxValue / 4, 2 * Gib, machine));

        // A machine that tells nothing: the limit set alone, or none.
        Assert.Equal(new ContainerMemory(8 * Gib, 2 * Gib), VortexMemory.Weigh(8 * Gib, 2 * Gib, null));
        Assert.Null(VortexMemory.Weigh(0, 2 * Gib, null));
    }

    /// <summary>
    /// The other programs of a machine nearly full leave a slab for small blocks no room, which then take arrays of their own; a block
    /// that has nothing else to come from is refused for what the heap holds alone.
    /// </summary>
    [Fact]
    public void ABlockOfMoreThanHalfASlabIsRefusedForItsHeapAlone()
    {
        const long Mib = 1L << 20;
        long slab = Slabs.SpanBytes;
        Assert.True(QueryMemoryBudget.SlabFits(2 * slab, slab, limit: 448 * Mib, held: 48 * Mib, heap: 100 * Mib, beside: 2 * Gib));
        Assert.False(QueryMemoryBudget.SlabFits(2 * slab, slab, limit: 448 * Mib, held: 48 * Mib, heap: 400 * Mib, beside: 0));
        Assert.False(QueryMemoryBudget.SlabFits(slab, Mib, limit: 448 * Mib, held: 48 * Mib, heap: 100 * Mib, beside: 2 * Gib));
        Assert.True(QueryMemoryBudget.SlabFits(slab, Mib, limit: 448 * Mib, held: 48 * Mib, heap: 100 * Mib, beside: 0));
        Assert.False(QueryMemoryBudget.SlabFits(slab, Mib, limit: 4 * slab, held: 0, heap: 0, beside: 0));
    }

    /// <summary>
    /// Memory the library knows nothing of, as another program's, leaves its work that much less at the next reading. Another
    /// program that ends between two readings gives back more than the test takes: it takes it several times, and one is enough.
    /// </summary>
    [Fact]
    public void MemoryTakenBesideTheLibraryIsTheRests()
    {
        MachineMemory? machine = MachineMemory.Read();
        Assert.SkipWhen(machine is null, "The system does not tell what its memory has left.");
        Assert.InRange(machine.Available, 1, machine.Total);

        // What the heap keeps committed and no one wrote to goes back first: no system tells what the process takes elsewhere
        // from what its heap would write there.
        _ = HeldMemory.GiveBack(long.MaxValue);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        const int Taken = 256 << 20;
        const int Times = 20;
        long most = long.MinValue;
        for (int i = 0; i < Times && most < Taken / 2; i++)
        {
            most = Math.Max(most, CountedMoreOnceTaken(Taken));
        }

        Assert.True(most >= Taken / 2, $"{most >> 20} MiB more counted at the most for {Taken >> 20} MiB taken, {Times} times");
    }

    private static unsafe long CountedMoreOnceTaken(int bytes)
    {
        QueryMemoryBudget process = QueryMemoryBudget.Process;
        process.ReadMemory();
        long before = process.RestParts.Container;

        // Shared, it is no more the process's own than another program's is.
        using MemoryMappedFile shared = MemoryMappedFile.CreateNew(mapName: null, bytes);
        using MemoryMappedViewAccessor view = shared.CreateViewAccessor();
        byte* taken = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref taken);
        try
        {
            // Written, and with what no system compresses, for its pages to be the machine's.
            new Random(1).NextBytes(new Span<byte>(taken, bytes));
            process.ReadMemory();
            return process.RestParts.Container - before;
        }
        finally
        {
            view.SafeMemoryMappedViewHandle.ReleasePointer();
        }
    }
}
