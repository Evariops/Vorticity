// What a question pays to read a variant column's path directory: its region decompressed and walked, the paths it asks for
// made records and placed for lookup by path.
//
// 2,000 rows over 200 keys, each row holding twenty of them, half as integers and half as texts; the directory's region as
// the writer encodes it. Three paths asked, as a question's filter asks, or every path, as a job reads it.
using System;
using System.Collections.Generic;
using System.Text;

using BenchmarkDotNet.Attributes;

using Vorticity.Indexes;
using Vorticity.Types.Variants;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A variant path directory read from its region.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditVariantDirectoryReadBenchmarks
{
    private const int Rows = 2_000;
    private const int Keys = 200;

    private byte[] _region = [];
    private byte[][][] _wanted = [];

    /// <summary>The paths asked: three, or every one.</summary>
    [Params("three", "all")]
    public string Asked { get; set; } = "three";

    /// <summary>Counts the rows and encodes the directory.</summary>
    [GlobalSetup]
    public void Setup()
    {
        PathCensus census = new PathCensus(groupRows: 100);
        for (int i = 0; i < Rows; i++)
        {
            (string, Variant)[] fields = new (string, Variant)[20];
            for (int f = 0; f < fields.Length; f++)
            {
                int key = (i + (f * 10)) % Keys;
                fields[f] = ($"key{key:D3}", key % 2 == 0 ? Variant.From((long)i) : Variant.From($"text-{i % 97}"));
            }

            Variant row = Variant.Object(fields);
            census.Add(row.Metadata.Span, row.Value.Span);
        }

        _region = VariantDirectory.From(census, null, groupRows: 100).ToBytes();
        _wanted = [[Encoding.UTF8.GetBytes("key010")], [Encoding.UTF8.GetBytes("key011")], [Encoding.UTF8.GetBytes("key150")]];
        Console.WriteLine($"// {_region.Length:N0} bytes, {Read()} entries read");
    }

    /// <summary>The directory read, the paths asked kept.</summary>
    [Benchmark]
    public int Read() =>
        VariantDirectory.From(_region, Asked == "all" ? null : _wanted)!.Entries.Count;
}
