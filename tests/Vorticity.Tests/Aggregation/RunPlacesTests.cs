// Where the sections of a run lie in the scratch: a place kept in memory for half a page of the file at the least, whatever the
// run holds, and the sections between two places told apart by the head each has in the file.
using System;
using System.Collections.Generic;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class RunPlacesTests
{
    /// <summary>A run keeps a place for 2 KiB of the file at the least, one for each of its sections at the most.</summary>
    [Theory]
    [InlineData(0, 2)]
    [InlineData(10, 2)]
    [InlineData(70, 9)]
    [InlineData(1_000, 65)]
    [InlineData(2_048, 257)]
    [InlineData(100_000, 257)]
    public void APlaceStandsForHalfAPageOfTheFileAtLeast(int sectionBytes, int places)
    {
        RunPlaces kept = new RunPlaces(StartsOf(sectionBytes));
        Assert.Equal(places, kept.Count);
        Assert.Equal((long)SpillRun.Sections * sectionBytes, kept.Bytes);
        for (int width = 1; width <= SpillRun.Sections; width *= 2)
        {
            for (int first = 0; first < SpillRun.Sections; first += width)
            {
                (int from, int to) = kept.Of(first, first + width);
                Assert.True(kept[from] <= Origin + ((long)first * sectionBytes) && kept[to] >= Origin + ((long)(first + width) * sectionBytes));
                Assert.Equal(width >= kept.Stride, kept.Holds(first, first + width));
                Assert.True(!kept.Holds(first, first + width) || kept[to] - kept[from] == (long)width * sectionBytes);
            }
        }
    }

    /// <summary>One read takes as many stretches as its bytes hold, one at the least.</summary>
    [Fact]
    public void AReadTakesTheStretchesItHolds()
    {
        RunPlaces kept = new RunPlaces(StartsOf(4_096));
        Assert.Equal(4, kept.Within(0, 256, 4 * 4_096));
        Assert.Equal(1, kept.Within(0, 256, 100));
        Assert.Equal(256, kept.Within(250, 256, 1 << 20));
    }

    /// <summary>The sections a part wants of a stretch are read, those beside them passed over, those of runs gathered each in turn.</summary>
    [Fact]
    public void TheSectionsBesideThoseWantedArePassedOver()
    {
        SpillBuffer buffer = SpillBuffer.Writing(memory: null);
        foreach (int section in (int[])[3, 4, 4, 7, 9])
        {
            int head = SectionHead.Begin(buffer, section, section * 10);
            for (int i = 0; i < section; i++)
            {
                buffer.Write((byte)section);
            }

            SectionHead.End(buffer, head);
        }

        RunSections sections = new RunSections(buffer.Written.Span, 4, 8);
        List<(int Count, int Length, byte First)> met = [];
        while (sections.Next())
        {
            met.Add((sections.Count, sections.Entries.Length, sections.Entries[0]));
        }

        Assert.Equal([(40, 4, (byte)4), (40, 4, (byte)4), (70, 7, (byte)7)], met);
        buffer.Release();
    }

    /// <summary>A read that ends in the middle of a section gives those before it whole, and what the first takes when it holds none.</summary>
    [Fact]
    public void TheSectionsAReadHoldsWholeAreTold()
    {
        SpillBuffer buffer = SpillBuffer.Writing(memory: null);
        foreach (int section in (int[])[2, 5])
        {
            int head = SectionHead.Begin(buffer, section, 1);
            buffer.Write(0L);
            SectionHead.End(buffer, head);
        }

        const int One = SectionHead.Bytes + sizeof(long);
        ReadOnlySpan<byte> bytes = buffer.Written.Span;
        Assert.Equal((2 * One, One, true), RunSections.Whole(bytes, 6));
        Assert.Equal((One, One, true), RunSections.Whole(bytes[..^1], 6));
        Assert.Equal((0, One, true), RunSections.Whole(bytes[..(One - 1)], 6));
        Assert.Equal((One, One, false), RunSections.Whole(bytes, 5));
        buffer.Release();
    }

    private const long Origin = 12_345;

    private static long[] StartsOf(int sectionBytes)
    {
        long[] starts = new long[SpillRun.Sections + 1];
        for (int section = 0; section < starts.Length; section++)
        {
            starts[section] = Origin + ((long)section * sectionBytes);
        }

        return starts;
    }
}
