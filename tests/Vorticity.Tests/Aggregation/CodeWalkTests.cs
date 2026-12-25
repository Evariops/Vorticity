using System;
using System.Collections.Generic;
using System.Linq;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>The rows of a block of codes given their codes' groups eight at a time, against a row at a time.</summary>
public sealed class CodeWalkTests
{
    // Two batches of one dictionary, the first with no code met: every selected row has the group a row at a time gives it,
    // the groups made in the rows' order, over blocks shorter than a step, of a few steps, and long, with and without nulls
    // whose codes lie past the dictionary, and a selection of all, many, few or no rows.
    [Theory]
    [InlineData(3)]
    [InlineData(200)]
    [InlineData(5_000)]
    public void EveryRowHasTheGroupOfItsCode(int entries)
    {
        Random random = new Random(entries);
        foreach (int rows in (int[])[0, 1, 7, 8, 9, 63, 64, 65, 200, 1_000, 8_192])
        {
            foreach (double nulls in (double[])[0, 0.1, 1])
            {
                foreach (double selected in (double[])[1, 0.9, 0.05, 0])
                {
                    int[] groupsOfCodes = [.. Enumerable.Repeat(-1, entries)];
                    List<int> made = [];
                    int nullGroup = -1;
                    Dictionary<int, int> expected = [];
                    for (int batch = 0; batch < 2; batch++)
                    {
                        bool[] present = [.. Enumerable.Range(0, rows).Select(_ => random.NextDouble() >= nulls)];
                        bool[] taken = [.. Enumerable.Range(0, rows).Select(_ => random.NextDouble() < selected)];
                        uint[] codes = [.. present.Select(valid => valid ? (uint)random.Next(entries) : uint.MaxValue)];
                        Block<int> rowGroups = Blocks.Allocate<int>(Math.Max(rows, 1));
                        ReadOnlySpan<ulong> validity = nulls == 0 ? [] : Words(present);
                        ReadOnlySpan<ulong> selection = selected == 1 ? [] : Words(taken);
                        CodeWalk walk = new CodeWalk(codes, groupsOfCodes, validity, selection, rows, rowGroups);
                        int past = 0;
                        while (walk.Next(nullGroup, out int start, out int end))
                        {
                            Assert.InRange(start, past, rows - 1);
                            Assert.InRange(end, start + 1, rows);
                            past = end;
                            for (int row = start; row < end; row++)
                            {
                                if (!taken[row])
                                {
                                    continue;
                                }

                                ref int group = ref nullGroup;
                                if (present[row])
                                {
                                    group = ref groupsOfCodes[codes[row]];
                                }

                                if (group < 0)
                                {
                                    group = made.Count;
                                    made.Add(present[row] ? (int)codes[row] : -1);
                                }

                                rowGroups[row] = group;
                            }
                        }

                        for (int row = 0; row < rows; row++)
                        {
                            if (taken[row])
                            {
                                int key = present[row] ? (int)codes[row] : -1;
                                expected.TryAdd(key, expected.Count);
                                Assert.Equal(expected[key], rowGroups[row]);
                            }
                        }

                        Blocks.Return(rowGroups);
                    }

                    Assert.Equal(expected.Keys, made);
                }
            }
        }
    }

    private static ulong[] Words(bool[] bits)
    {
        ulong[] words = new ulong[(bits.Length + 63) / 64];
        for (int i = 0; i < bits.Length; i++)
        {
            words[i / 64] |= bits[i] ? 1UL << (i % 64) : 0;
        }

        return words;
    }
}
