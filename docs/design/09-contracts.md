# Library contracts: concurrency, parallelism, versioning, threat model, observability, licensing

The promises made to a caller, as opposed to the promises made about bytes, written down once so
that each one is not deduced differently at each call site.

## 1. Concurrency and thread safety

| type | contract |
|---|---|
| `VortexSession` | thread-safe, and meant to be shared by every request of a process. Its options are frozen when `Create` returns, and `VortexSession.Default` is immutable. Disposing it while a file it opened is still open throws `InvalidOperationException` naming the file |
| `VortexFile` | thread-safe. Concurrent scans of one open file are expected, and its footer, layout tree, index directory and the runs it caches are immutable or published once |
| `ISegmentSource` | implementations must be thread-safe, and the built-in ones are |
| `SynopsisCache` | thread-safe, shared by every scan of its session. One cache owns its directory through a lock of the operating system, so a second one on the same directory, in the process or another, throws `InvalidOperationException`; caches that share a root (`OpenShared`) each own a directory under it and read the others'. Its entries survive it: the next cache that opens the directory finds them. A region read from the disk is checked against its checksum every time, a page of a dataset's tree against its hash, and a torn one is read again from the store |
| `Scan<TRecord>`, `Scan` | single use, one thread. Composition returns the same builder, so build it on one thread, then run one sink. A second sink throws `InvalidOperationException`. `ExplainAsync` may be called before the sink |
| `GroupedScan<TRecord, TKey>`, `Aggregation<T>`, `Aggregation`, `Projection<T>`, `Projection`, the `Scan<TRecord>` of a result | single use, one thread, like the scan they are built on. Enumerating one runs its query once, and a second sink throws `InvalidOperationException` |
| the scan's enumerator | one consumer, as the language requires |
| `Columns<TRecord>`, `Column<T>`, `BatchView` | bound to the loop body, enforced by the compiler. They are `ref struct`s valid until the next `MoveNextAsync` or `DisposeAsync`, and cannot be stored, captured or carried across an `await`. The one escape the compiler does not see, a span copied into a variable declared outside the loop, is caught by analyzer VX1001 |
| `RecordBatch` | owned by its consumer, and not thread-safe. It may be handed to another thread (through a channel, for instance) and disposed there, and its spans become invalid with it |
| `KeyCursorBuilder<TKey>`, `KeyCursor<TKey>` | not thread-safe, like the scan |
| `ColumnsBuilder`, `ColumnBuilder<T>` | one thread. The builder a writer hands out belongs to the writer and is reused after every `WriteAsync` |
| `VortexFileWriter` (an append included), `VortexFileIndexer` | one writer per file. An append is not atomic, and `VortexFileRepair` truncates a torn one |
| `ScanPlan`, `CountPlan`, `OrderPlan`, `KeyPlan`, `ScanMetrics`, `WriteReport` | immutable records |
| decoders and kernels | pure functions over borrowed memory, with no shared mutable state |

## 2. Parallelism

A question goes as fast as the cores it may use, and a server running 200 of them at once has no more
cores than one question has. So the cores are a budget of the session, which all of its work shares,
and not a number each scan takes for itself:

- `VortexSessionOptions.MaxDegreeOfParallelism` is that budget. Unset, or 0, it is the cores the
  process has: the machine's, a container's limit rounded up to a whole core, or the ones the process
  is bound to (`Environment.ProcessorCount`). On Linux they are read again every second, and the budget
  follows a container given more or fewer while it runs. `VortexSession.Default` has them too.
- Every session left unset shares one budget, the process's, so that two of them take the machine once
  and not twice. A session given a number has as many lanes of its own, beside the others'.
- `VortexSession.MaxDegreeOfParallelism` changes the budget of a session while it works. More lanes go
  at once to the flows that wait for one; fewer, and the flows on those past the number stand aside at
  their next safe point, and queue. A question keeps the number of pieces it was cut into as it
  started. A session that goes from the process's lanes to its own, or back, does so for what starts
  from then on.
- The degree is where every scan and every writer of the session starts, which suits a host that
  decides its cores at start-up rather than at a hundred call sites.
