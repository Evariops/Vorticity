// What reading one column of a sealed object costs: 1,048,576 rows of eight 64-bit columns written sealed to a local
// file in blocks of 8,192 rows, one column's values summed by a session that holds the key and keeps no frame of
// plaintext. The reads gathered for the column's segments, 64 KiB each, reach across the other columns' bytes between them.
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using BenchmarkDotNet.Attributes;

namespace Vorticity.Benchmarks.Audit;

/// <summary>One column of a sealed object read.</summary>
[Config(typeof(BenchmarkConfig))]
[BenchmarkCategory(BenchmarkConfig.Explore)]
public partial class AuditSealedProjectionBenchmarks
{
    private const int Rows = 1 << 20;

    private string _path = "";
    private VortexKeyring _keyring = null!;
    private VortexSession _session = null!;

    /// <summary>A row of eight columns.</summary>
    [VortexRecord]
    public partial record struct Wide(long A, long B, long C, long D, long E, long F, long G, long H);

    /// <summary>Writes the sealed file.</summary>
    [GlobalSetup]
    public void Setup()
    {
        byte[] key = new byte[32];
        new Random(113).NextBytes(key);
        _keyring = VortexKeyring.FromKeys(new VortexKey("bench-key", key));
        _path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-sealed-{Guid.NewGuid():N}.vortex");
        WriteAsync().GetAwaiter().GetResult();
        _session = VortexSession.Create(o => o.Keyring = _keyring);
        Console.WriteLine($"// {Column()} summed");
    }

    private async Task WriteAsync()
    {
        Random random = new Random(127);
        Wide[] rows = new Wide[Rows];
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Wide(random.NextInt64(), random.NextInt64(), random.NextInt64(), random.NextInt64(), random.NextInt64(), random.NextInt64(), random.NextInt64(), random.NextInt64());
        }

        await using VortexSession sealing = VortexSession.Create(o =>
        {
            o.Keyring = _keyring;
            o.EncryptFiles = true;
        });
        await using VortexFileWriter writer = sealing.CreateWriter<Wide>(_path, new VortexWriteOptions { BlockRows = 8_192 });
        await writer.WriteAsync<Wide>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Removes the file.</summary>
    [GlobalCleanup]
    public void Cleanup()
    {
        _session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _keyring.Dispose();
        System.IO.File.Delete(_path);
    }

    /// <summary>Column C's values, summed.</summary>
    [Benchmark]
    public long Column() => ColumnAsync().GetAwaiter().GetResult();

    private async Task<long> ColumnAsync()
    {
        await using VortexFile file = await _session.OpenAsync(_path).ConfigureAwait(false);
        long sum = 0;
        await foreach (long value in file.Scan<Wide>().Select(r => r.C))
        {
            sum += value;
        }

        return sum;
    }
}
