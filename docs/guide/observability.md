# Observability

Watch what scans and writes do: process-wide counters, an activity per operation, and the figures of
a single scan.

```csharp
ConcurrentDictionary<string, long> totals = new(StringComparer.Ordinal);
using MeterListener meters = new MeterListener();
meters.InstrumentPublished = (instrument, listener) =>
{
    if (instrument.Meter.Name == VortexDiagnostics.MeterName)
    {
        listener.EnableMeasurementEvents(instrument);
        Console.WriteLine($"instrument {instrument.Name} ({instrument.Unit}): {instrument.Description}");
    }
};
meters.SetMeasurementEventCallback<long>((instrument, value, tags, state) => totals.AddOrUpdate(instrument.Name, value, (_, total) => total + value));
meters.Start();

List<string> finished = [];
using ActivityListener activities = new ActivityListener
{
    ShouldListenTo = source => source.Name == VortexDiagnostics.ActivitySourceName,
    Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllDataAndRecorded,
    ActivityStopped = activity => finished.Add(
        $"{activity.OperationName} [{activity.Status}]: {string.Join(", ", activity.TagObjects.Select(tag => $"{tag.Key}={tag.Value}"))}"),
};
ActivitySource.AddActivityListener(activities);
```

The library reports through the standard .NET instrumentation APIs, all under the single name
`"Vorticity"`:

* a `Meter` (`System.Diagnostics.Metrics`), whose name `VortexDiagnostics.MeterName` holds
* an `ActivitySource` (`System.Diagnostics.Activity`), whose name `VortexDiagnostics.ActivitySourceName` holds
* an `EventSource` with polling counters for the engine's internals (see [below](#the-event-counters))

Anything that listens to those APIs sees it: OpenTelemetry with `AddMeter("Vorticity")` and
`AddSource("Vorticity")`, `dotnet-counters monitor --counters Vorticity`, or a listener of your own
like the one above. The library takes no dependency for any of this.

## The meter

```
instrument vortex.scan.rows ({row}): Rows delivered by scans.
instrument vortex.scan.requests ({request}): Segment requests made by scans.
instrument vortex.scan.bytes_requested (By): Bytes requested by scans.
instrument vortex.scan.blocks_decoded ({block}): Blocks decoded by scans.
instrument vortex.scan.blocks_pruned ({block}): Blocks skipped by statistics, zone maps or indexes.
instrument vortex.cache.hits ({segment}): Segments served by a session's cache.
instrument vortex.cache.misses ({segment}): Segments a session's cache did not hold.
instrument vortex.write.bytes (By): Bytes written by writers.
```

These are eight `long` counters with no tags, adding up every scan and every write in the process. A
scan adds its requests and their bytes as it makes them, through the same hook as the event counters
`segments-requested` and `bytes-requested`, so that the two channels count the same requests. It adds
its other figures when its sink ends. A writer adds its bytes as they reach the sink, at each flush
and at completion. After the sample's two filtered scans, a count on the tool path and a small
write:

```
total vortex.cache.hits = 8
total vortex.cache.misses = 19
total vortex.scan.blocks_decoded = 28
total vortex.scan.blocks_pruned = 218
total vortex.scan.bytes_requested = 718372
total vortex.scan.requests = 27
total vortex.scan.rows = 200000
total vortex.write.bytes = 3148
```

`vortex.scan.rows` counts rows delivered, so a count, which delivers none, adds requests and bytes
but no rows.

The stores of the package Vorticity.ObjectStorage add their own instruments to the same meter, once
the package is loaded. Their tags name the operation, the provider and the status class, never a key,
a bucket or a token.

| instrument | what it says |
|---|---|
| `vortex.store.requests` | the requests sent, by operation as the service's API names it (`GetObject`, `PutObject`, `ListObjectsV2` on S3), provider and status class |
| `vortex.store.bytes_read`, `vortex.store.bytes_written` | the bytes that crossed the network |
| `vortex.store.retries`, `vortex.store.throttles` | how much the retries and the services' throttling cost |
| `vortex.store.first_byte`, a histogram in milliseconds, by operation and provider | the latency of the services' first byte, by which the deadlines are set: a read's apart from a head's or a put's, whose first byte comes once its body is sent |

The time to the first byte runs from the moment the request is handed to the HTTP client, so a request that waits for a new connection counts its TLS handshake. The connections themselves are the platform's: `System.Net.Http` reports the connections open (`http.client.open_connections`), how long a request waited for one (`http.client.request.time_in_queue`), and the requests and their durations, which OpenTelemetry collects as it does for any other client. A first byte that is slow only when the connections open grow is a handshake, not the service.

