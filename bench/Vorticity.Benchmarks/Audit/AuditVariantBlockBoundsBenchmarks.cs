// What a scan's pruning pays to read a variant column's block statistics: the regions of a text key and an integer
// key decompressed, each block's count and bounds read, the texts' least and greatest included.
//
// 20,000 rows in blocks of 100, a route among 400 and a rising status, both shredded; the file in memory.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Types.Variants;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A variant column's block statistics read for two keys.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditVariantBlockBoundsBenchmarks
{
    private const int Rows = 20_000;

    private static readonly VariantShredding Plan = VariantShredding.Object(
        ("route", VariantShredding.Primitive(VariantClass.String)),
        ("status", VariantShredding.Primitive(VariantClass.Integer)));

    private readonly (string, PathClass)[] _keys = [("route", PathClass.String), ("status", PathClass.Integer)];
    private VortexFile _file = null!;
    private int _field;

    /// <summary>A record of a status and its attributes.</summary>
    [VortexRecord]
    public partial record struct Doc(long Id, Variant Attributes);

    /// <summary>Writes the file and opens it in memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-blockbounds-{Guid.NewGuid():N}.vortex");
        try
        {
            Doc[] rows = new Doc[Rows];
            for (int i = 0; i < Rows; i++)
            {
                rows[i] = new Doc(i, Variant.Object(("route", Variant.From($"/api/route/{i / 50:D4}")), ("status", Variant.From((long)i))));
            }

            WriteAsync(path, rows).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
            _field = _file.DType.IndexOfField(nameof(Doc.Attributes));
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Console.WriteLine($"// {Read()} keys");
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>The two keys' statistics read and let go.</summary>
    [Benchmark]
    public int Read()
    {
        (VariantBlockStats? stats, _, _) = VariantBlockStats.ReadAsync(_file, _field, _keys, CancellationToken.None).AsTask().GetAwaiter().GetResult();
        int keys = stats!.Keys.Count;
        ((object)stats as IDisposable)?.Dispose();
        return keys;
    }

    private static async Task WriteAsync(string path, Doc[] rows)
    {
        VortexWriteOptions options = new VortexWriteOptions
        {
            BlockRows = 100,
            ShreddedVariants = new Dictionary<string, VariantShredding> { [nameof(Doc.Attributes)] = Plan },
        };
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Doc>(path, options);
        await writer.WriteAsync<Doc>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }
}
