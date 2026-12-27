using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Vorticity.Scanning;
using Vorticity.Types.Numerics;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>
/// A decimal column's zones and its file's statistics state the bounds of its values, of whatever width it stores them:
/// what a filter prunes by, a count proves by and an extreme is read from. A value past 64 bits leaves its zone and its
/// file without bounds, and every answer is the rows' own all the same.
/// </summary>
public sealed partial class DecimalBoundsTests
{
    private const int Rows = 24_000;

    private const int Block = 1_024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ABoundedDecimalPrunesAndAnswersFromItsStatistics()
    {
        Price[] rows = Prices(Rows, wide: false);
        string path = await WriteAsync(rows);
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            decimal limit = rows[Block * 2].Climbing;
            ScanPlan plan = await file.Scan<Price>().Where(r => r.Climbing < limit).ExplainAsync(analyze: true, Ct);
            Assert.InRange(plan.LiveBlocks, 1, 4);
            Assert.InRange(plan.Blocks, Rows / Block, int.MaxValue);

            AssertStates(file, "Digit", rows.Min(r => r.Digit), rows.Max(r => r.Digit));
            AssertStates(file, "Tiny", rows.Min(r => r.Tiny), rows.Max(r => r.Tiny));
            AssertStates(file, "Maybe", rows.Min(r => r.Maybe), rows.Max(r => r.Maybe));
            AssertStates(file, "Climbing", rows.Min(r => r.Climbing), rows.Max(r => r.Climbing));
            AssertStates(file, "Wide", rows.Min(r => r.Wide), rows.Max(r => r.Wide));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 9_000)]
    [InlineData(true, 9_000)]
    [InlineData(true, Block * 8)]
    public async Task EveryAnswerIsTheRowsOwn(bool wide, int appendedFrom)
    {
        Price[] rows = Prices(Rows, wide);
        string path = await WriteAsync(appendedFrom == 0 ? rows : rows[..appendedFrom]);
        try
        {
            if (appendedFrom != 0)
            {
                await using VortexFileWriter writer = await VortexFileWriter.AppendAsync(path, cancellationToken: Ct);
                await writer.WriteAsync<Price>(rows[appendedFrom..], Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Assert.Equal(!wide, Statistics(file, "Wide").TryGetMax(out decimal _));
            Assert.Equal(!wide, Statistics(file, "Vast").TryGetMin(out VortexDecimal _));
            await AssertAnswersAsync(rows, () => file.Scan<Price>());
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // The wide values are all in the rows appended, or all in the rows there before: neither half's bounds are the file's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HalfAFilesBoundsAreNotTheFiles(bool wideFirst)
    {
        Price[] narrow = Prices(5_000, wide: false);
        Price[] wide = Prices(5_000, wide: true);
        Price[] first = wideFirst ? wide : narrow;
        Price[] second = wideFirst ? narrow : wide;
        string path = await WriteAsync(first);
        try
        {
            await using (VortexFileWriter writer = await VortexFileWriter.AppendAsync(path, cancellationToken: Ct))
            {
                await writer.WriteAsync<Price>(second, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Assert.False(Statistics(file, "Wide").TryGetMin(out decimal _));
            Assert.False(Statistics(file, "Wide").TryGetMax(out decimal _));
            Assert.True(Statistics(file, "Climbing").TryGetMax(out decimal _));
            await AssertAnswersAsync([.. first, .. second], () => file.Scan<Price>());
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADatasetsAnswersAreTheRowsOwn(bool wide)
    {
        Price[] rows = Prices(Rows, wide);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Price.Schema, new DatasetOptions(), Ct);
        foreach (Price[] part in rows.Chunk(7_000))
        {
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Price>(part, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        await AssertAnswersAsync(rows, () => dataset.Scan<Price>());
    }

    [Theory]
    [InlineData((byte)1, 0L, 0L, (byte)DecimalStorageType.I8)]
    [InlineData((byte)2, -128L, 127L, (byte)DecimalStorageType.I8)]
    [InlineData((byte)2, -129L, 0L, (byte)DecimalStorageType.I16)]
    [InlineData((byte)4, 0L, 32_768L, (byte)DecimalStorageType.I32)]
    [InlineData((byte)4, 0L, long.MaxValue, (byte)DecimalStorageType.I64)]
    [InlineData((byte)38, long.MinValue, long.MaxValue, (byte)DecimalStorageType.I128)]
    [InlineData((byte)76, 1L, 2L, (byte)DecimalStorageType.I256)]
    public void ABoundIsStoredAsItsColumnIsOrWiderWhereItDoesNotFit(byte precision, long min, long max, byte expected)
    {
        DecimalStorageType storage = DecimalStorage.ForBounds(precision, min, max);
        Assert.Equal((DecimalStorageType)expected, storage);
        Span<byte> bytes = stackalloc byte[DecimalStorage.ByteWidth(storage)];
        Span<byte> whole = stackalloc byte[Int256.ByteCount];
        foreach (long value in new[] { min, max })
        {
            DecimalStorage.WriteLittleEndian(bytes, value);
            whole.Fill((byte)((sbyte)bytes[^1] >> 7));
            bytes.CopyTo(whole);
            Assert.True(Int256.FromLittleEndianBytes(whole).TryToInt64(out long read));
            Assert.Equal(value, read);
        }
    }

    private static FieldStatistics Statistics(VortexFile file, string column) =>
        file.Statistics[Array.IndexOf(["Shop", "Digit", "Tiny", "Maybe", "Climbing", "Wide", "Vast"], column)];

    private static void AssertStates<T>(VortexFile file, string column, T min, T max)
    {
        Assert.True(Statistics(file, column).TryGetMin(out T low), column);
        Assert.True(Statistics(file, column).TryGetMax(out T high), column);
        Assert.Equal((min, max), (low, high));
    }

    /// <summary>Counts, extremes and the first rows, by every decimal column, against the rows themselves.</summary>
    private static async Task AssertAnswersAsync(Price[] rows, Func<Scan<Price>> scan)
    {
        await AssertFiltersAsync(rows.Select(r => (decimal?)r.Digit), scan, (r, limit) => r.Digit < limit, (r, limit) => r.Digit >= limit, (r, limit) => r.Digit == limit);
        await AssertFiltersAsync(rows.Select(r => (decimal?)r.Tiny), scan, (r, limit) => r.Tiny < limit, (r, limit) => r.Tiny >= limit, (r, limit) => r.Tiny == limit);
        await AssertFiltersAsync(rows.Select(r => r.Maybe), scan, (r, limit) => r.Maybe < limit, (r, limit) => r.Maybe >= limit, (r, limit) => r.Maybe == limit);
        await AssertFiltersAsync(rows.Select(r => (decimal?)r.Climbing), scan, (r, limit) => r.Climbing < limit, (r, limit) => r.Climbing >= limit, (r, limit) => r.Climbing == limit);
        await AssertFiltersAsync(rows.Select(r => (decimal?)r.Wide), scan, (r, limit) => r.Wide < limit, (r, limit) => r.Wide >= limit, (r, limit) => r.Wide == limit);

        Assert.Equal(rows.Min(r => r.Digit), await scan().MinAsync(r => r.Digit, Ct));
        Assert.Equal(rows.Max(r => r.Digit), await scan().MaxAsync(r => r.Digit, Ct));
        Assert.Equal(rows.Min(r => r.Tiny), await scan().MinAsync(r => r.Tiny, Ct));
        Assert.Equal(rows.Max(r => r.Tiny), await scan().MaxAsync(r => r.Tiny, Ct));
        Assert.Equal(rows.Min(r => r.Maybe), await scan().MinAsync(r => r.Maybe, Ct));
        Assert.Equal(rows.Max(r => r.Maybe), await scan().MaxAsync(r => r.Maybe, Ct));
        Assert.Equal(rows.Min(r => r.Climbing), await scan().MinAsync(r => r.Climbing, Ct));
        Assert.Equal(rows.Max(r => r.Climbing), await scan().MaxAsync(r => r.Climbing, Ct));
        Assert.Equal(rows.Min(r => r.Wide), await scan().MinAsync(r => r.Wide, Ct));
        Assert.Equal(rows.Max(r => r.Wide), await scan().MaxAsync(r => r.Wide, Ct));

        Assert.Equal(rows.Min(r => r.Vast), await scan().MinAsync(r => r.Vast, Ct));
        Assert.Equal(rows.Max(r => r.Vast), await scan().MaxAsync(r => r.Vast, Ct));

        // A filter on another column bounds a split by its zones and decodes the ones that may hold the extreme.
        foreach (int kept in new[] { 0, 3 })
        {
            Assert.Equal(rows.Where(r => r.Shop == kept).Min(r => r.Wide), await scan().Where(r => r.Shop == kept).MinAsync(r => r.Wide, Ct));
            Assert.Equal(rows.Where(r => r.Shop == kept).Max(r => r.Wide), await scan().Where(r => r.Shop == kept).MaxAsync(r => r.Wide, Ct));
            Assert.Equal(rows.Where(r => r.Shop == kept).Min(r => r.Maybe), await scan().Where(r => r.Shop == kept).MinAsync(r => r.Maybe, Ct));
            Assert.Equal(rows.Where(r => r.Shop == kept).Max(r => r.Climbing), await scan().Where(r => r.Shop == kept).MaxAsync(r => r.Climbing, Ct));
        }

        Dictionary<int, Extremes> groups = await scan().GroupBy(r => r.Shop)
            .Select(g => (g.Key, g.Min(r => r.Tiny), g.Max(r => r.Maybe), g.Min(r => r.Wide), g.Max(r => r.Wide), g.Sum(r => r.Climbing)))
            .As<Extremes>().ToRecordsAsync(Ct).ToDictionaryAsync(group => group.Shop, cancellationToken: Ct);
        Assert.Equal(
            rows.GroupBy(r => r.Shop).OrderBy(g => g.Key).Select(g => new Extremes(
                g.Key, g.Min(r => r.Tiny), g.Max(r => r.Maybe), g.Min(r => r.Wide), g.Max(r => r.Wide), g.Sum(r => r.Climbing))),
            groups.OrderBy(group => group.Key).Select(group => group.Value));
    }

    private static async Task AssertFiltersAsync(
        IEnumerable<decimal?> values, Func<Scan<Price>> scan, Func<Probe<Price>, decimal, Predicate> below,
        Func<Probe<Price>, decimal, Predicate> from, Func<Probe<Price>, decimal, Predicate> at)
    {
        decimal[] ordered = [.. values.OfType<decimal>().Order()];
        foreach (decimal limit in new[] { ordered[0], ordered[ordered.Length / 7], ordered[ordered.Length / 2], ordered[^40], ordered[^1] })
        {
            Assert.Equal(ordered.LongCount(value => value < limit), await scan().Where(r => below(r, limit)).CountAsync(Ct));
            Assert.Equal(ordered.LongCount(value => value >= limit), await scan().Where(r => from(r, limit)).CountAsync(Ct));
            Assert.Equal(ordered.LongCount(value => value == limit), await scan().Where(r => at(r, limit)).CountAsync(Ct));
        }
    }

    /// <summary>
    /// Rows of a decimal of every width: one that climbs, one null at times and for whole blocks, and one that passes 64
    /// bits here and there, both ways, when <paramref name="wide"/>.
    /// </summary>
    private static Price[] Prices(int count, bool wide)
    {
        Random random = new Random(count + (wide ? 1 : 0));
        Price[] rows = new Price[count];
        for (int row = 0; row < count; row++)
        {
            // Ten decimals: past 922 million, an unscaled value is past 64 bits.
            decimal amount = random.Next(-900_000_000, 900_000_000) + (random.Next(100) / 100m);
            if (wide && row / Block % 4 == 2 && random.Next(200) == 0)
            {
                amount *= 1_000_000;
            }

            rows[row] = new Price(
                random.Next(5),
                random.Next(-9, 10) / 10m,
                random.Next(-9_999, 10_000) / 100m,
                row / Block % 5 == 3 || random.Next(6) == 0 ? null : random.Next(-999_999_999, 1_000_000_000) / 100m,
                (row * 10L) + (random.Next(1_000) / 100m),
                amount,
                random.Next(4) == 0 ? null : VortexDecimal.FromInt128(
                    wide && row / Block % 6 == 1 && random.Next(300) == 0 ? (Int128)long.MinValue - random.Next(1_000) : random.NextInt64(long.MinValue, long.MaxValue), 60, 0));
        }

        return rows;
    }

    private static async Task<string> WriteAsync(Price[] rows)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "decimal-bounds");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"prices-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Price>(
            path, new VortexWriteOptions { RowBlockSize = Block, ChunkTargetBytes = 1 << 16 });
        await writer.WriteAsync<Price>(rows, Ct);
        await writer.CompleteAsync(Ct);
        return path;
    }

    [VortexRecord]
    public partial record struct Extremes(
        int Shop,
        [VortexColumn(Precision = 4, Scale = 2)] decimal Tiny,
        [VortexColumn(Precision = 9, Scale = 2)] decimal? Maybe,
        decimal Least,
        decimal Most,
        [VortexColumn(Precision = 28, Scale = 2)] decimal Total);

    [VortexRecord]
    public partial record struct Price(
        int Shop,
        [VortexColumn(Precision = 2, Scale = 1)] decimal Digit,
        [VortexColumn(Precision = 4, Scale = 2)] decimal Tiny,
        [VortexColumn(Precision = 9, Scale = 2)] decimal? Maybe,
        [VortexColumn(Precision = 18, Scale = 2)] decimal Climbing,
        [VortexColumn(Precision = 28, Scale = 10)] decimal Wide,
        [VortexColumn(Precision = 60, Scale = 0)] VortexDecimal? Vast);
}