The package Vorticity.Dataset adds nine instruments to the same meter, the first time a dataset
commits, compacts, vacuums or reads:

```
instrument vortex.dataset.commits ({commit}): Commits of datasets, by operation and outcome.
instrument vortex.dataset.commit_attempts ({attempt}): Conditional creations of a version that commits sent, by operation; those past the commits are rebases.
instrument vortex.dataset.compactions ({compaction}): Compactions of datasets, by trigger and outcome.
instrument vortex.dataset.compaction.bytes_read (By): Bytes the compactions that ran to their commit read, by trigger.
instrument vortex.dataset.compaction.bytes_written (By): Bytes the compactions that ran to their commit wrote, by trigger.
instrument vortex.dataset.vacuum.objects_deleted ({object}): Objects vacuums deleted.
instrument vortex.dataset.layout.avoidable_bytes (By): Bytes the objects read as rows under a filter would have been spared by an order of the rows by the filter's column or variant key, by value (ComponentAdvice).
instrument vortex.dataset.key_index.unreadable ({object}): Objects read without their key index, its pages not holding the keys its table names: a damaged index, which slows a read and changes no answer.
instrument vortex.dataset.retired_held ({item}): Open objects and pages the commits of the dataset handles retired that a read of an earlier version still keeps: a count that only grows is a read that never ended, an enumerator of a scan never disposed.
```

A commit is tagged with `vortex.operation` (`create`, `append`, `import`, `replace`, `delete`, `update`,
`schema`, `index`, `compaction`, `repack`, `rekey`) and `vortex.outcome` (`applied`, `nothing_to_do`,
`lost`, `cancelled`, `failed`), and a compaction with `vortex.trigger` and its outcome (`applied`,
`abandoned`, `cancelled`, `failed`). The attempts past the applied commits are the rebases, the
measure of contention between writers, and the abandoned compactions measure compactions that
compete. After the sample creates a dataset, appends three objects, compacts them and runs a dry
vacuum:

```
total vortex.dataset.commit_attempts = 5
total vortex.dataset.commits = 5
total vortex.dataset.compaction.bytes_read = 6801
total vortex.dataset.compaction.bytes_written = 1676
total vortex.dataset.compactions = 1
```

