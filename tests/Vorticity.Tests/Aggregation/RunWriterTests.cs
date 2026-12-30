// A run written by several lanes at once (RunWriter): whatever they are, and whatever room the budget has left, its sections
// lie in the file in their order, one after the other, each with its entries once, one that is large in parts.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class RunWriterTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// 400 000 entries, half of them in one section and none in a third of the others, by one lane or up to four, in a budget
    /// with room and in one that has none left.
    /// </summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(16, true)]
    public async Task EverySectionHoldsItsEntriesOnceInTheirOrder(int lanes, bool full)
    {
        const int Entries = 400_000;
        string scratch = TestScratch.Create("vorticity-run-writer-");
        LaneBudget budget = new LaneBudget(lanes);
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(256L << 20));
        if (full)
        {
            Assert.True(memory.TryGrow(memory.Budget.GrantedBytes));
        }

        byte[] sectionOf = new byte[Entries];
        Random random = new Random(lanes);
        for (int entry = 0; entry < Entries; entry++)
        {
            int section = random.Next(2) == 0 ? 77 : random.Next(SpillRun.Sections);
            sectionOf[entry] = (byte)(section % 3 == 1 ? section + 1 : section);
        }

        using SpillScope scope = new SpillScope(new VortexSessionOptions { ScratchDirectory = scratch }, memory, budget);
        SpillFile file = scope.NewFile();

        // The page the file keeps to its end.
        long held = memory.Held;
        SpillRun first = await WriteAsync();
        long end = file.Length;
        SpillRun second = await WriteAsync();
        Assert.Equal(end, first.Places[^1]);
        Assert.Equal(end, second.Places[0]);
        Assert.Equal(file.Length, second.Places[^1]);
        foreach (SpillRun run in new[] { first, second })
        {
            Assert.Equal(Entries, run.Entries);
            byte[] bytes = new byte[run.Bytes];
            await file.ReadAsync(run.Places[0], bytes, Ct);
            for (int section = 0; section < SpillRun.Sections; section++)
            {
                Assert.Equal(1, run.Places.Stride);
                int[] expected = [.. Enumerable.Range(0, Entries).Where(entry => sectionOf[entry] == section)];
                Assert.Equal(expected, ReadBack(bytes.AsSpan((int)(run.Places[section] - run.Places[0]), (int)(run.Places[section + 1] - run.Places[section])), section));
            }
        }

        Assert.Equal(held + first.Held + second.Held, memory.Held);
        Assert.True(budget.PeakHeld <= lanes, $"{budget.PeakHeld} lanes held at once of {lanes}");
        await Execution.LaneCrewTests.AssertEveryLaneBackAsync(budget);

        Task<SpillRun> WriteAsync() => SpillRun.WriteAsync(
            file,
            Entries,
            sections => sectionOf.CopyTo(sections),
            static (placed, buffer) =>
            {
                foreach (int entry in placed)
                {
                    buffer.Write((long)entry);
                }
            },
            heads: true,
            memory,
            lanes,
            Ct).AsTask();
    }

    /// <summary>A lane that fails to encode a block stops those that wait for their turn behind it: its failure is the write's, and every lane comes back.</summary>
    [Fact]
    public async Task ABlockThatFailsStopsThoseBehindIt()
    {
        const int Entries = 300_000;
        string scratch = TestScratch.Create("vorticity-run-writer-");
        LaneBudget budget = new LaneBudget(4);
        using QueryMemory memory = new QueryMemory(new QueryMemoryBudget(256L << 20));
        using SpillScope scope = new SpillScope(new VortexSessionOptions { ScratchDirectory = scratch }, memory, budget);
        SpillFile file = scope.NewFile();
        long held = memory.Held;
        InvalidDataException thrown = await Assert.ThrowsAsync<InvalidDataException>(() => SpillRun.WriteAsync(
            file,
            Entries,
            static sections =>
            {
                for (int entry = 0; entry < sections.Length; entry++)
                {
                    sections[entry] = (byte)entry;
                }
            },
            static (placed, buffer) =>
            {
                if ((byte)placed[0] == 100)
                {
                    throw new InvalidDataException("the hundredth");
                }

                foreach (int entry in placed)
                {
                    buffer.Write((long)entry);
                }
            },
            heads: true,
            memory,
            lanes: 4,
            Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal("the hundredth", thrown.Message);
        Assert.Equal(held, memory.Held);
        await Execution.LaneCrewTests.AssertEveryLaneBackAsync(budget);
    }

    private static List<int> ReadBack(ReadOnlySpan<byte> bytes, int section)
    {
        List<int> read = [];
        RunSections sections = new RunSections(bytes, section, section + 1);
        while (sections.Next())
        {
            ReadOnlySpan<long> entries = MemoryMarshal.Cast<byte, long>(sections.Entries.ToArray());
            Assert.Equal(sections.Count, entries.Length);
            foreach (long entry in entries)
            {
                read.Add((int)entry);
            }
        }

        return read;
    }
}