- A ratio against another reader only means something at equal threading: the benches ask for one lane,
  or for the number they print.
- A single call may override it: `ScanOptions.DegreeOfParallelism` for one scan and
  `VortexWriteOptions.DegreeOfParallelism` for one file, where 0 takes the session's.
- The degree counts cores at work, not threads asked for, and all of the session's work together:
  its lanes, as many as the degree, are taken by the callers' questions, by the writers' calls and helpers, by
  the scans' decodes ahead of their consumers and by the compaction jobs. Fifty questions at once in
  a session of four compute on four cores.
- A question computes on a lane from the moment a caller awaits a step of it, the next batch of a
  scan or the answer of a count, to the end of that step. The step waits for a lane when none is
  free, behind those that wait already, and holds none while the caller has the batch in hand. A
  scan at 1 decodes on the lane of its caller's step alone.
- A call on a writer does the same from where it hands rows on: a call that only leaves them in the
  writer's builder takes no lane. The copy of a caller's records into the builder's columns runs on
  the caller's thread, before the call returns, and is not counted: it is as the code that made them.
- A compaction job holds one lane for its own flow for as long as it runs.
- A lane is held to compute and never to wait. A flow gives its own back while it waits for the
  store, the scratch, memory, or another flow, and takes it again as the wait ends, whether one is
  free or not: it may hold a gate that another flow with a lane waits for, so it cannot queue there.
  The lanes held may pass the degree by that, for as long as it takes one of them to come back: none
  goes to a new step meanwhile. What holds a lane takes another only when one is free now, or does
  the work itself.
- Between two batches, or two runs of a job's merge, where the flow holds nothing another waits for,
  it gives its lane to the steps that wait for one once it has had it for 10 ms, and queues behind
  them. A long group by or a compaction leaves a short count its turn, and a helper leaves the rest
  of its work to the others.
- A scan decodes its splits side by side, each on a context and arenas of its own with nothing
  shared, and still delivers its batches in row order. A split's reads go out on no lane, since they
  wait for the store and not for a core; its decode takes a lane of the session's, or is left to the
  consumer, which decodes a split read that no lane took when it reaches it. A split that costs less than the hand-offs
  to a lane and back, a column of a few thousand values read from a local file, is decoded on the
  caller's thread instead, from the first split when it looks small until one costs more, which a
  lane would then take. A take, whose splits are many and small, keeps
  up to three per lane decoded ahead of its consumer, so the lanes that finish first do not wait for
  the slowest, and its degree still bounds how many decode at once.
