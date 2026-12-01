using System;
using System.Collections.Generic;
using Xunit;

namespace Vorticity.Tests.Scan;

/// <summary>A stream batch's rows a take does not ask for, left out as a row at a time leaves them out.</summary>
public sealed class StreamTakeTests
{
    [Fact]
    public void LeavesOutTheRowsATakeDoesNotAskFor()
    {
        Random random = new(367);
        foreach (int rows in (int[])[1, 7, 300, 8_192])
        {
            foreach (int every in (int[])[1, 2, 16, 1_000_000])
            {
                const long start = 5_000;
                List<long> taken = [];
                for (int row = 0; row < rows; row++)
                {
                    if (random.Next(every) == 0)
                    {
                        taken.Add(start + row);
                    }
                }

                byte[] states = new byte[rows];
                for (int row = 0; row < rows; row++)
                {
                    states[row] = (byte)random.Next(1, 3);
                }

                byte[] expected = (byte[])states.Clone();
                HashSet<long> asked = [.. taken];
                for (int row = 0; row < rows; row++)
                {
                    if (!asked.Contains(start + row))
                    {
                        expected[row] = 0;
                    }
                }

                StreamScanSource.LeaveOutUntaken(states, taken.ToArray(), start);
                Assert.Equal(expected, states);
            }
        }
    }
}
