// Lists of a fixed size, vectors, read a few rows at a time: a row's elements lie side by side, so that a row decodes its
// own and a dataset reads their bytes alone. Booleans, a bit a row, are read the same way.
//
// THE ORACLE IS THE ROWS WRITTEN, whatever the encoding their elements took, and the bytes read of the object.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class VectorRowsTests
{
    private const int Rows = 20_000;

    /// <summary>The floats of a vector: its elements take several blocks of 1,024 a few rows, whichever the row.</summary>
    private const int Size = 96;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // One chunk of the file holds 8,192 rows or more, so that the rows below fall in the same one: rows alone, close, side
    // by side, every other one, two runs further apart than a plan of reads joins, the last ones, and all of them.
    private static readonly long[][] Taken =
    [
        [0],
        [8_191],
        [Rows - 1],
        [5, 6, 7, 8],
        [10, 12, 13, 400, 2_300, 8_000, 8_193],
        [.. Enumerable.Range(0, 60).Select(static i => 7L + (i * 331))],
        [.. Enumerable.Range(0, 1_500).Select(static i => 100L + (2 * i))],
        [.. Enumerable.Range(0, 2_600).Select(static i => (long)i), .. Enumerable.Range(5_000, 2_600).Select(static i => (long)i)],
        [.. Enumerable.Range(Rows - 700, 700).Select(static i => (long)i)],
        [.. Enumerable.Range(0, Rows).Select(static i => (long)i)],
    ];

    /// <summary>The rows a file is asked for, by their places or by a range, are those written.</summary>
    [Fact]
    public async Task AFileGivesTheRowsAsked()
    {
        Vector[] rows = Make();
        string directory = Path.Combine(AppContext.BaseDirectory, "vector-rows");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter(path, Schema))
            {
                await writer.WriteAsync<Vector>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexFile file = await VortexSession.Default.OpenAsync(path, cancellationToken: Ct);
            foreach (long[] taken in Taken)
            {
                Same(taken.Select(row => rows[row]), await file.Scan<Vector>().Rows(taken).ToRecordsAsync(Ct).ToListAsync(Ct));
            }

            foreach ((int start, int end) in ((int, int)[])[(3, 4), (8_190, 8_195), (1_000, 6_000), (0, Rows)])
            {
                Same(rows[start..end], await file.Scan<Vector>().Rows(new RowRange(start, end)).ToRecordsAsync(Ct).ToListAsync(Ct));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// The rows a dataset is asked for, by their keys or by their places, are those written, and one row or a few read a
    /// small part of the object, where each read the whole of the chunk its vectors lie in.
    /// </summary>
    [Fact]
    public async Task ADatasetReadsTheBytesOfTheRowsAsked()
    {
        Vector[] rows = Make();
        // A store whose requests cost nothing joins no ranges: the bytes read are those the rows' plan names.
        await using MemoryObjectStore memory = new MemoryObjectStore { CostProfile = CostProfile.Memory };
        await using CountingObjectStore store = new CountingObjectStore(memory);
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Schema, new DatasetOptions
        {
            Session = Uncached.Session,
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Vector.Id))] },
        }, Ct);
        await using (ObjectDraft draft = dataset.StartObject())
        {
            await draft.Writer.WriteAsync<Vector>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        PositionedObject held = await dataset.ScanBuilder().ObjectsAsync(Ct).SingleAsync(Ct);
        foreach (long[] taken in Taken)
        {
            store.Reset();
            Same(taken.Select(row => rows[row]), await dataset.Scan<Vector>().Rows(taken).ToRecordsAsync(Ct).ToListAsync(Ct));
            if (taken.Length <= 60)
            {
                Assert.InRange(store.BytesRead, 1, held.Entry.Bytes / 10);
            }

            if (taken.Length < 200)
            {
                Same(taken.Select(row => rows[row]), await dataset.Scan<Vector>().Where(r => r.Id.In(taken)).ToRecordsAsync(Ct).ToListAsync(Ct));
            }
        }

        store.Reset();
        List<Vector> range = await dataset.Scan<Vector>().Where(static r => r.Id >= 12_000 & r.Id < 12_100).ToRecordsAsync(Ct).ToListAsync(Ct);
        Same(rows[12_000..12_100], range);
        Assert.InRange(store.BytesRead, 1, held.Entry.Bytes / 10);
    }

    private static VortexSchema Schema { get; } =
    [
        (nameof(Vector.Id), VortexType.Int64),
        (nameof(Vector.Real), VortexType.FixedSizeList(VortexType.Float32, Size)),
        (nameof(Vector.Rounded), VortexType.FixedSizeList(VortexType.Float64, 7)),
        (nameof(Vector.Small), VortexType.FixedSizeList(VortexType.Int32, 5)),
        (nameof(Vector.Maybe), VortexType.FixedSizeList(VortexType.Int64, 3).Nullable),
        (nameof(Vector.Digest), VortexType.FixedSizeList(VortexType.UInt16, 8)),
        (nameof(Vector.Flag), VortexType.Bool),
        (nameof(Vector.Answer), VortexType.Bool.Nullable),
    ];

    /// <summary>Vectors of real numbers no encoding shortens much, of round numbers, of small integers, some null of few values, of shorts.</summary>
    private static Vector[] Make()
    {
        Random random = new Random(20_261_228);
        long[] few = [17, 1L << 40, -5];
        return
        [
            .. Enumerable.Range(0, Rows).Select(i => new Vector(
                i,
                Draw(Size, () => (random.NextSingle() * 2) - 1),
                Draw(7, () => Math.Round(random.NextDouble() * 100, 1)),
                Draw(5, () => random.Next(1_000)),
                i % 13 == 0 ? default(ReadOnlyMemory<long>?) : Draw(3, () => few[random.Next(few.Length)]),
                Draw(8, () => (ushort)random.Next(1 << 16)),
                random.Next(3) == 0,
                random.Next(5) == 0 ? null : random.Next(2) == 0)),
        ];

        static ReadOnlyMemory<T> Draw<T>(int size, Func<T> draw)
        {
            T[] drawn = new T[size];
            for (int i = 0; i < size; i++)
            {
                drawn[i] = draw();
            }

            return drawn;
        }
    }

    private static void Same(IEnumerable<Vector> expected, List<Vector> read)
    {
        int at = 0;
        foreach (Vector row in expected)
        {
            Vector got = read[at++];
            Assert.Equal(row.Id, got.Id);
            Assert.True(row.Real.Span.SequenceEqual(got.Real.Span), $"the reals of row {row.Id}");
            Assert.True(row.Rounded.Span.SequenceEqual(got.Rounded.Span), $"the round numbers of row {row.Id}");
            Assert.True(row.Small.Span.SequenceEqual(got.Small.Span), $"the integers of row {row.Id}");
            Assert.Equal(row.Maybe is null, got.Maybe is null);
            Assert.True(row.Maybe.GetValueOrDefault().Span.SequenceEqual(got.Maybe.GetValueOrDefault().Span), $"the few values of row {row.Id}");
            Assert.True(row.Digest.Span.SequenceEqual(got.Digest.Span), $"the shorts of row {row.Id}");
            Assert.Equal((row.Flag, row.Answer), (got.Flag, got.Answer));
        }

        Assert.Equal(at, read.Count);
    }

    [VortexRecord]
    public partial record struct Vector(
        long Id,
        ReadOnlyMemory<float> Real,
        ReadOnlyMemory<double> Rounded,
        ReadOnlyMemory<int> Small,
        ReadOnlyMemory<long>? Maybe,
        ReadOnlyMemory<ushort> Digest,
        bool Flag,
        bool? Answer);
}