- A streaming query runs on that ordered stream of batches, with its decoding in parallel. A blocking
  aggregation keeps a state per group on each lane and merges the lanes' states one part of the key
  space at a time, as tasks it awaits, never a thread blocked on another. The design (see
  [parallelism and the merge](16-queries.md#94-parallelism-and-the-merge) and
  [memory](16-queries.md#95-memory)) folds each lane's rows into a cache of bounded capacity and holds
  every group once, in sub-tables of 256 parts. Its answers are the same bits at every degree, float
  sums included, and stay so at every cache capacity and every merge order.
- A dataset opens its objects ahead of the one being read, as many at once as the session reads at once whatever the degree, and reads them side by side. An open is a wait on the store, and takes no lane: the degree bounds what computes.
- A writer summarizes its columns, chooses and compresses a chunk's columns and compresses a
  column's zstd frames on its threads, and writes the blobs in column order on the calling one. The
  file is the same bytes at any degree.
- I/O concurrency is separate and always on. The batch read of the I/O interface issues overlapping
  reads whatever the degree, because hiding latency is the point on an object store. It is bounded
  per session by `MaxConcurrentReads`, 128 by default, across every scan of every file. A mapped file
  and bytes in memory have no reads to bound.

[threads.md](../guide/threads.md) shows what each one costs and when parallelism pays off.

## 3. Versioning

The library follows semantic versioning, with each level spelled out, since a format library's
version has two axes: its API and the format it understands.

| change | level |
|---|---|
| reading a newly frozen upstream edition (more ids) | minor |
| an encoder for an encoding already decoded | minor |
| a case that threw `VortexFormatException` now throwing `VortexUnsupportedException` | minor |
| dropping or adding a target framework | major |
| changing the lifetime of borrowed spans | major |
| changing the default write edition | major, since it changes who can read the output |
| the row encoding's bytes following upstream | not applicable, see below |

The default write edition is `VortexEditions.Default`, and it is not the newest by definition. It is
the edition the most widely deployed Rust reader accepts, chosen per release and named in the release
notes next to the minimum Rust version that reads it (`VortexEditions.MinimumRustVersion`). Today it
is `core2026.08.3`, read by Vortex Rust 0.85.0 and later, the first edition with `vortex.uuid`,
without which a `Guid` column cannot be written.

The row encoding ships separately, in `Vorticity.RowEncoding`, versioned `0.x` and marked
experimental. Upstream reserves the right to change its bytes between releases, and binding it into
a stable core would force a choice between breaking this library's semver and diverging from Rust,
which would lose the byte-exactness that is the whole point of the feature.

Each release records the Vortex version its corpus was generated with and the highest edition it
reads. That pair, more than the version number, is what a user needs.

## 4. Threat model

It fits in two sentences, because the alternative is an unbounded promise:

1. Malformed input (bad offsets, truncation, out-of-range fields that memory depends on, exceeded
   caps) produces a clean `VortexFormatException` or `VortexUnsupportedException`, with no
   out-of-bounds access, no unbounded allocation and no hang. Fuzzing enforces it.
2. Well-formed but lying input (a valid structure over false statistics) may produce wrong results,
   as in every format with embedded statistics, Parquet included.
   `VortexOpenOptions.VerifyStatistics` trades throughput for validation when the producer is not
   trusted (see [untrusted hints](08-semantics.md#5-untrusted-hints-a-three-class-policy)). An index
   that lies costs pruning, never rows: its regions carry checksums, and a region that fails claims
   nothing (see [the directory and the runs](10-indexes.md#3-the-directory-and-the-runs)).

Not claimed: protection against resource exhaustion below the configured caps, or any
confidentiality for a plain file. A sealed file, dataset or scratch file has the confidentiality and
the integrity that [18-encryption.md](18-encryption.md#1-what-it-protects-and-from-whom) describes.

## 5. Observability

There are three channels, each free when nobody listens.

The first is a meter and an activity source, both named `Vorticity` (`VortexDiagnostics`), which
OpenTelemetry and `dotnet-counters` read without an adapter. Each instrument is created on its own,
so a listener that enables one only pays for that one:

| instrument | diagnoses |
|---|---|
| `vortex.scan.rows` | rows delivered |
| `vortex.scan.requests`, `vortex.scan.bytes_requested` | what the scans asked their sources for, which shows read amplification against the plan's `BytesToRead` |
| `vortex.scan.blocks_decoded`, `vortex.scan.blocks_pruned` | whether pruning works at all |
| `vortex.cache.hits`, `vortex.cache.misses` | whether the session's segment cache does anything |
| `vortex.synopsis_cache.hits`, `vortex.synopsis_cache.misses` | how often the synopsis caches on the local disk answer for the store |
| `vortex.synopsis_cache.peer_hits` | the hits a cache that shares a root served from the directory of another cache of the root |
| `vortex.synopsis_cache.bytes_from_disk`, `vortex.synopsis_cache.bytes_from_store` | the bytes they served, and the bytes the store sent them |
| `vortex.synopsis_cache.evictions`, `vortex.synopsis_cache.refused` | the regions dropped past their capacity, and those larger than it |
| `vortex.synopsis_cache.corrupt` | regions whose file failed its checksum, dropped and read again |
| `vortex.synopsis_cache.held` | the bytes they hold on the disk |
| `vortex.write.bytes` | bytes the writers handed to their sinks |
| `vortex.dataset.commits`, by `vortex.operation` and `vortex.outcome` | how the commits of datasets end: applied, nothing to do, lost, cancelled or failed |
| `vortex.dataset.commit_attempts`, by `vortex.operation` | the conditional creations commits sent, whose excess over the applied commits is the rebases, the measure of contention |
| `vortex.dataset.compactions`, by `vortex.trigger` and `vortex.outcome` | how often compaction runs, and how often a job is abandoned, the measure of competing compactions |
| `vortex.dataset.compaction.bytes_read`, `vortex.dataset.compaction.bytes_written`, by `vortex.trigger` | what compaction reads and rewrites, abandoned jobs included, which is the write amplification of the datasets |
| `vortex.dataset.vacuum.objects_deleted` | what vacuums deleted, a dry run's nothing |
| `vortex.dataset.retired_held` | what reads of earlier versions keep open of what later commits replaced, which only grows under a read that never ended |

A scan is one activity, `vortex.scan.typed` or `vortex.scan.tool`, tagged when it ends with its rows,
batches, requests, bytes requested, and blocks decoded and pruned. A write is one activity,
`vortex.write`, tagged with its rows, its bytes and whether it completed, and marked as an error when
it is abandoned.

A dataset's commit is one activity, `vortex.dataset.commit`, over all its attempts, tagged with its
operation, its attempts, its outcome, the version it created or found, and the dataset's location
when the handle was opened at one. A compaction is one activity, `vortex.dataset.compaction`, its
commit's the child of it, tagged with its trigger, its levels, the objects and bytes it read and
wrote, and its outcome. A vacuum is one, `vortex.dataset.vacuum`, tagged with what it deleted, kept
as too young, found locked and retained, and whether it was a dry run. A commit or a compaction that
raises is counted and marked as an error all the same, since the share of rebases or of abandoned
jobs would otherwise be wrong when contention runs high, which is when it is wanted.

A dataset's location tags its activities and never a counter. A process may hold a hundred thousand
datasets, and a tag per location would make a series per dataset in every dashboard. A counter's tags
take a handful of values each. A dataset's compaction lag has no counter either, since the library
keeps no list of the handles a process holds: `VortexDataset.Lag` says it for one dataset, for the
application to export where it cares. Every instrument is touched once per commit, compaction or
vacuum, never per batch of rows, and when nothing listens the dataset's telemetry allocates nothing.

The second is an event source, `Vorticity`, whose polling counters say whether an index earns its
bytes: `segments-requested`, `bytes-requested`, `zones-pruned`, `zones-total`, `index-runs-read`,
`cursor-seeks`, `cursor-steps`, `count-blocks-proven`, `count-blocks-decoded`, `key-order-windows`
and `key-order-window-splits`. Its `segments-requested` and `bytes-requested` count the same requests
as the meter's `vortex.scan.requests` and `vortex.scan.bytes_requested`, from the one hook a scan
calls as it asks.

The third works per query: a scan's `ExplainAsync` is its plan before it runs, and its `Metrics`
the same quantities measured afterwards ([observability.md](../guide/observability.md)).

## 6. Licensing and attribution

Vorticity is licensed under Apache-2.0 (`LICENSE` holds the canonical text).

Upstream material arrives under two licenses, which Vortex's `REUSE.toml` splits:

| upstream material | license | what this repository does with it |
|---|---|---|
| source tree, including the `.fbs` and `.proto` schemas and the format constants | Apache-2.0 | schemas vendored verbatim under `spec/`, constants transcribed into `docs/` |
| documentation at docs.vortex.dev and upstream `docs/` | CC BY 4.0 | condensed and adapted throughout `docs/` |

Two obligations apply, and both are met in `NOTICE`:

1. Apache-2.0, section 4(c): the vendored schemas keep their SPDX copyright and license headers, and
   `NOTICE` lists each vendored file against its upstream path.
2. CC BY 4.0: adapting the upstream documentation requires attribution, a link to the license, and
   an indication that changes were made, which citing the source alone does not provide.

`NOTICE` also records, per component, whether it was reimplemented from the specification or
translated from reference code. Only the second inherits the upstream license's attribution
requirements. Reimplementation from the specification is the rule, with the reference consulted for
semantics.

"Vortex" is a trademark of LF Projects, LLC. Vorticity is an independent implementation, not
affiliated with or endorsed by the Vortex project, and says so at the top of `NOTICE` and of the
benchmark page.
