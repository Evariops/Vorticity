using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.File;
using Vorticity.Keys;
using Xunit;

namespace Vorticity.Tests.Keys;

/// <summary>
/// A float column a writer sorted that holds NaN, as a dataset's object may under a float key: no zone's bounds tell of them,
/// the negative ones come before every value and the positive after, and every seek and rank lands where that order says.
/// </summary>
public sealed partial class RowOrderNaNTests
{
    private static readonly double Negative = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8_0000_0000_0000));
    private static readonly double Positive = BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_0000);

    [VortexRecord]
    public partial record struct Measure(double Value);

    [Theory]
    [InlineData(0, 3_000, 0)]
    [InlineData(700, 2_300, 900)]
    [InlineData(1_024, 1_024, 1_024)]
    [InlineData(1_500, 20, 1_500)]
    [InlineData(5, 4, 2_000)]
    [InlineData(2_000, 2, 0)]
    public async Task EverySeekLandsWhereTheOrderPutsANaN(int negative, int values, int positive)
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-nan-{Guid.NewGuid():N}.vortex");
        try
        {
            // Every value on two rows, over zones of 512 rows.
            double[] rows = [.. Enumerable.Repeat(Negative, negative), .. Enumerable.Range(0, values).Select(i => (double)(i / 2)), .. Enumerable.Repeat(Positive, positive)];
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Measure>(path, new VortexWriteOptions { RowBlockSize = 512 }))
            {
                await writer.WriteAsync<Measure>(rows.Select(v => new Measure(v)).ToArray(), ct);
                await writer.CompleteAsync(ct);
            }

            foreach (bool verify in (bool[])[false, true])
            {
                VortexOpenOptions options = new VortexOpenOptions { Read = new VortexReadOptions { VerifyStatistics = verify } };
                await using VortexFile file = await VortexFile.OpenAsync(path, options, ct);
                await using KeyCursor cursor = await file.Keys("Value").InRowOrder().OpenAsync(ct);
                Assert.Equal(rows.Length, cursor.EntryCount);
                foreach (double sought in (double[])[Negative, double.NegativeInfinity, -1, 0, 0.5, 9, 255, 256, 511.5, values / 2, 1e9, double.PositiveInfinity, Positive])
                {
                    FilterLiteral key = FilterLiteral.From(sought);
                    int below = rows.Count(v => Order(v, sought) < 0);
                    int upTo = rows.Count(v => Order(v, sought) <= 0);
                    Assert.Equal(below, await cursor.RankAsync(key, ct));
                    Assert.Equal(upTo, await cursor.UpperRankAsync(key, ct));
                    await LandsAsync(cursor, key, SeekMode.AtOrAfter, below < rows.Length ? below : -1, ct);
                    await LandsAsync(cursor, key, SeekMode.After, upTo < rows.Length ? upTo : -1, ct);
                    await LandsAsync(cursor, key, SeekMode.AtOrBefore, upTo - 1, ct);
                    await LandsAsync(cursor, key, SeekMode.Before, below - 1, ct);
                    await LandsAsync(cursor, key, SeekMode.Exact, upTo > below ? below : -1, ct);
                    if (upTo > below)
                    {
                        Assert.Equal(upTo - below, await cursor.CountAtKeyAsync(ct));
                    }
                }
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static async Task LandsAsync(KeyCursor cursor, FilterLiteral key, SeekMode mode, int row, CancellationToken ct)
    {
        bool found = await cursor.SeekAsync(key, mode, ct);
        Assert.True(found == row >= 0, $"{mode} {key.FloatValue} found {(found ? cursor.Row : -1)}, not {row}");
        if (found)
        {
            Assert.True(cursor.Row == row, $"{mode} {key.FloatValue} landed on row {cursor.Row}, not {row}");
        }
    }

    /// <summary>The total order of the values here, none a negative zero: a NaN at the end its sign says.</summary>
    private static int Order(double left, double right) => Place(left).CompareTo(Place(right)) is var place and not 0 ? place : double.IsNaN(left) ? 0 : left.CompareTo(right);

    private static int Place(double value) => !double.IsNaN(value) ? 0 : double.IsNegative(value) ? -1 : 1;
}
