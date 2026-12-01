// What a split read with zone keys pays to find each run of its selected rows by zone: the selected rows, ascending,
// grouped by the zone of 8,192 rows each falls in. 65,536 rows of a split, one in two selected, or one in fifty.
using System;

using BenchmarkDotNet.Attributes;

using Vorticity.Scanning;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A selection's runs by zone.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditZoneEndsBenchmarks
{
    private const int Rows = 65_536;

    private int[] _selected = [];
    private readonly uint[] _ends = new uint[64];
    private readonly int[] _zones = new int[64];

    /// <summary>One selected row in this many.</summary>
    [Params(2, 50)]
    public int Every { get; set; }

    /// <summary>Draws the selection.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(317);
        System.Collections.Generic.List<int> selected = [];
        for (int row = 0; row < Rows; row++)
        {
            if (random.Next(Every) == 0)
            {
                selected.Add(row);
            }
        }

        _selected = [.. selected];
    }

    /// <summary>The runs found: a selected row.</summary>
    [Benchmark]
    public int Ends() => ZoneKeyReads.SelectedEnds(_selected, 1_048_576, 8_192, _ends, _zones);
}
