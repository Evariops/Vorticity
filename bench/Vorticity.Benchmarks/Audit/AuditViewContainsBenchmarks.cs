// What a `Contains` over a decoded text column costs: each row's view resolved and the pattern sought in it.
//
// 65,536 log lines of 50 to 200 bytes in one heap, in row order, as a plain column decodes; the pattern absent from every
// line, held by one line in sixteen, or by every line.
using System;
using System.Text;

using BenchmarkDotNet.Attributes;

using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A <c>Contains</c> over a column of views.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditViewContainsBenchmarks
{
    private const int Rows = 65_536;

    private readonly CanonicalArena _arena = new CanonicalArena();
    private readonly byte[] _states = new byte[Rows];
    private int _node;
    private FilterLiteral _pattern;

    /// <summary>How many lines hold the pattern: none, one in sixteen, every one.</summary>
    [Params("none", "some", "all")]
    public string Held { get; set; } = "none";

    /// <summary>Builds the column.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(7);
        string[] lines = new string[Rows];
        int heapBytes = 0;
        for (int i = 0; i < Rows; i++)
        {
            string hit = Held switch
            {
                "all" => " trace=deadbeef",
                "some" when i % 16 == 0 => " trace=deadbeef",
                _ => string.Empty,
            };
            string line = $"GET /api/v2/items/{random.Next(100_000)}?page={random.Next(50)} HTTP/1.1 200{hit} {new string('x', random.Next(10, 140))}";
            lines[i] = line;
            heapBytes += Encoding.UTF8.GetByteCount(line);
        }

        DType utf8 = new DTypeArena().Utf8(Nullability.NonNullable);
        VortexBuffer views = _arena.AllocateUninitialized(Rows * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize, out Span<byte> viewBytes);
        VortexBuffer data = _arena.AllocateUninitialized(heapBytes, 1, out Span<byte> heap);
        int at = 0;
        for (int i = 0; i < Rows; i++)
        {
            int length = Encoding.UTF8.GetBytes(lines[i], heap[at..]);
            Span<byte> view = viewBytes.Slice(i * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize);
            view.Clear();
            CanonicalSupport.WriteReferenceView(view, length, heap.Slice(at, length), bufferIndex: 0, offset: at);
            at += length;
        }

        Span<VortexBuffer> single = [data];
        _node = _arena.AddVarBinView(utf8, Rows, Validity.NonNullable, views, single);
        _pattern = FilterLiteral.From(Encoding.UTF8.GetBytes("trace=deadbeef"));
        Console.WriteLine($"// {Held}: {Contains()} lines hold it, {heapBytes:N0} bytes");
    }

    /// <summary>The pattern sought in each line.</summary>
    [Benchmark]
    public int Contains()
    {
        ComparisonKernels.StringMatch(_arena, _node, StringMatchOp.Contains, _pattern, 0, _states);
        return _states.AsSpan().Count(Trilean.True);
    }
}
