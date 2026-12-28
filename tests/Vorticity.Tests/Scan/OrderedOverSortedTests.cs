// A key-ordered read of a sorted column takes a few windows, then goes on as a scan in file order, or from the last split,
// on every lane: the rows, their ties and its nulls as LINQ orders them, whatever the filter, the batch and the lanes; a
// read that stops early asking for little past its stop, and one that goes on for several splits at once.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.File;
using Vorticity.IO;
using Vorticity.Keys;
using Vorticity.Scanning;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed partial class OrderedOverSortedTests
{
    private const int Rows = 20_000;
    private const int Block = 64;

    /// <summary>The leading rows whose key is null.</summary>
    private const int Nulls = 900;

    /// <summary>A sorted key whose values come three times each, its nulls first, the row, and two columns in no order.</summary>
    [VortexRecord]
    public partial record struct Row(long? Key, long At, int Group, string Text);

    private static readonly Row[] All = Written();

    /// <summary>The rows, their texts long and at random: a block of them more than a read of the blocks before it takes along.</summary>
    private static Row[] Written()
    {
        Random random = new Random(3);
        byte[] text = new byte[120];
        Row[] rows = new Row[Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            random.NextBytes(text);
            rows[i] = new Row(i < Nulls ? null : (i - Nulls) / 3 * 2, i, (int)(i * 7919L % 97), Convert.ToBase64String(text));
        }

        return rows;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Filters, each with the rows it keeps: none, on the key, off it, on both, and one that keeps little.</summary>
    private static IEnumerable<(VortexExpr? Filter, Func<Row, bool> Keeps)> Filters()
    {
        yield return (null, _ => true);
        yield return (Compared(nameof(Row.Key), ComparisonOp.Greater, 700), r => r.Key > 700);
        yield return (Compared(nameof(Row.Key), ComparisonOp.LessOrEqual, 9_000), r => r.Key <= 9_000);
        yield return (
            Expr.And(Compared(nameof(Row.Key), ComparisonOp.Greater, 301), Compared(nameof(Row.Key), ComparisonOp.Less, 11_111)),
            r => r.Key is > 301 and < 11_111);

        // Two ranges of the key, each longer than the windows a walk takes first.
        yield return (
            Expr.Or(Compared(nameof(Row.Key), ComparisonOp.Less, 5_000), Compared(nameof(Row.Key), ComparisonOp.GreaterOrEqual, 8_001)),
            r => r.Key is < 5_000 or >= 8_001);
        yield return (Compared(nameof(Row.Group), ComparisonOp.Less, 5), r => r.Group < 5);
        yield return (
            Expr.And(Compared(nameof(Row.Key), ComparisonOp.Greater, 2_000), Compared(nameof(Row.Group), ComparisonOp.Equal, 3)),
            r => r.Key > 2_000 && r.Group == 3);
        yield return (
            Expr.In(Expr.Field(nameof(Row.Key)), [.. ((long[])[10, 11, 4_000, 4_002, 12_000]).Select(FilterLiteral.From)]),
            r => r.Key is 10 or 4_000 or 4_002 or 12_000);
        yield return (Ends, r => r.At is < 6_000 or >= 15_000);
        yield return (Compared(nameof(Row.Key), ComparisonOp.Greater, 1_000_000), _ => false);
    }

    /// <summary>The rows of the file's first and last blocks, those between which a zone map prunes.</summary>
    private static VortexExpr Ends =>
        Expr.Or(Compared(nameof(Row.At), ComparisonOp.Less, 6_000), Compared(nameof(Row.At), ComparisonOp.GreaterOrEqual, 15_000));

    private static VortexExpr Compared(string column, ComparisonOp op, long value) => new ComparisonExpr(Expr.Field(column), op, FilterLiteral.From(value));

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 4)]
    [InlineData(true, 1)]
    [InlineData(true, 4)]
    public async Task TheRowsComeInTheKeysOrder(bool descending, int degree)
    {
        await using VortexFile file = await VortexFile.OpenAsync(await PathAsync(), Ct);
        KeyPlan plan = await file.Keys(nameof(Row.Key)).ExplainAsync(Ct);
        Assert.Equal(KeySourceKind.SortedColumn, plan.Source);
        foreach ((VortexExpr? filter, Func<Row, bool> keeps) in Filters())
        {
            foreach ((bool prune, int batch) in ((bool, int)[])[(true, 0), (false, 0), (true, 23)])
            {
                ScanBuilder scan = file.ScanBuilder().InKeyOrder(nameof(Row.Key), descending).Project(nameof(Row.At), nameof(Row.Key))
                    .WithDegreeOfParallelism(degree).WithPruning(prune);
                scan = filter is null ? scan : scan.Where(filter);
                scan = batch == 0 ? scan : scan.WithMaxBatchRows(batch);
                Assert.Equal(Ordered(keeps, descending), await RowsAsync(scan, int.MaxValue));
            }
        }
    }

    /// <summary>The rows <paramref name="keeps"/> keeps, by key, ties by row, all of it reversed downward, and the null keys last either way.</summary>
    private static List<long> Ordered(Func<Row, bool> keeps, bool descending)
    {
        long[] keyed = [.. All.Where(r => r.Key is not null && keeps(r)).Select(r => r.At)];
        long[] nulls = [.. All.Where(r => r.Key is null && keeps(r)).Select(r => r.At)];
        if (descending)
        {
            Array.Reverse(keyed);
            Array.Reverse(nulls);
        }

        return [.. keyed, .. nulls];
    }

    private static async Task<List<long>> RowsAsync(ScanBuilder scan, int most)
    {
        List<long> rows = [];
        await foreach (RecordBatch batch in scan.ExecuteAsync().WithCancellation(Ct))
        {
            ReadOnlySpan<long> at = batch.Column(batch.DType.IndexOfField("At"u8)).AsPrimitive<long>().Values;
            rows.AddRange(at[..batch.RowCount]);
            if (rows.Count >= most)
            {
                break;
            }
        }

        return rows;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AReadThatStopsAsksForLittlePastItsStop(bool descending)
    {
        await using VortexFile file = await VortexFile.OpenAsync(await PathAsync(), Ct);
        foreach (int windows in (int[])[1, 3, 8])
        {
            ScanCounters metrics = new ScanCounters();
            ScanBuilder scan = file.ScanBuilder().InKeyOrder(nameof(Row.Key), descending).Project(nameof(Row.At))
                .WithDegreeOfParallelism(4).WithMetrics(metrics);
            Assert.Equal(Ordered(_ => true, descending)[..(windows * Block)], await RowsAsync(scan, windows * Block));
            Assert.Equal(windows, metrics.Windows);

            // A window that starts inside a block ends inside the next.
            Assert.InRange(metrics.BlocksDecoded, windows, 2 * windows);
        }

        // From the last split, whose two segments alone are read for the first batch, then two splits' and four's.
        foreach ((int batches, int most) in ((int, int)[])[(1, 2), (2, 4), (3, 8)])
        {
            ScanCounters metrics = new ScanCounters();
            ScanBuilder scan = file.ScanBuilder().Project(nameof(Row.At), nameof(Row.Text)).WithWindowRows(Block)
                .WithDegreeOfParallelism(4).InReverse().WithMetrics(metrics);
            Assert.InRange((await RowsAsync(scan, ((batches - 1) * Block) + 1)).Count, 1, batches * Block);
            Assert.InRange(metrics.SegmentRequests, batches, most);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ABlockIsCountedPrunedOnce(bool descending)
    {
        await using VortexFile file = await VortexFile.OpenAsync(await PathAsync(), Ct);
        ScanCounters ordered = new ScanCounters();
        await RowsAsync(file.ScanBuilder().Where(Ends).InKeyOrder(nameof(Row.Key), descending).Project(nameof(Row.At)).WithMetrics(ordered), int.MaxValue);

        // The walk's, and those of the read of the null keys after it.
        ScanCounters rows = new ScanCounters();
        await RowsAsync(file.ScanBuilder().Where(Ends).Project(nameof(Row.At)).WithMetrics(rows), int.MaxValue);
        ScanCounters nulls = new ScanCounters();
        await RowsAsync(
            file.ScanBuilder().Where(Expr.And(Expr.IsNull(Expr.Field(nameof(Row.Key))), Ends)).Project(nameof(Row.At)).WithMetrics(nulls), int.MaxValue);
        Assert.Equal(8, ordered.Windows);
        Assert.InRange(rows.BlocksPruned, 130, 141);
        Assert.Equal(rows.BlocksPruned + nulls.BlocksPruned, ordered.BlocksPruned);

        // Nor is one decoded: a window that starts inside a block takes two.
        Assert.InRange(ordered.BlocksDecoded, rows.BlocksDecoded, rows.BlocksDecoded + nulls.BlocksDecoded + ordered.Windows + 1);
    }

    /// <summary>The walk goes on inside a block, whose segment it holds: the scan it goes on as takes it over.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 4)]
    [InlineData(true, 1)]
    [InlineData(true, 4)]
    public async Task ASegmentIsAskedForOnce(bool descending, int degree)
    {
        await using VortexFile file = await VortexFile.OpenAsync(await PathAsync(), Ct);

        // The key's zone map is the file's to keep, read by the first question that needs it.
        Assert.NotEmpty(await RowsAsync(file.ScanBuilder().InKeyOrder(nameof(Row.Key), descending).Project(nameof(Row.At)), 1));
        ScanCounters metrics = new ScanCounters();
        ScanBuilder scan = file.ScanBuilder().InKeyOrder(nameof(Row.Key), descending).Project(nameof(Row.Text))
            .WithDegreeOfParallelism(degree).WithMetrics(metrics);
        int rows = 0;
        await foreach (RecordBatch batch in scan.ExecuteAsync().WithCancellation(Ct))
        {
            rows += batch.RowCount;
            if (rows == Rows - Nulls)
            {
                // Short of the null keys, whose own read shares a block with these rows.
                break;
            }
        }

        Assert.Equal(8, metrics.Windows);
        Assert.Equal(((Rows + Block - 1) / Block) - (Nulls / Block), metrics.SegmentRequests);
    }

    /// <summary>Past its first windows, or its first split from the end, a read has several splits' reads out before the first answers.</summary>
    [Theory]
    [InlineData(false, false, new[] { 3 })]
    [InlineData(true, false, new[] { 1, 2 })]
    [InlineData(true, true, new[] { 2 })]
    public async Task AReadThatGoesOnAsksForSeveralSplitsAtOnce(bool descending, bool reverse, int[] sizes)
    {
        using Rounds<int> rounds = new Rounds<int>();
        await using VortexFile file = await VortexFile.OpenAsync(
            new RoundTrips(MemoryMappedSegmentSource.Open(await PathAsync()), rounds), VortexOpenOptions.Default, Ct);

        // Away from the end of the file, which its opening reads.
        ScanBuilder scan = file.ScanBuilder().Where(Compared(nameof(Row.At), ComparisonOp.Less, 9_984)).Project(nameof(Row.Text))
            .WithWindowRows(Block).WithDegreeOfParallelism(4);
        scan = reverse ? scan.InReverse() : scan.InKeyOrder(nameof(Row.Key), descending);
        await using IAsyncEnumerator<RecordBatch> batches = scan.ExecuteAsync().GetAsyncEnumerator(Ct);
        await MoveAsync(batches, reverse ? 1 : 8);
        rounds.Holding = true;
        Task moving = Task.Run(() => MoveAsync(batches, 8), Ct);
        try
        {
            foreach (int size in sizes)
            {
                await rounds.ReleaseAsync(size, Ct);
            }
        }
        finally
        {
            rounds.Holding = false;
            await rounds.ReleaseAsync(0, Ct);
            await moving;
        }
    }

    private static async Task MoveAsync(IAsyncEnumerator<RecordBatch> batches, int count)
    {
        for (int batch = 0; batch < count; batch++)
        {
            Assert.True(await batches.MoveNextAsync());
        }
    }

    private static Task<string> PathAsync() =>
        SharedFiles.GetAsync(nameof(OrderedOverSortedTests), async path =>
        {
            await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(
                path, new VortexWriteOptions { RowBlockSize = Block, DataBlockTargetBytes = 1 });
            await writer.WriteAsync<Row>(All, CancellationToken.None);
            await writer.CompleteAsync(CancellationToken.None);
        });
}
