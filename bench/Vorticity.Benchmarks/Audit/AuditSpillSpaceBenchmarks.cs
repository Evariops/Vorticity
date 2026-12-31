// What reading the free space of the directory of the pages costs, which a page that goes to disk may pay: a walk of the system's mounts and a query of the drive.
using System;
using System.IO;

using BenchmarkDotNet.Attributes;

using Vorticity.Paging;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A spill directory's free space read.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditSpillSpaceBenchmarks
{
    private readonly string _directory = Path.GetTempPath();

    /// <summary>The free space read once.</summary>
    [Benchmark]
    public long? Free() => DiskSpace.Free(_directory);
}