A dry run deletes nothing and counts nothing. No tag of these counters names a dataset: a process can
hold a hundred thousand of them, and a tag per location would make a series per dataset. The
location is on the activities instead. The layout counter is tagged with `vortex.column`, a column or
a variant key's read a filter read, a set as small as a schema. It adds the bytes each object read as
rows whole under that filter would have been spared had the dataset's rows been ordered by the value,
the figure `VortexDataset.RecommendLayoutAsync` ranks for one handle (see
[the layout](datasets.md#the-layout)). Summed over the processes, it
says which column the questions keep paying for. A dataset's compaction lag has no counter, since
a tag per dataset would make a series per dataset, so export `VortexDataset.Lag` for the datasets you
care about.

### The failures let go

Some work goes on without what a failure would have brought: a read ahead that failed is read again at its turn, a periodic vacuum that failed runs at the next turn, a file that could not be deleted is swept later. Two counters show such failures, so that one that repeats is seen where it slows the work and stops nothing. Both are tagged with `vortex.site`, where the failure was let go, and `exception.type`, the full name of what was thrown.

| instrument | what it counts |
|---|---|
| `vortex.failures.swallowed` | a failure from outside the library, the store, the disk, a file another wrote, on a path that answers without it |
| `vortex.files.left_behind` | a file or a directory the library made for itself and the system kept, held open or under a directory turned read-only: disk outside every budget until a sweep or the system takes it |

An out-of-memory is never let go, and a cancellation the work asked for is never counted.

| `vortex.site` | where |
|---|---|
| `scan.read_ahead`, `scan.split` | a scan's read ahead, or one of its splits, given up as the scan ends |
| `scan.reset_after_failure` | the release of what a failed batch held, which failed behind the batch's own failure: the caller sees the batch's |
| `source.read` | a read of a batch's segments still in flight when another read of the batch failed |
| `parquet.read_ahead` | a Parquet reader's read ahead, given up as the reader ends |
| `parquet.offset_index` | an offset index another writer wrote that the reader may not trust: its chunk is read whole |
| `synopsis.peers` | the listing of the other caches of a shared synopsis root, refused by the system: the last one stands |
| `aggregation.release` | the parts an aggregation built, given back as its consumer leaves |
| `file.close_failed_open` | the source of a file whose open failed, closed |
| `writer.given_up_piece`, `writer.block_after_failure` | what a writer had in flight when it failed |
| `dataset.read_ahead` | a dataset scan's read ahead, an index, a page, a partition or an object's rows, given up as the scan ends or fails |
| `dataset.rent` | an object a read opened beside a vector it read out of line, when the vector's read failed |
| `dataset.vacuum` | the periodic vacuum of a compaction loop |
| `dataset.delete_unnamed` | the objects a job wrote that no version names, which the store refused to delete: the vacuum takes them |
| `dataset.level_zero_copy` | the copy of a level 0 object a handle keeps to read it faster |
| `dataset.give_back` | an object a question opened ahead and no reader took |
| `sealed.plain_end` | the end of an object read back to tell a plain file from a sealed one, which the store did not answer |

The stores add `vortex.store.uploads_left`, the uploads in parts a put gave up and could not abort, or may have started without learning it: their parts are billed until the bucket's lifecycle rule takes them.

### The failures that end the process

Two failures end the process with `Environment.FailFast` rather than with an exception: the upkeep
of what no session owns, such as a synopsis cache's writes or memory given back to the system,
throwing past what it handles, and a claim of a crew's work, which the writers and the reads of
Parquet files run on their lanes, throwing against its contract. Both are bugs of the library, and
either leaves state that nothing would release, a budget's turn held for good or a lane short.
`AppDomain.UnhandledException` is not raised and nothing the host registered for the way out runs,
so a host that flushes its logs as it ends does not get to. The runtime writes the message and the
stack to the standard error, and on Windows to the event log; with crash dumps enabled
(`DOTNET_DbgEnableMiniDump=1`), the dump is taken at the fault. Up to version 0.15, both ran on
threads of the pool, where an exception ended the process too, but through
`AppDomain.UnhandledException`.

### The memory

The memory the library holds is on the same meter as gauges, read when a listener collects, one per sort of memory:

| gauge | what it says |
|---|---|
| `vortex.memory.limit` | the limit the process is held to, the collector's, the container's or the one the host set ([threads.md](threads.md#the-memory-limit)), less a margin |
| `vortex.memory.ceiling` | what the questions and the jobs may hold now: the limit, less the rest of the process |
| `vortex.memory.reserved` | what the questions and the jobs hold, every budget's together |
| `vortex.memory.rented` | the bytes of the blocks in use |
| `vortex.memory.retained`, tagged by `holder` | the bytes kept for the next operations: the pool's (`pool`), its blocks and what its slabs hold free between their pieces, the segment caches' (`segments`), the dataset handles' caches (`datasets`) |
| `vortex.memory.rest` | the rest of the process, past what its work holds and what its pool keeps for it, as the library measures it |
| `vortex.memory.rest.part`, tagged by `part` | the parts of the rest: what lives in the heap past the work and the pool (`live`), what the heap grew by since the last full collection that the library did not allocate (`uncertain`), the free space between the arrays of the pinned heap, which none does (`pinned_free`), what the library's slabs hold free, room for its pinned blocks and for no other array (`slabs_free`), what the work let go and no collection took yet (`pending`), and what the container uses past the process's heap, or the machine outside one, its other programs included (`container`). And, no part of the rest, what the collector keeps committed and free, which the next blocks take (`reclaimable`) |
| `vortex.memory.pinned` | the pinned memory the library holds: its slabs, which its blocks are cut from, and its blocks past the pool's classes |
| `vortex.dataset.handles` | the dataset handles open |
| `vortex.dataset.retired_held` | the open objects and pages the commits of the dataset handles replaced that a read of an earlier version still keeps: a count that only grows is a read that never ended, an enumerator of a scan or a cursor never disposed ([datasets.md](datasets.md#watch-out)) |

Three counters go with them, counted since the process started:

| counter | what it counts |
|---|---|
| `vortex.memory.slabs_made` | the slabs the library took from the collector, whose rate says how often it asks the pinned heap for memory |
| `vortex.memory.collections_asked` | the full collections the library asked for: to give its work room, or to hand back the heap of a process at rest |
| `vortex.memory.refusals` | the times a work asked for more at once than its memory will ever have: a query failed, or one that went on with less |

`VortexDiagnostics.GetMemoryReport()` returns the same numbers at one instant, for a log line or a health page, with no listener. A handle's caches count from the moment it opens and leave the count when it is disposed. Each number is read on its own, so two of them can disagree by what moved between the reads.

A ceiling that falls while the work holds nothing is the rest growing, and its parts say which. A `container` that grows alone, outside a container, is another program taking the machine's memory. A `pinned_free` that grows with the process's age is free space the pinned heap keeps between arrays that live: the library's are slabs that fill their regions, so it comes from the host's own pinned arrays, or from a collector that spreads them over many heaps ([threads.md](threads.md#the-garbage-collector)).

## The activities

Each scan gets one activity, named `vortex.scan.typed` or `vortex.scan.tool` after the path it took,
and each write gets one named `vortex.write`. Each carries what the operation did as tags, set when it
ends:

```
activity vortex.scan.typed [Unset]: vortex.rows=100000, vortex.batches=5, vortex.requests=6, vortex.bytes_requested=194096, vortex.blocks_decoded=14, vortex.blocks_pruned=109
activity vortex.scan.tool [Unset]: vortex.rows=0, vortex.batches=0, vortex.requests=15, vortex.bytes_requested=330180, vortex.blocks_decoded=0, vortex.blocks_pruned=0
activity vortex.write [Unset]: vortex.rows=2, vortex.bytes=3148, vortex.completed=True
activity vortex.write [Error]: vortex.rows=1, vortex.bytes=0, vortex.completed=False
```

A scan over a dataset adds two tags when they apply. `vortex.lanes` is the most lanes a pass of the scan ran on at once: the lanes its admission granted and the session had free as it started, which questions beside it may have taken. `vortex.opens_in_flight` is the most of its objects being opened at once ahead of their readers. Over an object store, an object a scan opens at its turn costs it one request after another, so a scan slow over many new objects with few opens in flight waited for its objects one by one.

A write that is abandoned, or disposed without `CompleteAsync`, ends its activity with `vortex.completed=False` and the status `Error`, described as `abandoned`. Activities are children of whatever activity is current when the scan or the writer starts, so a request's trace shows the scans it ran. A scan's own work runs under its activity: the reads it asks of its source, on your loop's flow or on its lanes beside it, are made with the scan's activity current, so that an object store's requests, or the spans your own source opens, are its children. Your loop's body keeps the activity it had, between the batches as after the scan. A write's helpers run under the write's activity the same way. What the scan's work sees is the execution context of the scan's first step, the scan's activity made current in it: an `AsyncLocal` your code sets after the scan began, a logging scope or a tenant your store client reads, is not seen by the reads the scan makes from then on. Without a listener that samples the scan's activity, or with the flow of the context suppressed as the scan began, nothing is set: the scan's work runs under your loop's context as it is at each step. This holds for the scan's batches and records, its counts, its minimums and maximums and its variant paths. An aggregation, a group by or a sum makes its reads with your activity current, beside its scan's. `ExplainAsync(analyze: true)` reads statistics and zone maps without starting one, and `ExplainAsync()` reads nothing.

A dataset's commit, compaction and vacuum get one activity each, `vortex.dataset.commit` over all of
a commit's attempts, `vortex.dataset.compaction`, whose passes and commit are its children, and
`vortex.dataset.vacuum`. A compaction's passes are `vortex.dataset.compaction.write`, which reads the
inputs' rows and writes the outputs. Before it come `vortex.dataset.compaction.plan`, for a job over a
variant column, which counts each partition value's paths, and `vortex.dataset.compaction.unions`, for
a merge, which unites the dictionaries the inputs write a column against. Within it,
`vortex.dataset.compaction.slices` cuts a merge into key ranges, and after it
`vortex.dataset.compaction.index` writes a partition index. A handle opened at a location tags the
others with it:

```
activity vortex.dataset.commit [Unset]: vortex.operation=create, vortex.location=observed-dataset, vortex.outcome=applied, vortex.attempts=1, vortex.version=1
activity vortex.dataset.commit [Unset]: vortex.operation=append, vortex.location=observed-dataset, vortex.outcome=applied, vortex.attempts=1, vortex.version=2
activity vortex.dataset.commit [Unset]: vortex.operation=append, vortex.location=observed-dataset, vortex.outcome=applied, vortex.attempts=1, vortex.version=3
activity vortex.dataset.commit [Unset]: vortex.operation=append, vortex.location=observed-dataset, vortex.outcome=applied, vortex.attempts=1, vortex.version=4
activity vortex.dataset.compaction.unions [Unset]: 
activity vortex.dataset.compaction.write [Unset]: 
activity vortex.dataset.commit [Unset]: vortex.operation=compaction, vortex.location=observed-dataset, vortex.outcome=applied, vortex.attempts=1, vortex.version=5
activity vortex.dataset.compaction [Unset]: vortex.trigger=level_zero_ceiling, vortex.level.from=0, vortex.level.to=1, vortex.objects_in=3, vortex.bytes_in=6801, vortex.location=observed-dataset, vortex.outcome=applied, vortex.objects_out=1, vortex.objects_moved=0, vortex.bytes_out=1676, vortex.rows=6, vortex.version=5
activity vortex.dataset.vacuum [Unset]: vortex.dry_run=True, vortex.location=observed-dataset, vortex.deleted=0, vortex.young=0, vortex.locked=0, vortex.retained=5
```

A commit that loses all its attempts, is cancelled or fails ends with the status `Error` and is
counted with that outcome, as is a compaction that raises. A compaction its commit abandons, because
another took an input first, ends without an error: it is the price of two compactions on one
dataset, which its outcome counts.

## The event counters

The `EventSource` named `Vorticity` publishes eleven incrementing counters about the engine's inner
work: `segments-requested`, `bytes-requested`, `zones-pruned`, `zones-total`, `index-runs-read`,
`cursor-seeks`, `cursor-steps`, `count-blocks-proven`, `count-blocks-decoded`, `key-order-windows` and
`key-order-window-splits`. They answer in production what a single scan's metrics answer in a
test, above all whether an index earns the bytes it costs. Watch them with
`dotnet-counters monitor --counters Vorticity`. Nothing is paid until a listener attaches: every hook
is one flag test, and the counters are only created once a listener asks for them.

## The figures of one scan

The counters cover the whole process, while `Metrics` on a scan covers that scan alone and is
valid once its sink has run:

```csharp
Scan<Reading> scan = file.Scan<Reading>().Where(r => r.Day >= 900);
long rows = 0;
await foreach (Columns<Reading> batch in scan)
{
    rows += batch.RowCount;
}

ScanMetrics stats = scan.Metrics;
Console.WriteLine($"scan {run}: {stats.Rows} rows in {stats.Batches} batches, {stats.Requests} requests, " +
    $"{stats.BytesRequested} bytes, {stats.BlocksDecoded} blocks decoded, {stats.BlocksPruned} pruned, {stats.CacheHits} cache hits");
```

```
scan 1: 100000 rows in 5 batches, 6 requests, 194096 bytes, 14 blocks decoded, 109 pruned, 0 cache hits
scan 2: 100000 rows in 5 batches, 6 requests, 194096 bytes, 14 blocks decoded, 109 pruned, 6 cache hits
```

`ScanMetrics` is a `readonly record struct` with seven `long`s (`Rows`, `Batches`, `Requests`,
`BytesRequested`, `BlocksDecoded`, `BlocksPruned` and `CacheHits`) plus `Grouping`, which a group by
fills with a `GroupMetrics`: the groups found and the most held at once, the peak memory, the
lanes, what was written to disk and the time to the first batch. `Grouping` is null for a scan without a
group by.

`Requests` counts the segments the scan asked for, each once, including those the cache then served.
The second scan finds all 6 of its requests in the cache, where the first found none. Neither asks
for the zone maps it consults, nor for the other 6 segments its rows lie in, because those sit in the
tail the open already read and the file serves them itself. The same metrics exist on the tool
scan and on a grouped aggregation. What the scan will do before it runs is `ExplainAsync`, and
[statistics-and-pruning.md](statistics-and-pruning.md) puts the two side by side.

## The segment cache

The cache hits above come from a session given a cache of its own, opening the file through a
`FileSegmentSource`; a session given none shares the process's, `SegmentCache.Shared`, whose counters
count every session's:

```csharp
await using VortexSession session = VortexSession.Create(o => o.SegmentCache = new SegmentCache(64L * 1024 * 1024));
await using (VortexFile file = await session.OpenAsync(new FileSegmentSource(path)))
```

```
cache: 8 hits, 19 misses, 0 bytes held
```

A path passed to `OpenAsync` is memory-mapped by its first scan, unless the session's `MapFiles` is
false, and a mapping has nothing to cache: its reads never reach the cache or its counters.
`SegmentCache` exposes `CapacityBytes`, `HeldBytes`, `Hits` and `Misses` for every session that shares it. A file's
entries leave the cache when the file is disposed, which is why nothing is held at the end.
[threads.md](threads.md) explains when a cache is worth its memory.

## What it costs

Without a listener it costs nothing. A counter with no listener costs a flag check, and an activity
is only created when a listener samples the source. A scan's own `Metrics` are counted either way, since
the counters are built from them.

## Watch out

* The meter's counters carry no tags. To tell two files or two tenants apart, use one session each
  and the scan's `Metrics`, or the activities, which nest under your own.
* The scan counters are added when the scan ends.
* A scan's `Metrics.CacheHits` counts the segments the cache served to that scan alone, even while
  other scans of the session run. The cache's own `Hits` counts the whole session's.

## Run it

```
dotnet run -c Release --project samples/Vorticity.Samples -- observability
```
