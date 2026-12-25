using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Parquet;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Types.Numerics;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// A decimal of at most eighteen digits is aggregated as the 64-bit integer its unscaled value is, whatever
/// width a block stores it in: the values a block of every width gives, the state its statistics choose, and
/// the answers against the rows themselves, as a measure, as a key and as a part of one.
/// </summary>
public sealed partial class ShortDecimalTests
{
    private const int Rows = 40_000;

    private static readonly int[] Lengths = [0, 1, 7, 8, 9, 15, 16, 17, 31, 33, 64, 300];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData((byte)DecimalStorageType.I8, 2)]
    [InlineData((byte)DecimalStorageType.I16, 4)]
    [InlineData((byte)DecimalStorageType.I32, 9)]
    [InlineData((byte)DecimalStorageType.I64, 18)]
    [InlineData((byte)DecimalStorageType.I128, 18)]
    public void ABlockOfAnyWidthReadsAsItsUnscaledValues(byte stored, int digits)
    {
        DecimalStorageType storage = (DecimalStorageType)stored;
        long most = (long)Math.Pow(10, digits) - 1;
        Random random = new Random(digits);
        CanonicalArena arena = new CanonicalArena();
        ScratchBlock<long> scratch = default;
        foreach (int length in Lengths)
        {
            foreach (bool nulls in new[] { false, true })
            {
                arena.Reset();
                Int128[] values = new Int128[length];
                bool[] valid = new bool[length];
                for (int i = 0; i < length; i++)
                {
                    valid[i] = !nulls || random.Next(5) != 0;
                    values[i] = i == 0 ? -most : i == 1 ? most : random.NextInt64(-most, most + 1);

                    // What lies under a null is anything the width holds, past 64 bits in a wider block.
                    if (!valid[i] && storage == DecimalStorageType.I128)
                    {
                        values[i] = Int128.MaxValue - i;
                    }
                }

                int node = Decimals(arena, values, valid, nulls, storage, 18);
                ReadOnlySpan<long> read = FixedReader.Values(arena, node, StorageKind.ShortDecimal, ref scratch, out ReadOnlySpan<ulong> validity);

                Assert.Equal(length, read.Length);
                Assert.Equal(storage != DecimalStorageType.I64, FixedReader.Widens(arena, node, StorageKind.ShortDecimal));
                for (int i = 0; i < length; i++)
                {
                    Assert.Equal(valid[i], StorageValues.IsValid(validity, i));
                    if (valid[i])
                    {
                        Assert.Equal(values[i], read[i]);
                    }
                }
            }
        }

        Scratch.Return(ref scratch);
    }

    [Fact]
    public void AValuePast64BitsIsRefused()
    {
        CanonicalArena arena = new CanonicalArena();
        foreach (Int128 past in new[] { (Int128)long.MaxValue + 1, (Int128)long.MinValue - 1, Int128.MaxValue })
        {
            arena.Reset();
            int node = Decimals(arena, [1, 2, past, 4], [true, true, true, true], nullable: false, DecimalStorageType.I128, 18);
            Assert.Throws<VortexFormatException>(() =>
            {
                ScratchBlock<long> scratch = default;
                FixedReader.Values(arena, node, StorageKind.ShortDecimal, ref scratch, out _);
            });

            byte[] element = new byte[16];
            MemoryMarshal.Write(element, past);
            int constant = arena.AddConstant(new DTypeArena().Decimal(18, 2, Nullability.NonNullable), 3, Validity.NonNullable, element);
            Assert.Throws<VortexFormatException>(() => FixedReader.Constant<long>(arena, constant, StorageKind.ShortDecimal));
        }
    }

    // A total alone, a count beside it for a mean: in 128 bits whatever the statistics say of the values.
    [Fact]
    public async Task ATotalIsKeptIn128Bits()
    {
        string path = await WriteParquetAsync(Trades());
        try
        {
            await using ParquetFile file = await VortexSession.Default.OpenParquetAsync(path, null, Ct);
            RecordBinding binding = file.Scan<Trade>().Binding;
            IAggregateNode price = (IAggregateNode)Aggregators.Sum<decimal>(Aggregators.Input(binding, (Probe<Trade> r) => r.Price)).Node;
            foreach (ScanSource? source in new[] { file.Source, null })
            {
                Assert.IsType<FixedSlot<long, Int128, SignedTotal<long>, decimal>>(price.Create(source, meanRead: false));
                Assert.IsType<FixedSlot<long, SumState<Int128>, SignedSum<long>, decimal>>(price.Create(source, meanRead: true));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// A file whose footer gives every column's largest price as one unit, the rows holding eighteen digits: the totals pass 64
    /// bits though the bounds times the rows do not, and they are the rows' all the same, alone and by a key the statistics lie of too.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task StatisticsThatUnderstateTheValuesLeaveTheTotalsExact(int degree)
    {
        const long Unscaled = 987_654_321_012_345_678;
        Priced[] rows = [.. Enumerable.Range(0, 40_000).Select(row => new Priced(row % 3, Unscaled / 100m))];
        string path = Path.Combine(AppContext.BaseDirectory, "short-decimal", $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.parquet");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using (ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter<Priced>(path, new ParquetWriteOptions { RowGroupRows = 16_384 }))
        {
            await writer.WriteAsync<Priced>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        try
        {
            byte[] bytes = await System.IO.File.ReadAllBytesAsync(path, Ct);
            int footer = bytes.Length - 8 - System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(bytes.Length - 8));
            int understated = Understate(bytes.AsSpan(footer, bytes.Length - 8 - footer), Unscaled);
            Assert.True(understated >= 4, $"{understated} bounds found in the footer");
            await System.IO.File.WriteAllBytesAsync(path, bytes, Ct);

            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using ParquetFile file = await session.OpenParquetAsync(path, null, Ct);
            ColumnShape shape = Aggregators.Input(file.Scan<Priced>().Binding, (Probe<Priced> r) => r.Price);
            Assert.True(file.Source.Statistics!.TryBounds(shape.Column.FieldPath, out _, out Vorticity.Expressions.FilterLiteral most));
            Assert.Equal(1, (long)most.SignedValue);

            Assert.Equal(rows.Sum(r => r.Price), await file.Scan<Priced>().SumAsync(r => r.Price, Ct));
            List<decimal> byShop = await file.Scan<Priced>().GroupBy(r => r.Shop).Select(g => g.Sum(r => r.Price)).ToListAsync(Ct);
            Assert.Equal(rows.GroupBy(r => r.Shop).Select(g => g.Sum(r => r.Price)).Order(), byShop.Order());
            List<decimal> byPrice = await file.Scan<Priced>().GroupBy(r => r.Price).Select(g => g.Sum(r => r.Price)).ToListAsync(Ct);
            Assert.Equal([rows.Sum(r => r.Price)], byPrice);
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        static int Understate(Span<byte> footer, long value)
        {
            // The value as either byte order writes it; its bounds, one unit in its place.
            byte[] little = new byte[8];
            byte[] big = new byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(little, value);
            System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(big, value);
            int found = 0;
            for (int i = 0; i + 8 <= footer.Length; i++)
            {
                Span<byte> at = footer.Slice(i, 8);
                if (at.SequenceEqual(little))
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(at, 1);
                    found++;
                }
                else if (at.SequenceEqual(big))
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(at, 1);
                    found++;
                }
            }

            return found;
        }
    }

    [VortexRecord]
    public partial record struct Priced(int Shop, [VortexColumn(Precision = 18, Scale = 2)] decimal Price);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AMeasureOfEveryWidthAggregatesAsTheRowsDo(int degree)
    {
        Trade[] rows = Trades();
        string path = await WriteAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Dictionary<int, Totals> read = [];
            await foreach (Totals totals in file.Scan<Trade>()
                .Where(r => r.Shop != 3)
                .GroupBy(r => r.Shop)
                .Select(g => (
                    g.Key, g.Sum(r => r.Tip), g.Sum(r => r.Tax), g.Sum(r => r.Price), g.Sum(r => r.Wide), g.Sum(r => r.Maybe),
                    g.Average(r => r.Price), g.Average(r => r.Maybe), g.Min(r => r.Wide), g.Max(r => r.Maybe), g.CountDistinct(r => r.Tax),
                    g.CountDistinct(r => r.Maybe), g.StandardDeviation(r => r.Price)))
                .As<Totals>()
                .ToRecordsAsync(Ct))
            {
                read.Add(totals.Shop, totals);
            }

            Dictionary<int, Trade[]> groups = rows.Where(r => r.Shop != 3).GroupBy(r => r.Shop).ToDictionary(g => g.Key, g => g.ToArray());
            Assert.Equal(groups.Count, read.Count);
            foreach ((int shop, Trade[] group) in groups)
            {
                Totals totals = read[shop];
                decimal[] maybe = [.. group.Where(r => r.Maybe is not null).Select(r => r.Maybe!.Value)];
                Assert.Equal(group.Sum(r => r.Tip), totals.Tip);
                Assert.Equal(group.Sum(r => r.Tax), totals.Tax);
                Assert.Equal(group.Sum(r => r.Price), totals.Price);
                Assert.Equal(group.Sum(r => r.Wide), totals.Wide);
                Assert.Equal(maybe.Sum(), totals.Maybe);
                Assert.Equal((double)(group.Sum(r => r.Price) * 100) / 100 / group.Length, totals.MeanPrice!.Value, 9);
                Assert.Equal(maybe.Length == 0, totals.MeanMaybe is null);
                Assert.Equal(maybe.Length == 0 ? 0 : (double)maybe.Average(), totals.MeanMaybe ?? 0, 9);
                Assert.Equal(group.Min(r => r.Wide), totals.LeastWide);
                Assert.Equal(maybe.Length == 0 ? null : maybe.Max(), totals.MostMaybe);
                Assert.Equal(group.Select(r => r.Tax).Distinct().Count(), totals.Taxes);
                Assert.Equal(maybe.Distinct().Count(), totals.Maybes);
                double mean = (double)group.Average(r => r.Price);
                Assert.Equal(Math.Sqrt(group.Sum(r => ((double)r.Price - mean) * ((double)r.Price - mean)) / (group.Length - 1)), totals.Deviation!.Value, 6);
            }

            Assert.Equal(rows.Sum(r => r.Price), await file.Scan<Trade>().Where(r => r.Shop >= 0).SumAsync(r => r.Price, Ct));
            Assert.Equal(rows.Where(r => r.Shop == 5).Sum(r => r.Tax), await file.Scan<Trade>().Where(r => r.Shop == 5).SumAsync(r => r.Tax, Ct));
            Assert.Equal(rows.Max(r => r.Tip), await file.Scan<Trade>().Where(r => r.Shop >= 0).MaxAsync(r => r.Tip, Ct));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AKeyOfEveryWidthGroupsAsTheRowsDo(int degree)
    {
        Trade[] rows = Trades();
        string path = await WriteAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Dictionary<decimal, long> taxes = [];
            await foreach (TaxCount count in file.Scan<Trade>().GroupBy(r => r.Tax).Select(g => (g.Key, g.Count())).As<TaxCount>().ToRecordsAsync(Ct))
            {
                taxes.Add(count.Tax, count.Rows);
            }

            Assert.Equal(rows.GroupBy(r => r.Tax).ToDictionary(g => g.Key, g => (long)g.Count()), taxes);

            List<(decimal? Maybe, long Rows)> maybes = [];
            await foreach (MaybeCount count in file.Scan<Trade>().GroupBy(r => r.Maybe).OrderBy(g => g.Key).Select(g => (g.Key, g.Count())).As<MaybeCount>().ToRecordsAsync(Ct))
            {
                maybes.Add((count.Maybe, count.Rows));
            }

            Assert.Equal(rows.GroupBy(r => r.Maybe).ToDictionary(g => (g.Key, 0), g => (long)g.Count()), maybes.ToDictionary(m => (m.Maybe, 0), m => m.Rows));
            decimal[] ordered = [.. maybes.Where(m => m.Maybe is not null).Select(m => m.Maybe!.Value)];
            Assert.Equal(ordered.Order(), ordered);

            Dictionary<(decimal, decimal, int), long> tuples = [];
            await foreach (TupleCount count in file.Scan<Trade>().GroupBy(r => (r.Tip, r.Tax, r.Shop)).Select(g => (g.Key.Tip, g.Key.Tax, g.Key.Shop, g.Count())).As<TupleCount>().ToRecordsAsync(Ct))
            {
                tuples.Add((count.Tip, count.Tax, count.Shop), count.Rows);
            }

            Assert.Equal(rows.GroupBy(r => (r.Tip, r.Tax, r.Shop)).ToDictionary(g => g.Key, g => (long)g.Count()), tuples);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // A key read into a column of more digits than its own, alone and among the parts of a tuple: the same numbers.
    [Fact]
    public async Task AKeyOfAWiderColumnIsTheSameNumber()
    {
        Trade[] rows = Trades();
        string path = await WriteAsync(rows);
        try
        {
            await using VortexFile file = await VortexFile.OpenAsync(path, Ct);
            Dictionary<decimal, long> taxes = [];
            await foreach (WideCount count in file.Scan<Trade>().GroupBy(r => r.Tax).Select(g => (g.Key, g.Count())).As<WideCount>().ToRecordsAsync(Ct))
            {
                taxes.Add(count.Key, count.Rows);
            }

            Assert.Equal(rows.GroupBy(r => r.Tax).ToDictionary(g => g.Key, g => (long)g.Count()), taxes);

            Dictionary<(decimal, int), long> pairs = [];
            await foreach (WidePair pair in file.Scan<Trade>().GroupBy(r => (r.Tip, r.Shop)).Select(g => (g.Key.Tip, g.Key.Shop, g.Count())).As<WidePair>().ToRecordsAsync(Ct))
            {
                pairs.Add((pair.Tip, pair.Shop), pair.Rows);
            }

            Assert.Equal(rows.GroupBy(r => (r.Tip, r.Shop)).ToDictionary(g => g.Key, g => (long)g.Count()), pairs);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // The statistics bound a decimal key by its unscaled values, which number its groups in a table of them: the same
    // groups as from the rows, on one lane and on several.
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task TheStatisticsBoundADecimalKey(int degree)
    {
        Trade[] rows = Trades();
        string path = await WriteParquetAsync(rows);
        try
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using ParquetFile file = await session.OpenParquetAsync(path, null, Ct);
            ScanSource source = file.Source;
            RecordBinding binding = file.Scan<Trade>().Binding;
            ColumnShape tax = Aggregators.Input(binding, (Probe<Trade> r) => r.Tax);
            KeyBounds? bounds = AggregationEngine.Bounds(source, tax);
            Assert.Equal(new KeyBounds((long)(rows.Min(r => r.Tax) * 100), (long)(rows.Max(r => r.Tax) * 100)), bounds);

            Dictionary<decimal, long> taxes = [];
            await foreach (TaxCount count in file.Scan<Trade>().GroupBy(r => r.Tax).Select(g => (g.Key, g.Count())).As<TaxCount>().ToRecordsAsync(Ct))
            {
                taxes.Add(count.Tax, count.Rows);
            }

            Assert.Equal(rows.GroupBy(r => r.Tax).ToDictionary(g => g.Key, g => (long)g.Count()), taxes);
            Assert.Equal(rows.Sum(r => r.Price), await file.Scan<Trade>().Where(r => r.Shop >= 0).SumAsync(r => r.Price, Ct));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static int Decimals(CanonicalArena arena, Int128[] values, bool[] valid, bool nullable, DecimalStorageType storage, byte precision)
    {
        int width = DecimalStorage.ByteWidth(storage);
        VortexBuffer buffer = arena.Allocate(values.Length * width, width, out Span<byte> bytes);
        Span<byte> whole = stackalloc byte[16];
        for (int i = 0; i < values.Length; i++)
        {
            MemoryMarshal.Write(whole, values[i]);
            whole[..width].CopyTo(bytes[(i * width)..]);
        }

        DType type = new DTypeArena().Decimal(precision, 2, nullable ? Nullability.Nullable : Nullability.NonNullable);
        Validity validity = Validity.NonNullable;
        if (nullable)
        {
            VortexBuffer bits = arena.Allocate((values.Length + 63) / 64 * 8, 8, out Span<byte> words);
            words.Clear();
            for (int i = 0; i < valid.Length; i++)
            {
                words[i >> 3] |= (byte)(valid[i] ? 1 << (i & 7) : 0);
            }

            validity = Validity.Bitmap(arena.AddBool(new DTypeArena().Bool(Nullability.NonNullable), values.Length, Validity.NonNullable, bits, 0));
        }

        return arena.AddDecimal(type, values.Length, validity, storage, precision, 2, buffer);
    }

    /// <summary>Forty shops of trades in no order, decimals of each width among them, both signs, one null in six, the last shop's all null.</summary>
    private static Trade[] Trades()
    {
        Random random = new Random(18);
        Trade[] rows = new Trade[Rows];
        for (int row = 0; row < Rows; row++)
        {
            int shop = random.Next(40);
            rows[row] = new Trade(
                shop,
                random.Next(-99, 100) / 10m,
                random.Next(-9_999, 10_000) / 100m,
                random.Next(-2_000_000, 100_000_000) / 100m,
                random.NextInt64(900_000_000_000_000_000, 999_999_999_999_999_999) / 10_000m * (shop % 2 == 0 ? 1 : -1),
                shop == 39 || random.Next(6) == 0 ? null : random.Next(5_000) / 100m);
        }

        return rows;
    }

    private static async Task<string> WriteAsync(Trade[] rows)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "short-decimals");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"trades-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Trade>(path, new VortexWriteOptions { RowBlockSize = 8_192, ChunkTargetBytes = 1 << 16 }))
        {
            await writer.WriteAsync<Trade>(rows, Ct);
            await writer.CompleteAsync(Ct);
        }

        return path;
    }

    /// <summary>The same trades in Parquet.</summary>
    private static async Task<string> WriteParquetAsync(Trade[] rows)
    {
        string vortex = await WriteAsync(rows);
        try
        {
            string path = Path.ChangeExtension(vortex, ".parquet");
            await using VortexFile file = await VortexFile.OpenAsync(vortex, Ct);
            await using ParquetFileWriter writer = VortexSession.Default.CreateParquetWriter(path, file.Schema);
            await writer.WriteAsync(file.Scan<Trade>(), Ct);
            await writer.CompleteAsync(Ct);
            return path;
        }
        finally
        {
            System.IO.File.Delete(vortex);
        }
    }

    [VortexRecord]
    public partial record struct Trade(
        int Shop,
        [VortexColumn(Precision = 2, Scale = 1)] decimal Tip,
        [VortexColumn(Precision = 4, Scale = 2)] decimal Tax,
        [VortexColumn(Precision = 12, Scale = 2)] decimal Price,
        [VortexColumn(Precision = 18, Scale = 4)] decimal Wide,
        [VortexColumn(Precision = 9, Scale = 2)] decimal? Maybe);

    [VortexRecord]
    public partial record struct Totals(
        int Shop, decimal Tip, decimal Tax, decimal Price, decimal Wide, decimal Maybe, double? MeanPrice, double? MeanMaybe,
        decimal LeastWide, decimal? MostMaybe, long Taxes, long Maybes, double? Deviation);

    [VortexRecord]
    public partial record struct TaxCount([VortexColumn(Precision = 4, Scale = 2)] decimal Tax, long Rows);

    [VortexRecord]
    public partial record struct MaybeCount([VortexColumn(Precision = 9, Scale = 2)] decimal? Maybe, long Rows);

    [VortexRecord]
    public partial record struct WideCount(decimal Key, long Rows);

    [VortexRecord]
    public partial record struct WidePair(decimal Tip, int Shop, long Rows);

    [VortexRecord]
    public partial record struct TupleCount(
        [VortexColumn(Precision = 2, Scale = 1)] decimal Tip, [VortexColumn(Precision = 4, Scale = 2)] decimal Tax, int Shop, long Rows);
}
