// A writer of a scan keeps each of its batches until the chunks compressed from it are, several of a column at once on
// several lanes: the file is the bytes one lane writes, whatever the chunks' plans turn out to be, and every batch is back
// with its scan as the write returns.
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Vorticity.IO;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

public sealed partial class ScanWriteTests
{
    private const int Block = 1_024;

    /// <summary>Rows of the source: some twenty chunks of the writer's, as long as its texts are.</summary>
    private const int Rows = (160 * Block) + 300;

    private static readonly VortexWriteOptions Options = new VortexWriteOptions
    {
        Identity = new Guid("5ca25ca2-5ca2-45ca-85ca-5ca25ca25ca2"),
        RowBlockSize = Block,
    };

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A scan of a file, of a file's kept rows, of some of its columns and of one stored otherwise, on one lane, four and fourteen.</summary>
    [Theory]
    [InlineData(Read.Whole)]
    [InlineData(Read.Kept)]
    [InlineData(Read.Columns)]
    [InlineData(Read.Converted)]
    [InlineData(Read.Tool)]
    [InlineData(Read.Union)]
    public async Task AScanIsWrittenAsTheSameBytesAtAnyDegree(Read read)
    {
        byte[] source = await SourceAsync();
        byte[]? first = null;
        foreach (int degree in (int[])[1, 4, 14])
        {
            (byte[] file, int kept, _) = await WriteAsync(source, read, degree);
            first ??= file;
            Assert.True(first.AsSpan().SequenceEqual(file), $"degree {degree}: {file.Length} bytes against {first.Length}");

            // A column converted is built in buffers its projection fills again for the next batch.
            Assert.True(degree == 1 || read == Read.Converted ? kept == 0 : kept > 0, $"degree {degree}: {kept} batches kept");
        }

        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 2);
        await using VortexFile written = await session.OpenAsync(new MemorySegmentSource(first!), cancellationToken: Ct);
        Line[] rows = Lines();
        string[] expected = read switch
        {
            Read.Kept => [.. rows.Where(row => row.Turn < 40).Select(row => row.Text)],
            Read.Union => [.. rows.Select(row => row.Text), .. rows.Select(row => row.Text)],
            _ => [.. rows.Select(row => row.Text)],
        };
        Assert.Equal(expected, await written.Scan<Words>().Select(row => row.Text).ToListAsync(Ct));
    }

    /// <summary>
    /// A column whose texts repeat over some chunks and do not over the next: a chunk compressed while the one before it is,
    /// under the plan it assumed that one would leave, is compressed again when it leaves another.
    /// </summary>
    [Fact]
    public async Task AChunkWhosePlanTheOneBeforeChangedIsCompressedAgain()
    {
        (_, _, int alone) = await WriteAsync(await SourceAsync(), Read.Whole, degree: 1);
        Assert.Equal(0, alone);

        // Whether the two chunks are compressed at once is for the lanes free then to say: written until they are.
        int again = 0;
        for (int i = 0; i < 20 && again == 0; i++)
        {
            (_, _, again) = await WriteAsync(await SourceAsync(), Read.Whole, degree: 4);
        }

        Assert.True(again > 0, "every chunk was compressed under the plan it assumed");
    }

    /// <summary>
    /// A sink that refuses a write while chunks compress from the scan's batches: the write throws what the sink did, the
    /// writer gives its file up, and the source, whose batches are all back, closes and reads again.
    /// </summary>
    [Fact]
    public async Task AScanWhoseWriteFailsHasItsBatchesBack()
    {
        byte[] source = await SourceAsync();
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 4);
        foreach (int refused in (int[])[2, 5, 9, 20])
        {
            await using VortexFile file = await session.OpenAsync(new MemorySegmentSource(source), cancellationToken: Ct);
            using MemoryStream stream = new MemoryStream();
            await using VortexFileWriter writer = VortexFileWriter.Create(new RefusingSink(new StreamSegmentSink(stream, ownsStream: false), refused), VortexTypes.ToDType(file.Schema, new DTypeArena()), Options, session);
            await Assert.ThrowsAsync<IOException>(async () => await writer.WriteAsync(file.Scan(), Ct));
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await writer.WriteAsync(file.Scan(), Ct));
            Assert.Equal(Rows, await file.Scan<Line>().CountAsync(Ct));
        }
    }

    /// <summary>What of the source a write reads.</summary>
    public enum Read
    {
        Whole,
        Kept,
        Columns,
        Converted,
        Tool,
        Union,
    }

    private static async Task<(byte[] File, int Kept, int Again)> WriteAsync(byte[] source, Read read, int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexFile file = await session.OpenAsync(new MemorySegmentSource(source), cancellationToken: Ct);
        await using VortexFile other = await session.OpenAsync(new MemorySegmentSource(source), cancellationToken: Ct);
        using MemoryStream stream = new MemoryStream();
        VortexSchema schema = read switch
        {
            Read.Columns => Texts.Schema,
            Read.Converted => Moments.Schema,
            _ => file.Schema,
        };
        await using VortexFileWriter writer = VortexFileWriter.Create(new StreamSegmentSink(stream, ownsStream: false), VortexTypes.ToDType(schema, new DTypeArena()), Options, session);
        switch (read)
        {
            case Read.Whole:
                await writer.WriteAsync(file.Scan<Line>(), Ct);
                break;
            case Read.Kept:
                await writer.WriteAsync(file.Scan<Line>().Where(row => row.Turn < 40), Ct);
                break;
            case Read.Columns:
                await writer.WriteAsync(file.Scan<Line>().Select(row => (row.Text, row.Id)).As<Texts>(), Ct);
                break;
            case Read.Converted:
                await writer.WriteAsync(file.Scan<Line>().Select(row => (row.Text, row.At)).As<Moments>(), Ct);
                break;
            case Read.Tool:
                await writer.WriteAsync(file.Scan(), Ct);
                break;
            default:
                await writer.WriteAsync(file.Scan<Line>(), Ct);
                await writer.WriteAsync(other.Scan<Line>(), Ct);
                break;
        }

        // What the scans read may go once they are written.
        await file.DisposeAsync();
        await other.DisposeAsync();
        await writer.CompleteAsync(Ct);
        return (stream.ToArray(), writer.BatchesKept, writer.ColumnChunksAgain);
    }

    private static async Task<byte[]> SourceAsync()
    {
        using MemoryStream stream = new MemoryStream();
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 2);
        await using (VortexFileWriter writer = VortexFileWriter.Create(new StreamSegmentSink(stream, ownsStream: false), VortexTypes.ToDType(Line.Schema, new DTypeArena()), Options, session))
        {
            await writer.WriteAsync<Line>(Lines(), Ct);
            await writer.CompleteAsync(Ct);
        }

        return stream.ToArray();
    }

    /// <summary>A number, a text of some hundred bytes that repeats over one stretch of rows in two, a small number and a moment.</summary>
    private static Line[] Lines()
    {
        Random random = new Random(0x5CA2);
        Line[] rows = new Line[Rows];
        for (int row = 0; row < rows.Length; row++)
        {
            string text = (row / (24 * Block)) % 2 == 0
                ? $"the request of service {random.Next(12)} was answered from the cache of its region, nothing being read of its store"
                : $"{random.NextInt64():x16}{random.NextInt64():x16} {random.NextInt64():x16}{random.NextInt64():x16} {random.NextInt64():x16}{random.NextInt64():x16}";
            rows[row] = new Line(row, text, random.Next(100), DateTime.UnixEpoch.AddSeconds(row * 7L));
        }

        return rows;
    }

    /// <summary>A sink that passes its writes through but one, which it refuses.</summary>
    private sealed class RefusingSink(StreamSegmentSink inner, int refused) : ISegmentSink
    {
        private int _writes;

        public long Position => inner.Position;

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken) =>
            Interlocked.Increment(ref _writes) == refused ? throw new IOException("the sink refused this write") : inner.WriteAsync(data, cancellationToken);

        public ValueTask FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    }

    [VortexRecord]
    internal readonly partial record struct Line(long Id, string Text, int Turn, DateTime At);

    [VortexRecord]
    internal readonly partial record struct Words(string Text);

    [VortexRecord]
    internal readonly partial record struct Texts(string Text, long Id);

    [VortexRecord]
    internal readonly partial record struct Moments(string Text, [VortexColumn(Unit = TimeUnit.Nanoseconds)] DateTime At);
}
