// What the process reads of its machine's memory outside a container: what is left of it, whoever took the rest, lowers what
// the library's work may hold, whether a limit is set or not.
using System;
using System.Runtime.InteropServices;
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
    /// Memory the library knows nothing of, as another program's, leaves its work that much less at the next reading. Another
    /// program that ends between two readings gives back more than the test takes: it takes it several times, and one is enough.
    /// </summary>
    [Fact]
    public void MemoryTakenBesideTheLibraryIsTheRests()
    {
        MachineMemory? machine = MachineMemory.Read();
        Assert.SkipWhen(machine is null, "The system does not tell what its memory has left.");
        Assert.InRange(machine.Available, 1, machine.Total);

        // What the pools keep is taken off what the machine uses: blocks no one wrote to, which it does not hold, had the
        // count start below zero, where it reads none, and 256 MiB taken showed as 89.
        _ = HeldMemory.GiveBack(long.MaxValue);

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
        byte* taken = (byte*)NativeMemory.Alloc((nuint)bytes);
        try
        {
            // Written, and with what no system compresses, for its pages to be the machine's.
            new Random(1).NextBytes(new Span<byte>(taken, bytes));
            process.ReadMemory();
            return process.RestParts.Container - before;
        }
        finally
        {
            NativeMemory.Free(taken);
        }
    }
}
