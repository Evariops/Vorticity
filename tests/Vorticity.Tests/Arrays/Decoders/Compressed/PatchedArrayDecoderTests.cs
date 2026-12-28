// `vortex.patched`, which Vortex wrote with its edition enforcement off up to 0.95 and has since replaced with three other
// ids: no release the corpus can be written by makes one any more, so the last file that held one is kept with the tests.
// It is 8,192 rows of i64, `i % 251` but for a far value every 211 rows, which are the patches.
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Columns;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Arrays.Decoders.Compressed;

public sealed class PatchedArrayDecoderTests
{
    private const int Rows = 8192;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EveryRowIsReadWithItsPatch()
    {
        await using VortexFile file = await VortexFile.OpenAsync(PathOfFile(), Ct);
        Assert.Contains("vortex.patched", CorpusBlobs.Parse(await System.IO.File.ReadAllBytesAsync(PathOfFile(), Ct)).ArrayEncodingIds);
        Assert.Equal(Rows, file.RowCount);

        List<long> read = await ValuesAsync(file.Scan().ToBatchesAsync(Ct));
        Assert.Equal(Rows, read.Count);
        for (int row = 0; row < Rows; row++)
        {
            Assert.Equal(ValueAt(row), read[row]);
        }
    }

    /// <summary>Rows chosen on both sides of each 1,024-row chunk of patches, a patch among them.</summary>
    [Fact]
    public async Task ChosenRowsAreReadWithTheirPatches()
    {
        long[] rows = [0, 7, 8, 218, 1023, 1024, 1062, 4095, 4096, 7814, 8190, 8191];
        await using VortexFile file = await VortexFile.OpenAsync(PathOfFile(), Ct);
        List<long> read = await ValuesAsync(file.ScanBuilder().Take(rows).ExecuteAsync());
        Assert.Equal(Array.ConvertAll(rows, ValueAt), read);
    }

    private static long ValueAt(long row) => row % 211 == 7 ? 1_000_000_000 + row : row % 251;

    private static async Task<List<long>> ValuesAsync(IAsyncEnumerable<RecordBatch> batches)
    {
        List<long> values = [];
        await foreach (RecordBatch batch in batches.WithCancellation(Ct))
        {
            using (batch)
            {
                values.AddRange(batch.Column(0).AsPrimitive<long>().Values);
            }
        }

        return values;
    }

    private static string PathOfFile([CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "Data", "retired-encodings", "patched.vortex"));
}
