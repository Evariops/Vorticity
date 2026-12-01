// What writing one chunk of a shredded variant column costs: 16,384 rows of attributes, each 6 of 12 keys shredded as
// integers or texts, 3 of those keys holding now and then a value of the other class, which their nodes keep as values
// of their own beside the typed column, and one object key shredded with two fields of its own and keys past them. The
// chunk, sliced afresh into an arena emptied after each write as a writer's lane empties its own, written compressed as one
// blob a column at a time, or its leaves written apart one after the other and grafted.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Editions;
using Vorticity.IO;
using Vorticity.Types.Variants;
using Vorticity.Writing;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A chunk of a shredded variant column written.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditVariantShredWriteBenchmarks
{
    private const int Rows = 16_384;

    private VortexFile _file = null!;
    private RecordBatch _batch = null!;
    private int _field;
    private CanonicalArena _part = null!;
    private VariantShredding _plan = null!;
    private ArrayBlobWriter.Workspace _whole = null!;
    private ArrayBlobWriter.Workspace _grafting = null!;
    private ArrayBlobWriter.Workspace _apart = null!;
    private EncodingDictionary _encodings = null!;
    private EncodingDictionary _leafIds = null!;

    /// <summary>A log line.</summary>
    [VortexRecord]
    public partial record struct Line(long Id, Variant Attributes);

    /// <summary>Writes the rows unshredded, reads them back as one batch and makes the workspaces.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-shred-write-{Guid.NewGuid():N}.vortex");
        try
        {
            Random random = new Random(59);
            Line[] rows = new Line[Rows];
            for (int i = 0; i < Rows; i++)
            {
                Dictionary<string, Variant> fields = [];
                while (fields.Count < 6)
                {
                    int key = random.Next(12);
                    bool text = key % 2 == 0;

                    // Keys 1, 2 and 3 hold a value of the other class one row in eight.
                    if (key is >= 1 and <= 3 && random.Next(8) == 0)
                    {
                        text = !text;
                    }

                    fields[$"k{key:D2}"] = text ? Variant.From($"v{random.Next(100)}") : Variant.From(random.Next(1_000));
                }

                fields["span"] = Variant.Object(
                    ("id", Variant.From(random.Next(10_000))),
                    ("name", Variant.From($"op{random.Next(20)}")),
                    ($"x{random.Next(8)}", Variant.From(random.Next(10))));
                List<(string, Variant)> pairs = [];
                foreach (KeyValuePair<string, Variant> field in fields)
                {
                    pairs.Add((field.Key, field.Value));
                }

                rows[i] = new Line(i, Variant.Object([.. pairs]));
            }

            WriteAsync(path, rows).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        IAsyncEnumerator<RecordBatch> batches = _file.Scan<Line>().ToBatchesAsync(CancellationToken.None).GetAsyncEnumerator();
        if (!batches.MoveNextAsync().AsTask().GetAwaiter().GetResult())
        {
            throw new InvalidOperationException("No batch.");
        }

        _batch = batches.Current;
        _field = _file.DType.IndexOfField(nameof(Line.Attributes));
        _part = new CanonicalArena();
        (string, VariantShredding)[] keys = new (string, VariantShredding)[13];
        for (int key = 0; key < 12; key++)
        {
            keys[key] = ($"k{key:D2}", VariantShredding.Primitive(key % 2 == 0 ? VariantClass.String : VariantClass.Integer));
        }

        keys[12] = ("span", VariantShredding.Object(("id", VariantShredding.Primitive(VariantClass.Integer)), ("name", VariantShredding.Primitive(VariantClass.String))));
        _plan = VariantShredding.Object(keys);
        _whole = new ArrayBlobWriter.Workspace { Account = QueryMemoryBudget.Process.Account };
        _grafting = new ArrayBlobWriter.Workspace { Account = QueryMemoryBudget.Process.Account };
        _apart = new ArrayBlobWriter.Workspace { Account = QueryMemoryBudget.Process.Account };
        _encodings = new EncodingDictionary(ComponentKind.Array, EditionRegistry.Newest);
        _leafIds = new EncodingDictionary(ComponentKind.Array, EditionRegistry.Newest);
        Console.WriteLine($"// {_batch.RowCount} rows, {Blob()} bytes a blob, {Grafted()} grafted");
    }

    /// <summary>Gives the batch and the workspaces back.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _whole.Dispose();
        _grafting.Dispose();
        _apart.Dispose();
        _part.Reset();
        _batch.Dispose();
        _file.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>The chunk written as one blob, a column at a time; its bytes.</summary>
    [Benchmark]
    public long Blob()
    {
        try
        {
            using ArrayBlobWriter.BlobLease blob = VariantShredder.Write(_whole, _part, Column(), _plan, null, _encodings, compress: true);
            return blob.Length;
        }
        finally
        {
            _part.ResetKeepingBlocks();
        }
    }

    /// <summary>The chunk's leaves written apart, one after the other, then grafted into one blob; its bytes.</summary>
    [Benchmark]
    public long Grafted()
    {
        try
        {
            VariantShredder.Shredding shredding = _grafting.Shredding(_plan);
            shredding.Take(_part, Column(), null);
            int leaves = shredding.PrepareLeaves(_grafting.EncodesValidity, compress: true, EditionRegistry.Newest);
            for (int leaf = 0; leaf < leaves; leaf++)
            {
                shredding.WriteLeafApart(leaf, _apart, _leafIds, compress: true);
            }

            using ArrayBlobWriter.BlobLease blob = shredding.WriteGrafted(_grafting, _encodings, compress: true);
            return blob.Length;
        }
        finally
        {
            _part.ResetKeepingBlocks();
        }
    }

    /// <summary>The variant column of the batch's rows sliced into the scratch arena.</summary>
    private int Column()
    {
        int slice = Vorticity.Layouts.CanonicalSlice.SliceAcross(_batch.Arena, _part, _batch.RootIndex, 0, _batch.RowCount);
        return _part.GetNode(slice).GetFieldIndex(_field);
    }

    private static async Task WriteAsync(string path, Line[] rows)
    {
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Line>(path, new VortexWriteOptions { BlockRows = Rows });
        await writer.WriteAsync<Line>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
