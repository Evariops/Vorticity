// A job of large inputs reads them through the local scratch: each copied once, in one copy from the store, read from the
// disk, the job's directory gone with it; one the scratch budget cannot hold is refused before it reads anything; one on a
// store on the local disk reads its inputs in place.
//
// THE ORACLE IS THE ROWS AND THE SCRATCH: every row read back, the bytes the job put on the scratch, the scratch empty after.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Vorticity.ObjectStorage;
using Vorticity.Tests.ObjectStorage;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class JobScratchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Eight appends of some 3 MB each, merged: the job copies them to its scratch, reads them there, and leaves nothing.</summary>
    [Fact]
    public async Task ALargeJobReadsItsInputsThroughTheScratch()
    {
        string scratch = Scratch();
        try
        {
            await using VortexSession session = VortexSession.Create(o => o.ScratchDirectory = scratch);
            await using MemoryObjectStore store = new MemoryObjectStore();
            await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Options(session), Ct);
            List<Row> all = await AppendAsync(dataset, appends: 8);

            CompactionResult? job = await dataset.CompactAsync(cancellationToken: Ct);

            Assert.NotNull(job);
            Assert.True(job.BytesIn >= JobInputs.FromBytes, $"the job read {job.BytesIn} bytes");
            Assert.True(job.ScratchBytes >= job.BytesIn, $"the job put {job.ScratchBytes} bytes on the scratch for {job.BytesIn} read");
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.Equal(all.OrderBy(r => r.Sequence), (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(r => r.Sequence));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>The same job asks the store for each of its inputs once, a copy each, whichever pass reads it first.</summary>
    [Fact]
    public async Task ALargeJobAsksTheStoreForEachInputOnce()
    {
        string scratch = Scratch();
        try
        {
            await using VortexSession session = VortexSession.Create(o => o.ScratchDirectory = scratch);
            await using MemoryObjectStore memory = new MemoryObjectStore();
            CopyCountingStore store = new CopyCountingStore(memory);
            await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Options(session), Ct);
            await AppendAsync(dataset, appends: 8);

            CompactionResult? job = await dataset.CompactAsync(cancellationToken: Ct);

            Assert.NotNull(job);
            Assert.Equal(job.ObjectsIn, store.Copies);
            Assert.Equal(job.BytesIn, store.CopiedBytes);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>
    /// The same job over S3, of inputs twice as long, past the 4 MiB a read asks at most, asks for each input in one GET of
    /// its whole length, whatever else it reads of them.
    /// </summary>
    [Fact]
    public async Task ALargeJobOverS3AsksForEachInputInOneRequest()
    {
        string scratch = Scratch();
        try
        {
            await using VortexSession session = VortexSession.Create(o => o.ScratchDirectory = scratch);
            using S3Emulator emulator = new S3Emulator();
            await using S3ObjectStore store = S3ReadTests.Store(emulator);
            await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Options(session), Ct);
            await AppendAsync(dataset, appends: 8, perAppend: 32_768);
            List<ObjectListing> inputs = [];
            await foreach (ObjectListing listing in store.ListAsync("data/", null, Ct))
            {
                inputs.Add(listing);
            }

            int before = emulator.Log.Count;
            CompactionResult? job = await dataset.CompactAsync(cancellationToken: Ct);

            Assert.NotNull(job);
            Assert.Equal(inputs.Count, job.ObjectsIn);
            string[] asked = [.. emulator.Log.Skip(before)];
            foreach (ObjectListing input in inputs)
            {
                Assert.True(input.Head.Length > 4 << 20, $"{input.Key} holds {input.Head.Length} bytes");
                Assert.Single(asked, line => line == $"GET /{input.Key} bytes=0-{input.Head.Length - 1}");
            }
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>The same job on a store on the local disk reads its inputs where they lie: a copy would only move them on the same disk.</summary>
    [Fact]
    public async Task AJobOnALocalDiskReadsItsInputsInPlace()
    {
        string scratch = Scratch();
        string root = Scratch();
        try
        {
            await using VortexSession session = VortexSession.Create(o => o.ScratchDirectory = scratch);
            await using FileObjectStore store = new FileObjectStore(root);
            await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Options(session), Ct);
            List<Row> all = await AppendAsync(dataset, appends: 8);

            CompactionResult? job = await dataset.CompactAsync(cancellationToken: Ct);

            Assert.NotNull(job);
            Assert.True(job.BytesIn >= JobInputs.FromBytes, $"the job read {job.BytesIn} bytes");
            Assert.Equal(0, job.ScratchBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.Equal(all.OrderBy(r => r.Sequence), (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(r => r.Sequence));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>A store that counts the copies asked of it and their bytes, each handed to the store under it.</summary>
    private sealed class CopyCountingStore(IObjectStore inner) : ForwardingStore(inner), IObjectStore
    {
        private int _copies;
        private long _bytes;

        internal int Copies => Volatile.Read(ref _copies);

        internal long CopiedBytes => Interlocked.Read(ref _bytes);

        public async ValueTask<long> CopyToAsync(string key, long offset, long length, Stream destination, string? ifToken, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _copies);
            long copied = await Inner.CopyToAsync(key, offset, length, destination, ifToken, cancellationToken);
            Interlocked.Add(ref _bytes, copied);
            return copied;
        }
    }

    /// <summary>The same job under a scratch budget of a mebibyte, which does not hold its inputs: it reads them from the store, copying none.</summary>
    [Fact]
    public async Task AJobTheScratchCannotHoldReadsFromTheStore()
    {
        string scratch = Scratch();
        try
        {
            await using VortexSession session = VortexSession.Create(o =>
            {
                o.ScratchDirectory = scratch;
                o.ScratchBudget = new ScratchBudget(1 << 20);
            });
            await using MemoryObjectStore store = new MemoryObjectStore();
            await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, Options(session), Ct);
            List<Row> all = await AppendAsync(dataset, appends: 8);

            CompactionResult? job = await dataset.CompactAsync(cancellationToken: Ct);

            Assert.NotNull(job);
            Assert.True(job.BytesIn >= JobInputs.FromBytes, $"the job read {job.BytesIn} bytes");
            Assert.Equal(0, job.ScratchBytes);
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
            Assert.Equal(0, session.Options.ScratchBudget!.ReservedBytes);
            Assert.Equal(all.OrderBy(r => r.Sequence), (await dataset.Scan<Row>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(r => r.Sequence));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    /// <summary>A directory of the test's own on the disk the tests run from, never one in memory.</summary>
    private static string Scratch()
    {
        string scratch = Path.Combine(AppContext.BaseDirectory, "scratch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        return scratch;
    }

    private static DatasetOptions Options(VortexSession session) => new DatasetOptions
    {
        Session = session,
        Layout = new DatasetLayout
        {
            Partition = LayoutValue.Column(nameof(Row.Day)),
            SortKey = [LayoutValue.Column(nameof(Row.Service)), LayoutValue.Column(nameof(Row.Sequence))],
            MergeFanout = 8,
            CalmAfter = null,
        },
    };

    /// <summary><paramref name="appends"/> appends of <paramref name="perAppend"/> rows each, every row with 192 characters of random text, which compress little.</summary>
    private static async Task<List<Row>> AppendAsync(VortexDataset dataset, int appends, int perAppend = 16_384)
    {
        List<Row> all = [];
        byte[] noise = new byte[144];
        Random random = new Random(53);
        for (int a = 0; a < appends; a++)
        {
            Row[] rows = new Row[perAppend];
            for (int i = 0; i < rows.Length; i++)
            {
                random.NextBytes(noise);
                rows[i] = new Row(0, $"svc-{i % 7}", all.Count + i, Convert.ToBase64String(noise));
            }

            all.AddRange(rows);
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>(rows, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        return all;
    }

    [VortexRecord]
    public partial record struct Row(int Day, string Service, long Sequence, string Payload);
}
