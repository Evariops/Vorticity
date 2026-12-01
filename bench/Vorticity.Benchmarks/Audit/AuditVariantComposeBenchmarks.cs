// What composing a variant costs an application that builds one a row from variants it holds: an object of six fields,
// two of them arrays of four scalars, one an object of three scalars, the rest scalars, each part rewritten under the
// whole's dictionary.
using System;

using BenchmarkDotNet.Attributes;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A nested variant composed.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditVariantComposeBenchmarks
{
    private Variant _tags;
    private Variant _scores;
    private Variant _origin;
    private Variant _name;
    private Variant _count;
    private Variant _ok;

    /// <summary>Makes the parts.</summary>
    [GlobalSetup]
    public void Setup()
    {
        _tags = Variant.Array(Variant.From("red"), Variant.From("green"), Variant.From("blue"), Variant.From("cyan"));
        _scores = Variant.Array(Variant.From(1.5), Variant.From(2.5), Variant.From(3.5), Variant.From(4.5));
        _origin = Variant.Object(("city", Variant.From("Lyon")), ("zip", Variant.From(69_001L)), ("country", Variant.From("FR")));
        _name = Variant.From("sensor-17");
        _count = Variant.From(42L);
        _ok = Variant.From(true);
        Console.WriteLine($"// {Compose().ValueSpan.Length} bytes");
    }

    /// <summary>The object composed.</summary>
    [Benchmark]
    public Variant Compose() => Variant.Object(
        ("name", _name), ("count", _count), ("ok", _ok), ("tags", _tags), ("scores", _scores), ("origin", _origin));
}
