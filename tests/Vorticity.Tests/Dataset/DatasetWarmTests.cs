// A scan warms the session's synopsis cache with what it would read from the store, decoding nothing: after the warm-up, the
// same question, asked by a session that starts from that cache's directory, reads no data object from the store, and
// neither does a count over the same objects; a second warm-up over the same version reads nothing. A dataset that merges
// its recent rows into new objects without end keeps its recent hours on the disk so, where a question opened each at the
// store's latency.
//
// THE ORACLE IS LINQ AND THE STORE: the answers are LINQ's, and the store counts the reads of data objects it serves.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed partial class DatasetWarmTests
{
    private const long Regions = 64L << 20;
    private const long Data = 256L << 20;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// After a scan's warm-up, the aggregation it stands for and a count over the same rows read no data object from the
    /// store, plain or sealed; a second warm-up reads nothing.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AQuestionAfterItsWarmUpReadsNoDataObjectFromTheStore(bool encrypted)
    {
        using VortexKeyring keyring = Sealing.SealedObjects.Keyring();
        await using MemoryObjectStore inner = new MemoryObjectStore();
        DataReads store = new DataReads(inner);
        List<Row> rows = await FillAsync(store, keyring, encrypted);
        string directory = CacheDirectory();
        try
        {
            long warmed = await WarmAsync(store, keyring, encrypted, new SynopsisCache(directory, Regions, Data));
            Assert.True(warmed > 0, "the warm-up read nothing");
            Assert.True(store.Reads > 0);

            store.Reads = 0;
            await using (VortexSession session = Session(keyring, encrypted, new SynopsisCache(directory, Regions, Data)))
            await using (VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct))
            {
                Dictionary<string, long> counts = (await dataset.Scan<Row>().Where(r => r.Measure > 0.5)
                    .GroupBy(r => r.Service).Select(g => (g.Key, g.Count())).As<ServiceCount>().ToRecordsAsync(Ct).ToListAsync(Ct))
                    .ToDictionary(c => c.Service, c => c.Count);
                Assert.Equal(rows.Where(r => r.Measure > 0.5).GroupBy(r => r.Service).ToDictionary(g => g.Key, g => g.LongCount()), counts);
                Assert.Equal(0, store.Reads);
            }

            // A count opens the objects as a read of their rows left them on the disk, whole: no footer of its own to ask for.
            await using (VortexSession session = Session(keyring, encrypted, new SynopsisCache(directory, Regions, Data)))
            await using (VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct))
            {
                Assert.Equal(rows.LongCount(r => r.Measure > 0.5), await dataset.Scan<Row>().Where(r => r.Measure > 0.5).CountAsync(Ct));
                Assert.Equal(0, store.Reads);
            }

            Assert.Equal(0, await WarmAsync(store, keyring, encrypted, new SynopsisCache(directory, Regions, Data)));
            Assert.Equal(0, store.Reads);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A cache with no quota for data takes the objects' directories alone, as the dataset's warm-up did; a second warm-up reads none.</summary>
    [Fact]
    public async Task ACacheWithNoDataQuotaIsWarmedWithTheDirectoriesAlone()
    {
        using VortexKeyring keyring = Sealing.SealedObjects.Keyring();
        await using MemoryObjectStore inner = new MemoryObjectStore();
        DataReads store = new DataReads(inner);
        await FillAsync(store, keyring, encrypted: false);
        string directory = CacheDirectory();
        try
        {
            Assert.True(await WarmAsync(store, keyring, encrypted: false, new SynopsisCache(directory, Regions)) > 0);
            Assert.Equal(0, await WarmAsync(store, keyring, encrypted: false, new SynopsisCache(directory, Regions)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>A session with no synopsis cache warms nothing, and reads nothing.</summary>
    [Fact]
    public async Task ASessionWithNoCacheWarmsNothing()
    {
        using VortexKeyring keyring = Sealing.SealedObjects.Keyring();
        await using MemoryObjectStore inner = new MemoryObjectStore();
        DataReads store = new DataReads(inner);
        await FillAsync(store, keyring, encrypted: false);
        store.Reads = 0;
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions(), Ct);

        Assert.Equal(0, await dataset.Scan<Row>().WarmAsync(Ct));
        Assert.Equal(0, store.Reads);
    }

    /// <summary>Warms the scan of the question in a session of its own over <paramref name="cache"/>, whose writes it waits for.</summary>
    private static async Task<long> WarmAsync(IObjectStore store, VortexKeyring keyring, bool encrypted, SynopsisCache cache)
    {
        await using VortexSession session = Session(keyring, encrypted, cache);
        await using VortexDataset dataset = await VortexDataset.OpenAsync(store, new DatasetOptions { Session = session }, Ct);
        long warmed = await dataset.Scan<Row>().Where(r => r.Measure > 0.5).WarmAsync(Ct);
        await cache.FlushAsync();
        return warmed;
    }

    private static VortexSession Session(VortexKeyring keyring, bool encrypted, SynopsisCache cache) => VortexSession.Create(options =>
    {
        options.SynopsisCache = cache;
        if (encrypted)
        {
            options.Keyring = keyring;
        }
    });

    /// <summary>
    /// Six objects of a few thousand rows, each past what an open reads first, under a handle and a session of their own; their
    /// labels an identifier, whose postings each object's table of contents declares.
    /// </summary>
    private static async Task<List<Row>> FillAsync(IObjectStore store, VortexKeyring keyring, bool encrypted)
    {
        await using VortexSession session = VortexSession.Create(options =>
        {
            if (encrypted)
            {
                options.Keyring = keyring;
            }
        });
        await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Row.Schema, new DatasetOptions
        {
            Session = session,
            Encrypted = encrypted,
            Identifiers = [nameof(Row.Label)],
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Row.Service))] },
            ContentsObjectBytes = 0,
        }, Ct);
        Random random = new Random(37);
        List<Row> rows = [];
        for (int o = 0; o < 6; o++)
        {
            Row[] batch = [.. Enumerable.Range(0, 6_000).Select(i => new Row(
                $"svc-{random.Next(0, 5)}", rows.Count + i, Convert.ToHexString(BitConverter.GetBytes(random.NextInt64())), random.NextDouble()))];
            rows.AddRange(batch);
            await using ObjectDraft draft = dataset.StartObject();
            await draft.Writer.WriteAsync<Row>(batch, Ct);
            await dataset.AppendAsync(draft, Ct);
        }

        return rows;
    }

    private static string CacheDirectory() => Path.Combine(Path.GetTempPath(), "vorticity-warm-" + Guid.NewGuid().ToString("N"));

    /// <summary>A store that counts the reads of data objects it serves.</summary>
    private sealed class DataReads(IObjectStore inner) : ForwardingStore(inner)
    {
        private int _reads;

        internal int Reads
        {
            get => Volatile.Read(ref _reads);
            set => Volatile.Write(ref _reads, value);
        }

        public override ValueTask<ObjectRead> ReadAsync(string key, long offset, Memory<byte> destination, string? ifToken, CancellationToken cancellationToken)
        {
            Count(key);
            return base.ReadAsync(key, offset, destination, ifToken, cancellationToken);
        }

        public override ValueTask<ObjectRead> ReadTailAsync(string key, Memory<byte> destination, CancellationToken cancellationToken)
        {
            Count(key);
            return base.ReadTailAsync(key, destination, cancellationToken);
        }

        public override ValueTask<ObjectHead?> HeadAsync(string key, CancellationToken cancellationToken)
        {
            Count(key);
            return base.HeadAsync(key, cancellationToken);
        }

        private void Count(string key)
        {
            if (key.StartsWith(CommitKey.DataPrefix, StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _reads);
            }
        }
    }

    [VortexRecord]
    public partial record struct Row(string Service, long Sequence, string Label, double Measure);

    [VortexRecord]
    public partial record struct ServiceCount(string Service, long Count);
}
