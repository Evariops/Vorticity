// What a filter on a dictionary column pays to spread its answers over the rows by their codes: 65,536 rows of 32-bit or
// 16-bit codes into a dictionary of 100 values, every row valid or one in eight null. Run as it is (AVX-512 VBMI's
// permute here) and under DOTNET_EnableAVX512=0 (AVX2).
using System;
using System.Runtime.InteropServices;

using BenchmarkDotNet.Attributes;

using Vorticity.Compute;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A dictionary's answers spread over the rows.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public class AuditCodeAnswersBenchmarks
{
    private const int Rows = 65_536;

    private readonly byte[] _answers = new byte[100];
    private byte[] _codes = [];
    private readonly byte[] _validity = new byte[Rows / 8];
    private readonly byte[] _into = new byte[Rows];

    /// <summary>The codes' width in bytes.</summary>
    [Params(2, 4)]
    public int Width { get; set; } = 4;

    /// <summary>Whether one row in eight is null.</summary>
    [Params(false, true)]
    public bool Nulls { get; set; }

    /// <summary>Draws the answers, the codes and the validity.</summary>
    [GlobalSetup]
    public void Setup()
    {
        Random random = new Random(61);
        for (int i = 0; i < _answers.Length; i++)
        {
            _answers[i] = (byte)random.Next(3);
        }

        _codes = new byte[Rows * Width];
        for (int row = 0; row < Rows; row++)
        {
            int code = random.Next(_answers.Length);
            if (Width == 4)
            {
                MemoryMarshal.Cast<byte, uint>(_codes)[row] = (uint)code;
            }
            else
            {
                MemoryMarshal.Cast<byte, ushort>(_codes)[row] = (ushort)code;
            }

            if (random.Next(8) != 0)
            {
                _validity[row >> 3] |= (byte)(1 << (row & 7));
            }
        }
    }

    /// <summary>The answers spread: a row.</summary>
    [Benchmark(OperationsPerInvoke = Rows)]
    public int Expand() =>
        CodeAnswers.Expand(_answers, _codes, Width == 4 ? PType.U32 : PType.U16, _validity, 0, !Nulls, _into);
}
