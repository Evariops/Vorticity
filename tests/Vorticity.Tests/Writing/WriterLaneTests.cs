// A writer computes on a lane of its session's, a call at a time: a caller's thread is one of the cores the session has, and a
// writer that waits for its sink holds none of them.
using System;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Parquet;
using Xunit;

namespace Vorticity.Tests.Writing;

public sealed partial class WriterLaneTests
{
    private const int Rows = 20_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public readonly partial record struct Reading(long Id, double Value);

    private static readonly Reading[] s_rows = [.. Enumerable.Range(0, Rows).Select(static i => new Reading(i, i / 7.0))];

    /// <summary>With every lane of the session taken, a call that hands rows over waits for one, and one that leaves its rows in the builder does not.</summary>
    [Fact]
    public async Task AWriterWaitsForALaneOnlyWhereItComputes()
    {
        await using VortexSession session = VortexSession.Create(static options => options.MaxDegreeOfParallelism = 1);
        await using MemoryStream stream = new MemoryStream();
        VortexFileWriter writer = session.CreateWriter(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), Reading.Schema);
        await using (writer.ConfigureAwait(false))
        {
            Assert.True(session.Lanes.TryEnter(out long entered));
            ValueTask few = writer.WriteAsync<Reading>(s_rows.AsSpan(0, 10), Ct);
            Assert.True(few.IsCompletedSuccessfully, "rows left in the builder wait for a lane");
            await few;

            Task flushed = writer.FlushAsync(Ct).AsTask();
            Assert.False(flushed.IsCompleted, "a flush went on with every lane taken");
            session.Lanes.Exit(entered);
            await flushed.WaitAsync(Eventually.Patience, Ct);
            Assert.Equal(0, session.Lanes.Held);
            _ = await writer.CompleteAsync(Ct);
        }

        Assert.Equal(0, session.Lanes.Held);
    }

    /// <summary>A writer whose sink takes no more bytes gives its lane back until the sink does: another work of the session computes meanwhile.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWriterGivesItsLaneBackWhileItsSinkWaits(bool parquet)
    {
        await using VortexSession session = VortexSession.Create(static options => options.MaxDegreeOfParallelism = 1);
        Pipe pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1, useSynchronizationContext: false));
        Task writing = parquet ? ParquetAsync(session, pipe.Writer) : VortexAsync(session, pipe.Writer);

        // The writer waits for its first bytes to be read: its lane is another's.
        ReadResult first = await pipe.Reader.ReadAsync(Ct);
        Assert.True(await Eventually.HoldsAsync(() => session.Lanes.Held == 0, Ct), "the lane is held while the sink waits");
        Assert.False(writing.IsCompleted);
        Assert.True(session.Lanes.TryEnter(out long entered));
        session.Lanes.Exit(entered);

        long read = 0;
        while (true)
        {
            read += first.Buffer.Length;
            pipe.Reader.AdvanceTo(first.Buffer.End);
            if (first.IsCompleted)
            {
                break;
            }

            first = await pipe.Reader.ReadAsync(Ct);
        }

        await writing.WaitAsync(Eventually.Patience, Ct);
        Assert.True(read > 0);
        Assert.Equal(0, session.Lanes.Held);
    }

    private static async Task VortexAsync(VortexSession session, PipeWriter sink)
    {
        VortexFileWriter writer = session.CreateWriter(sink, Reading.Schema);
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteAsync<Reading>(s_rows, Ct);
            await writer.FlushAsync(Ct);
            _ = await writer.CompleteAsync(Ct);
        }
    }

    private static async Task ParquetAsync(VortexSession session, PipeWriter sink)
    {
        ParquetFileWriter writer = session.CreateParquetWriter(sink, Reading.Schema);
        await using (writer.ConfigureAwait(false))
        {
            await writer.WriteAsync<Reading>(s_rows, Ct);
            await writer.FlushAsync(Ct);
            _ = await writer.CompleteAsync(Ct);
        }
    }
}
