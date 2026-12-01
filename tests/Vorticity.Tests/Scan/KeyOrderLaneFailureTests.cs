using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Scan;

/// <summary>
/// A key-ordered read whose windows are decoded on several lanes: a read of the file that fails fails the read with that
/// failure, once every lane of the window ended, rather than hanging or surfacing another error.
/// </summary>
public sealed partial class KeyOrderLaneFailureTests
{
    private const int Rows = 262_144;

    /// <summary>A row: its key and its value.</summary>
    [VortexRecord]
    public partial record struct Keyed(long Key, double Value);

    [Fact]
    public async Task AReadThatFailsWhileLanesDecodeFailsTheRead()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        byte[] bytes = await WriteAsync(ct);

        // What the read asks of the file once open, a run's values in one read here: the largest read the furthest in, the
        // last run's values, is the one made to fail.
        RecordingSource recording = new RecordingSource(new MemorySegmentSource(bytes));
        await using (VortexFile first = await VortexSession.Default.OpenAsync(recording, VortexOpenOptions.Default, ct))
        {
            recording.Recording = true;
            Assert.Equal(Rows, await ReadAsync(first, ct));
        }

        SegmentRange failing = default;
        foreach (SegmentRange range in recording.Ranges)
        {
            if (range.Length > failing.Length || (range.Length == failing.Length && range.Offset > failing.Offset))
            {
                failing = range;
            }
        }

        await using VortexFile file = await VortexSession.Default.OpenAsync(new FailingSource(new MemorySegmentSource(bytes), failing), VortexOpenOptions.Default, ct);
        IOException error = await Assert.ThrowsAsync<IOException>(() => ReadAsync(file, ct));
        Assert.Equal(FailingSource.Message, error.Message);
    }

    /// <summary>Every row of <paramref name="file"/> read in key order, four lanes wide, a window of 4,096 rows: how many.</summary>
    private static async Task<long> ReadAsync(VortexFile file, CancellationToken ct)
    {
        long read = 0;
        await foreach (RecordBatch batch in file.ScanBuilder().InKeyOrder(nameof(Keyed.Key)).WithDegreeOfParallelism(4).WithMaxBatchRows(4_096).ExecuteAsync().WithCancellation(ct))
        {
            read += batch.RowCount;
        }

        return read;
    }

    /// <summary>Four sorted runs whose keys interleave, as sorted appends one after the other, in chunks of one block; the key indexed as sorted runs.</summary>
    private static async Task<byte[]> WriteAsync(CancellationToken ct)
    {
        Keyed[] rows = new Keyed[Rows];
        int run = Rows / 4;
        for (int i = 0; i < Rows; i++)
        {
            rows[i] = new Keyed((4L * (i % run)) + (i / run), i);
        }

        string path = Path.Combine(Path.GetTempPath(), $"vorticity-key-lane-failure-{Guid.NewGuid():N}.vortex");
        try
        {
            VortexWriteOptions options = new VortexWriteOptions
            {
                BlockRows = 1_024,
                ChunkTargetBytes = 8_192,
                Indexes = IndexPolicy.None.SortedRuns(nameof(Keyed.Key), required: true).WithBudgetPerMille(100_000),
            };
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Keyed>(path, options))
            {
                await writer.WriteAsync<Keyed>(rows, ct);
                await writer.CompleteAsync(ct);
            }

            return await System.IO.File.ReadAllBytesAsync(path, ct);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>A source that notes the ranges asked of it once <see cref="Recording"/> is set.</summary>
    private sealed class RecordingSource(ISegmentSource inner) : ISegmentSource
    {
        private readonly List<SegmentRange> _ranges = [];

        public long Length => inner.Length;

        /// <summary>Whether the ranges asked are noted.</summary>
        internal bool Recording { get; set; }

        /// <summary>The ranges noted.</summary>
        internal SegmentRange[] Ranges
        {
            get
            {
                lock (_ranges)
                {
                    return [.. _ranges];
                }
            }
        }

        public ValueTask<SegmentLease> ReadAsync(SegmentRange range, CancellationToken cancellationToken)
        {
            Note([range]);
            return inner.ReadAsync(range, cancellationToken);
        }

        public ValueTask ReadAsync(ReadOnlyMemory<SegmentRange> ranges, Memory<SegmentLease> leases, CancellationToken cancellationToken)
        {
            Note(ranges.Span);
            return inner.ReadAsync(ranges, leases, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private void Note(ReadOnlySpan<SegmentRange> ranges)
        {
            if (Recording)
            {
                lock (_ranges)
                {
                    _ranges.AddRange(ranges);
                }
            }
        }
    }

    /// <summary>A source whose reads of one range fail, every other read served by <paramref name="inner"/>.</summary>
    private sealed class FailingSource(ISegmentSource inner, SegmentRange failing) : ISegmentSource
    {
        internal const string Message = "The test's source refuses this segment.";

        public long Length => inner.Length;

        public ValueTask<SegmentLease> ReadAsync(SegmentRange range, CancellationToken cancellationToken) =>
            Overlaps(range) ? ValueTask.FromException<SegmentLease>(new IOException(Message)) : inner.ReadAsync(range, cancellationToken);

        public ValueTask ReadAsync(ReadOnlyMemory<SegmentRange> ranges, Memory<SegmentLease> leases, CancellationToken cancellationToken)
        {
            foreach (SegmentRange range in ranges.Span)
            {
                if (Overlaps(range))
                {
                    return ValueTask.FromException(new IOException(Message));
                }
            }

            return inner.ReadAsync(ranges, leases, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();

        private bool Overlaps(SegmentRange range) => range.Offset < failing.End && failing.Offset < range.End;
    }
}
