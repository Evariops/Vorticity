// What a question pays a row to read a shredded variant key with a conversion: 262,144 rows of an object whose "status"
// is an integer and "score" a double, each key shredded into a typed column of its class; the status read as a double,
// as an integer converted, and the score as a double converted, summed.
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

using Vorticity.IO;
using Vorticity.Types.Variants;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A shredded variant key read with a conversion.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditVariantKeyReadBenchmarks
{
    private const int Rows = 1 << 18;

    private VortexFile _file = null!;

    /// <summary>The read: "status-double", "status-int" or "score-double".</summary>
    [Params("status-double", "status-int", "score-double")]
    public string Read { get; set; } = "status-double";

    /// <summary>A row.</summary>
    [VortexRecord]
    public partial record struct Doc(long Id, Variant Attributes);

    /// <summary>Writes the file and opens it from memory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-audit-variantkey-{Guid.NewGuid():N}.vortex");
        try
        {
            WriteAsync(path).GetAwaiter().GetResult();
            _file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
        }
        finally
        {
            System.IO.File.Delete(path);
        }

        Console.WriteLine($"// {Sum()} summed");
    }

    private static async Task WriteAsync(string path)
    {
        Random random = new Random(109);
        Doc[] rows = new Doc[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Doc(i, Variant.Object([("status", Variant.From(200 + random.Next(400))), ("score", Variant.From(random.NextDouble()))]));
        }

        VortexWriteOptions options = new VortexWriteOptions
        {
            ShreddedVariants = new Dictionary<string, VariantShredding>
            {
                [nameof(Doc.Attributes)] = VariantShredding.Object(
                    ("status", VariantShredding.Primitive(VariantClass.Integer)),
                    ("score", VariantShredding.Primitive(VariantClass.Double))),
            },
        };
        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Doc>(path, options);
        await writer.WriteAsync<Doc>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Closes the file.</summary>
    [GlobalCleanup]
    public void Cleanup() => _file.DisposeAsync().AsTask().GetAwaiter().GetResult();

    /// <summary>Every row's key read and summed: the whole column.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public double Sum() => SumAsync().GetAwaiter().GetResult();

    private async Task<double> SumAsync()
    {
        double sum = 0;
        if (Read == "status-int")
        {
            await foreach (long? value in _file.Scan<Doc>().Select(r => r.Attributes["status"].ToInt64()))
            {
                sum += value ?? 0;
            }

            return sum;
        }

        string key = Read == "status-double" ? "status" : "score";
        await foreach (double? value in _file.Scan<Doc>().Select(r => r.Attributes[key].ToDouble()))
        {
            sum += value ?? 0;
        }

        return sum;
    }
}
