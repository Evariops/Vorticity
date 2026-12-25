using System;
using System.Collections.Generic;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The elements a batch has met are found by what names them there, each with the number set for it, however many there are
/// and whatever their names: never one element's number for another's, and none of a batch gone by.
/// </summary>
public sealed class MetElementsTests
{
    [Theory]
    [InlineData(1, 100)]
    [InlineData(1, 5_000)]
    [InlineData(1, 10_000)]
    [InlineData(1, 40_000)]
    [InlineData(2, 5_000)]
    [InlineData(3, 40_000)]
    public void AnElementMetIsFoundWithItsOwnNumber(int lists, int distinct)
    {
        MetElements met = new MetElements(lists);
        try
        {
            Random random = new Random(lists + distinct);
            for (int batch = 0; batch < 3; batch++)
            {
                met.Next();
                Dictionary<int, int> numbers = [];
                int found = 0;
                for (int i = 0; i < 200_000; i++)
                {
                    // Names of few bits set, or of the high half alone, or told apart by their last list alone.
                    int element = random.Next(distinct);
                    UInt128 name = lists == 1 ? ((UInt128)(uint)element << (batch * 40)) : 7;
                    UInt128 second = lists == 2 ? (UInt128)element << 64 : 9;
                    UInt128 third = lists == 3 ? (UInt128)element << 32 : 11;
                    int slot = met.Slot(name, second, third, out bool known);
                    if (known)
                    {
                        found++;
                        Assert.Equal(((ulong)element * 3, numbers[element]), met.At(slot));
                        continue;
                    }

                    int number = numbers.TryGetValue(element, out int was) ? was : (batch << 20) + numbers.Count;
                    numbers[element] = number;
                    met.Set(slot, (ulong)element * 3, number);
                }

                // Few elements are each numbered once, but for those met again as the table grew; many are not all held.
                Assert.True(found >= (distinct <= 10_000 ? 160_000 : 1), $"Only {found} of 200,000 were found in batch {batch}.");
            }
        }
        finally
        {
            met.Release();
        }
    }

    [Fact]
    public void ABatchOfElementsMetOnceEachStopsLooking()
    {
        MetElements met = new MetElements(1);
        try
        {
            met.Next();
            int held = 0;
            for (int i = 0; i < 100_000; i++)
            {
                int slot = met.Slot((UInt128)(uint)i << 17, 0, 0, out bool known);
                Assert.False(known);
                held += slot >= 0 ? 1 : 0;
                met.Set(slot, 0, i);
            }

            Assert.InRange(held, 1, 6_000);

            // The next batch is judged on its own.
            met.Next();
            Assert.True(met.Slot(1, 0, 0, out _) >= 0);
        }
        finally
        {
            met.Release();
        }
    }

    [Fact]
    public void ANumberGivenLaterReplacesThePlaceItStoodFor()
    {
        MetElements met = new MetElements(1);
        try
        {
            met.Next();
            int slot = met.Slot(5, 0, 0, out _);
            met.Set(slot, 77, ~3);
            met.Renumber(slot, ~2, 40);
            Assert.Equal((77UL, ~3), met.At(slot));
            met.Renumber(slot, ~3, 41);
            Assert.Equal(slot, met.Slot(5, 0, 0, out bool known));
            Assert.True(known);
            Assert.Equal((77UL, 41), met.At(slot));
            met.Renumber(-1, 41, 42);
            Assert.Equal((77UL, 41), met.At(slot));
        }
        finally
        {
            met.Release();
        }
    }
}
