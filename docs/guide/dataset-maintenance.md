# Dataset maintenance

Compact, vacuum, verify and index a dataset, and see what each operation costs in store requests.

```csharp
await using CountingObjectStore store = new CountingObjectStore(new MemoryObjectStore(), ownsInner: true);
await using VortexDataset dataset = await VortexDataset.CreateAsync(store, Reading.Schema, new DatasetOptions
{
    Layout = new DatasetLayout { SortKey = [LayoutValue.Column(Reading.ColumnNames.Day)] },
});

const int Appends = 10;
for (int i = 0; i < Appends; i++)
{
    await using ObjectDraft draft = dataset.StartObject();
    await draft.Writer.WriteAsync<Reading>(Rows(i * 5_000, 5_000));
    await dataset.AppendAsync(draft);
}

store.Reset();
CompactionPlan plan = await dataset.PlanCompactionAsync();
```

```
after 10 appends: version 11, 50000 rows, 10 objects, lag 2
plan: work True, style Leveled, keyed True, lag 2, objects by level [10], bytes by level [137031]
  job: level 0 to 1, LevelZeroCeiling, 10 objects, 50000 rows, 137031 bytes, target 131072
  cost: 0 requests (0 read, 0 head, 0 put, 0 delete, 0 list), 0 dependent steps, 0 bytes read, 0 written
```

Appending is cheap, but it leaves a dataset in poor shape: many small objects, and every old version
still holding on to its own. The operations on this page put it back in order, and the last one gives
it indexes it was written without. None of them runs by itself. They are the caller's background job, and the dataset only reports how far behind
it is. Like everything in `Vorticity.Dataset`, they are experimental (see [datasets.md](datasets.md)).

## Compaction

This dataset has a sort key and no partition, so its jobs keep levels of objects disjoint by key. A
partitioned dataset merges objects of one size class within each partition and consolidates a
partition once it receives no more rows, as [dataset-layout.md](dataset-layout.md) shows; the calls
on this page run both.

Appends land in level 0, which can hold eight objects before compaction has work to do. `Lag` is how
far past that ceiling it is. Here ten objects give a lag of 2, and every lookup by key touches the
two extra objects until compaction catches up.

You can ask before doing anything. `PlanCompactionAsync` reads the top page of each level, which the
version's header carries or the handle already holds, and only descends to the objects a job would
take. Here that costs no request at all, and two requests over 125 000 objects. `HasWork` answers
the question, and `Job` describes the one job it would run: the levels it moves between, what
triggered it, the objects, rows and bytes it would read, and the size of the objects it would write.

```csharp
CompactionResult? compacted = await dataset.CompactAsync();
```

```
compacted: version 12, Applied, level 0 to 1, 10 objects in and 3 out, 137031 bytes in and 90644 out, 50000 rows
  cost: 14 requests (10 read, 0 head, 4 put, 0 delete, 0 list), 14 dependent steps, 137031 bytes read, 91453 written
now: 3 objects, lag 0; again: nothing to do
```

Ten objects became three, and 137 031 bytes became 90 644. The same 50 000 rows take a third less
space, because the column encoders do more with 50 000 rows at once than with 5 000. Small appends
cost size, and compaction wins it back.

`CompactAsync` runs one job and returns `null` when none is due. A caller that wants the dataset
back within its bounds calls it in a loop, so no single call rewrites gigabytes. With a sort key and
no partition the style is `Leveled`: the levels above 0 hold objects with disjoint keys, so a lookup
by key touches at most one object per level. Otherwise it is `Tiered`: objects of one size class
merge within their partition, which rewrites each row less often, and a calm partition is
consolidated into objects disjoint by key. `CompactionOptions` sets the level 0 ceiling, the fan-out
between levels and the size of a level 1 object. `Outcome` says whether the commit applied, or
whether a concurrent writer had already done the work.

Level 0 goes to the first level large enough to hold it. The ten appends here, 134 KiB, fit in level 1, which holds ten objects of 128 KiB, while a load of gigabytes skips the levels it would only overflow and is written once. A dataset that takes many small commits therefore pays for each one a merge into a level a few times its size, never a merge into the levels that hold most of its rows. An output object holds at most the layout's `ObjectBytes` of data, 1 GiB by default, reached at level 5 and above with the default target of level 1. A job reads what an object holds as it writes it, at ends of groups of rows it asks the object's writer for, and seals the object once its data reaches its target within a thirty-second, whatever its columns compress to.

When a level above 0 grows past its size, it gives up one object, which is merged into the next
level with the objects there whose keys it overlaps. By default it picks the largest object, the one
that pushes the level furthest over its size. `CompactionOptions.Pick = CompactionPick.RoundRobin`
takes instead the object after the one the level's previous job took, wrapping around at the end,
so that rewrites sweep every key in turn as LevelDB does. On ten million rows and 30 000 small
commits it wrote 6 % more than the largest-first default, which is why leveled datasets do not use
it. Tiered datasets do, because their job concatenates a run of one level's objects, and finding the
run after the pointer costs a page where finding the longest run means reading every leaf.

When nothing in the next level overlaps the object that goes up, the job moves it there whole: its
entry changes level, and no row is read or written. A merge of it alone would have written the same
rows into one object of the same bounds. `CompactionResult.ObjectsMoved` says how many objects a job
moved, and those count in neither `BytesIn` nor `BytesOut`. An object keeps being rewritten when it
holds marks or fragments to fold, or a schema older than the dataset's, since a rewrite is what
brings it to the current one. Keys that arrive in order, as when time leads the sort key, never
overlap, so every row is rewritten once, by the merge that takes it out of level 0: on a stream of a
thousand appends at the tail, compaction wrote half the bytes it wrote without the moves.

A dataset without a sort key or a partition concatenates a level's objects into the next one, in
their order. An object already at least half the size the next level aims at moves there whole too,
since a concatenation would only cut it or write it again: the levels past the cap on an object all
aim at the cap, and an append of half the cap or more climbs them without a row rewritten. Over the
life of such a dataset,
compaction wrote 58 % fewer bytes with small appends and 80 % fewer with large ones, its objects
ending a tenth under their target rather than at it.

Compaction writes only the live rows. Rows a delete marked in an input object disappear with it, and
the outputs carry no marks. An object whose marks reach half a delete's limits (a sixteenth of its
rows, or half of its vector's bound, a thousandth of its bytes and at least a kilobyte) is
rewritten alone in its level by a job whose `Trigger` is `Marks`. Those jobs come after the level
limits and before the fragments, the most marked object first.

An object a job writes, of a mebibyte or more, also keeps what aggregations answer from without its
rows: the counts of each column whose values repeat and the statistics of its blocks, computed as the
rows go out, with no pass of its own (see
[How an aggregation is answered](datasets.md#how-an-aggregation-is-answered)). Nothing a question
reads is kept for the next: what answers a question is what the writes left. A vacuum deletes the
partials an earlier version learned of questions and kept under `learned/`, which nothing reads now.

When the application owes the erasure of deleted rows within a delay, it declares the delay when it
creates the dataset:

```csharp
await using VortexDataset events = await VortexDataset.CreateAsync(store, Event.Schema, new DatasetOptions
{
    Layout = new DatasetLayout { SortKey = [LayoutValue.Column("At")] },
    ErasureDelay = TimeSpan.FromDays(30),
});
```

An object is then rewritten without its deleted rows once its oldest mark is fifteen days old, by a
job whose `Trigger` is `Erasure`, and its vector's size alone no longer triggers anything. The old
object stays readable by the versions the retention keeps, and a vacuum deletes it after them: the
rows are gone from the store within the delay plus the retention. A dataset on a locked store refuses
a delay. A compaction that read an object before a delete marked rows in it finds the object's entry
changed when it commits, and ends `Abandoned` rather than bringing those rows back.

## Verify

```csharp
DatasetVerification verified = await dataset.VerifyAsync();
DatasetVerification since = await dataset.VerifyAsync(since: checkedAt);
```

```
verify: holds True, 3 objects, 1 commits, 1 pages, 0 fragments, 0 unhashed, 0 problems; cost: 17 requests (13 read, 4 head, 0 put, 0 delete, 0 list), 17 dependent steps, 274130 bytes read, 0 written
verify since 12: holds True, 1 objects, 1 pages; cost: 15 requests (13 read, 2 head, 0 put, 0 delete, 0 list), 15 dependent steps, 33153 bytes read, 0 written
```

`VerifyAsync` checks the version's tree pages, objects and index fragments against what their
references promise, and reports every problem instead of throwing. `Problems` is a list of
sentences, empty when `Holds` is true. Each object is hashed and compared with the hash its entry
records. `Unhashed` counts the imported objects whose entry records no hash, and for those only the
length is checked. An object a delete marked has its counts of the deleted rows recounted from the
rows its vector names, and every rollup's object is checked to be in the store at its length. `since`
skips what an earlier, trusted version shares with this one: after one more append it read 33 153
bytes, where a full verification read 274 130.

## Vacuum

Old versions keep their objects readable. Vacuum deletes what no version inside the retention window
still references:

```csharp
VacuumResult today = await dataset.VacuumAsync(new VacuumOptions { DryRun = true });

VacuumOptions later = new VacuumOptions { TimeProvider = new Later(TimeSpan.FromDays(8)), DryRun = true };
VacuumResult dry = await dataset.VacuumAsync(later);
VacuumResult done = await dataset.VacuumAsync(later with { DryRun = false });
```

```
vacuum today, dry run: 0 would go, 0 too young, 13 versions retained, window 7.00:00:00; cost: 18 requests (13 read, 0 head, 0 put, 0 delete, 5 list), 18 dependent steps, 42070 bytes read, 0 written
vacuum in eight days, dry run: 21 would go, 1 retained, 2 pages read; cost: 7 requests (2 read, 0 head, 0 put, 0 delete, 5 list), 7 dependent steps, 1592 bytes read, 0 written
vacuum in eight days: 21 deleted (11 commit objects), latest version 13; cost: 9 requests (2 read, 0 head, 0 put, 2 delete, 5 list), 9 dependent steps, 1592 bytes read, 0 written
and the data: 55000 rows, 4 objects
```

Today nothing goes, because every version is younger than the window. The window is seven days
unless `DatasetOptions.RetentionWindow` set another when the dataset was created, and
`RetainedVersions` keeps a number of versions whatever their age. Eight days later only the latest
version is kept and 21 objects go: the ten data objects compaction replaced, and eleven of the
twelve superseded commit objects. The twelfth still holds pages the latest version reads. A commit
object that holds a delete's vector of positions, or its counts of the rows it marked, is kept the
same way while a retained version names them, and the rollups a retained version names stay with it.

`VacuumOptions.TimeProvider` is the clock vacuum measures ages against. That is how the sample
jumps past the window, and how you can test your own retention, on a store no writer commits to
meanwhile, since a clock that far ahead takes the objects of a writer in flight. In production it
must agree with the store's clock, since the ages it compares are the store's timestamps. Deletes go
out in batches, two requests for twenty-one keys here, and the listings say when each object was
written, so none needs a head request.

Run a dry run first. `Deleted` lists what would go, commit objects first. `Young` lists the
unreferenced objects kept because they may belong to a writer still in flight, and `Retained` the
versions kept. On a store under a retention lock, `Locked` lists what is past the window but still
under the store's lock or a legal hold, and `NextUnlock` says when the first of it may go, so the
next vacuum after that date takes it.

## In the background

The library starts no thread of its own. Compaction in the background is a loop that runs until it
is cancelled, hosted wherever you like: a hosted service, a worker, a console.

```csharp
using CancellationTokenSource stop = new CancellationTokenSource();
Task loop = dataset.RunCompactionAsync(
    new CompactionSchedule { Idle = TimeSpan.FromMilliseconds(10), Progress = new Counting(() => Interlocked.Increment(ref ran)) },
    stop.Token);
```

```
10 more appends: 14 objects, lag 3
stopped: 1 compactions, 13 objects, lag 0
```

Each turn refreshes the handle (one round trip), plans, and runs the job that is due. When nothing
is due, the first loop (`Loop` 0) sums the counts of the deepest level's new runs of objects into
rollups (`RollUpAsync`, see [Rollups](datasets.md#how-an-aggregation-is-answered)), reading no row,
deletes what its jobs replaced once no retained version reads it, runs a vacuum when one is due,
then sleeps for `Idle`, a minute by default, and asks again.

The first loop runs the vacuum itself: within its first four idle turns, at a point drawn at random so
that loops started together spread, then every half of the retention window, a quarter either way.
The vacuum is what deletes the commit objects of the versions past the window, which no job can tell
apart, and what a crash or a closed handle left behind. `CompactionSchedule.VacuumEvery` sets another
period, and `Timeout.InfiniteTimeSpan` turns it off for an application that runs its own. A vacuum
that fails ends its activity, `vortex.dataset.vacuum`, as an error, and the loop goes on. No loop
vacuums a dataset on a store under retention locks, where a vacuum asks for a head per object to read
its lock: run it yourself there. `BytesPerSecond` paces the loop:
after a job it waits until what the job wrote fits the rate, which leaves the store's bandwidth to
the writers. The task ends with `OperationCanceledException` once the token is cancelled, or with
the exception a job raised, which the host catches before starting the loop again.

A loop runs the same jobs as `CompactAsync`, so it is safe against every writer and every other
loop. What several loops on one dataset can waste is a job that two of them run at once, which one
commit then abandons. When several processes write one dataset, give its compaction to a process of
its own that runs the dataset's only loop, and leave inline compaction off in the writers
(`InlineCompactionBytes` is 0 by default). Two compactions then never run at once on the dataset.
Loops that know about one another can share a dataset all the same, and say so with `Loops` and
`Loop`. Under tiers each partition is dealt to one loop by the hash of its value, and under levels each loop takes the due job ranked at its index, so no two loops take one job.

To follow compaction from a dashboard, listen to the meter `Vorticity` (see
[observability.md](observability.md)). `vortex.dataset.compaction.bytes_written` over the bytes the
writers append is the write amplification, `vortex.dataset.compactions` with the outcome `abandoned`
counts the jobs two compactions ran at once, and `vortex.dataset.commit_attempts` past the applied
`vortex.dataset.commits` counts the rebases. A dataset's own lag is `VortexDataset.Lag`, which a host
exports for the datasets it watches, and each compaction is an activity, `vortex.dataset.compaction`,
tagged with its levels, its bytes and its outcome.

## In the writer's commit

A dataset with a single writer and no spare process can let the writer keep level 0 in check.
`DatasetOptions.InlineCompactionBytes` makes a commit that pushes level 0 past its ceiling merge it
into the next level before returning, as long as the job reads no more than that many bytes. The
merge's latency lands on that one commit, and larger jobs are left to another driver. The commit
stands whatever happens to the merge, and a failed or cancelled merge leaves level 0 to the next
commit.

## Indexing after the fact

A filter you find you need after months of data does not need the data rewritten.

```csharp
IndexingResult indexed = await dataset.IndexAsync(IndexPolicy.None.Bloom(Reading.ColumnNames.Celsius));
long none = await dataset.Scan<Reading>().Where(r => r.Celsius == 25.15).CountAsync();
```

```
indexed: 13 objects, 0 left, 2 walks, 2 commits, 53758 fragment bytes, version 26; cost: 90 requests (86 read, 2 head, 2 put, 0 delete, 0 list), 90 dependent steps, 2018162 bytes read, 60139 written
a temperature no row holds: 0 rows; cost: 26 requests (26 read, 0 head, 0 put, 0 delete, 0 list), 26 dependent steps, 799498 bytes read, 0 written
the same without the indexes and the objects' counts: 0 rows; cost: 35 requests (35 read, 0 head, 0 put, 0 delete, 0 list), 35 dependent steps, 1327150 bytes read, 0 written
```

The first commit gives the index to the dataset, not to a handle. From that version on, every write
and every compaction builds it into the objects it writes, whatever its own options and its budget
say, so a compaction loop in another process, which never heard of the filter, does not drop it.
Then each object written before takes an index fragment, kept in a commit, a batch of objects per
commit (`IndexingOptions.ObjectsPerCommit`, 64 by default). The second walk found nothing more to
index and ended the call. A temperature inside every object's bounds is then refused by each object's
filter, which comes with the object's open, before its column is read: a handle that holds none of
the objects reads 799 KB in 26 requests, where without the filters, and without the counts the
objects keep, which would answer it too, it reads 1.3 MB in 35. An object smaller than the tail an
open reads, 64 KiB, is read whole either way.

The indexing runs beside the writers and the compaction loop, and every version it commits answers as
the dataset did before. A compaction that started before its first commit may still write an object
without the index, and the next `IndexAsync` finds it. Two indexings of two columns at once keep both. An
object written by another writer carries no identity to bind a fragment to, and `ObjectsLeft` counts
it until a compaction rewrites it with the index. The indexes are on one column each: a composite key
is refused, since its encoder lives in a handle's options.

## Expiry

An expiry drops old data without reading it: every object a filter covers whole goes in one commit.

```csharp
DateTimeOffset cutoff = DateTimeOffset.UtcNow - TimeSpan.FromDays(30);
RowChangeResult expired = await dataset.ExpireAsync<Request>(r => r.At < cutoff, ct);
```

It is decided from the objects' summaries in the dataset's tree, with no data object read, and
`expired.Rows` says how many rows went. An object that holds rows on both sides of the bound stays
whole, so a row may outlive the bound. Under a partition every object holds rows of one partition
value, so a bound on the partition's column covers whole objects up to the value it falls in: under a
partition by day, a row outlives the bound by a day at most. To drop rows exactly, delete them
(`DeleteAsync`), which opens the objects that straddle the bound and marks their rows. A filter on a
text covers no object, since an object's summaries bound numbers and times, not texts. Expiry, like a
delete, leaves the bytes to vacuum.

## What each costs

Measured above with `CountingObjectStore`, on a dataset of one object after compaction:

| | requests | what they are |
|---|---|---|
| `PlanCompactionAsync` | 0 | the header the handle holds |
| `CompactAsync` | 14 | every input object read, three objects written, one commit |
| `CompactAsync`, a move | 1 to 2 | the object's tail, to know its schema, unless the handle holds it open, and one commit |
| `VerifyAsync` | 17 | every object hashed, every page read |
| `VerifyAsync(since)` | 15 | what the earlier version does not share |
| `VacuumAsync` | 7 to 18 | the listings, the commit object of each retained version read whole, side by side, the pages of older versions the oldest still names, the deletes in batches |
| `IndexAsync` | 90, for thirteen objects | per walk a refresh, then per object its tail and its index directory, its columns read for a fragment, and one commit per batch |

`DependentSteps` is the number that sets latency: the round trips that had to wait for the previous
one. On a store where a request costs 30 ms, it is what a job takes. See
[object-store.md](object-store.md).

## Sizing a maintainer

A process that runs a dataset's jobs, a maintainer, needs three things sized: its memory, its scratch
and its window.

| | what the library does with it | how to size it |
|---|---|---|
| The container's memory limit | The process's limit is seven eighths of the collector's heap, three quarters of the container's limit, or of the limit the host sets outside a container ([threads.md](threads.md#the-memory-limit)). The jobs' budget is half of it by default (`VortexSessionOptions.JobMemoryBudget`), and a job's blocks never pass it: a job that would is given up and a job of half as many inputs runs instead. | 2 Gi at least. Under 2 Gi the jobs' budget is 672 MiB, which holds the merge of a few dozen inputs of metric records. Give the maintainer a process of its own, not one that answers questions too. |
| The scratch | A job that reads 16 MiB or more from an object store copies its inputs there, one request each, and reads them from the disk. It refuses to start without room for them. A dataset on the local disk reads its inputs in place. | A `ScratchDirectory` on an `emptyDir` on disk, or on a volume, never on memory (`medium: Memory`). A few times the bytes of the largest job, which is an object's size (`DatasetLayout.ObjectBytes`, 1 GiB by default) for a piece of a consolidation. Set a `ScratchBudget` at the volume's limit less what else writes there. |
| The retention window | A job deletes what it replaced once the version before it is past the window. A job, or a piece of a consolidation, reads no more than it can commit in a quarter of the window. | At least four times the longest piece at the rate your jobs run, and no longer than your readers need: 15 minutes for a pipeline whose readers refresh often. |

```csharp
await using VortexSession session = VortexSession.Create(options =>
{
    options.ScratchDirectory = "/scratch";                         // an emptyDir on disk
    options.ScratchBudget = new ScratchBudget(16L << 30);          // the volume's limit, less what else writes there
});
```

What a maintainer catches up with is measured with `--micro backlog` (`bench/README.md`) on one core of an Apple M4 Pro. Under a limit of 2 GiB, a backlog of metric records of 25 GB, 4.2 billion rows in 13 000 appended objects, compacts in tier merges of 77 objects and 25 million rows each, 54 seconds a merge, about 460 000 rows a second, and the process's resident memory never passes 1.24 GiB. A backlog of 194 MB compacts in 50 seconds under 2 GiB, 48 under 4 GiB and 35 under 8 GiB. On one core, the rate, not the memory, decides how large a backlog a maintainer catches up with, and how long its longest piece takes against the window.

A job takes the session's degree (`VortexSessionOptions.MaxDegreeOfParallelism`, the cores the process has unless you set it), one job at a time: its inputs decode on lanes of their own, its blocks are assembled and go through its writer on the others, while the merge picks their rows on one thread. The consolidation of 74 appends of metric records, 51.84 million rows, takes 8.6 seconds under 2 GiB at degree 14 on the same machine, 6 million rows a second. A maintainer on many cores can turn off the thread pool's idle spin, 4 to 8 % of a job's processor samples at degree 14, which a write gave up for a quarter less processor and the same speed ([threads.md](threads.md#the-thread-pools-idle-spin)).

At degree 14 under 2 GiB, a backlog of metric records of 26.9 GB, 1.13 billion rows in 37 650 appended objects of 30 000 rows, compacts in 1 605 tier merges and 23.5 minutes: 3.2 billion rows rewritten, 2.3 million rows a second, 3.5 cores busy on average, and the bytes written 0.97 times the backlog's. Three quarters of that time goes to the first merges, of 24 to 69 appended objects each, which run at a million rows a second on two or three cores: an appended object of 30 000 rows holds about 8 MiB in a merge, which caps a merge at about 50 of them under the jobs' budget of 672 MiB. The merges of 20 million rows and more run at 6 million rows a second on six cores. At scale, what bounds a maintainer is the width of its first merges more than its cores.

The vacuum stays for what the jobs do not delete: the objects of a job that died before its commit,
what a closed handle left noted, and the commit objects. A maintainer's loop runs it every half
window. If you compact by hand rather than with the loop, run it at a low pace, every few hours.
What the bucket holds at rest follows the window first: commit objects are kept for the versions
inside it, so a window of 15 minutes keeps a quarter of what a window of an hour keeps, and the
loop's vacuum lets it pass the window by half a window at most.

## Watch out

* A compaction deletes what it replaced, once its commit is made and the version before it is past
  the window, as a vacuum would judge it: the handle notes the objects its jobs took out, and deletes
  them at the end of a later job, or when `CompactAsync` finds nothing due. The outputs of a job whose
  commit applied nothing go at once, since no version names them. What a handle closed or a process
  ended leaves noted, and what a crash leaves behind, the vacuum still removes: the loop runs it, and
  a host that compacts by hand runs it for those at a low pace.
* A reader that outlives the window loses its objects. Vacuum works from the store's latest version,
  not from yours, so a handle still on an old version may find an object missing.
  `ObjectNotFoundException` then tells it to refresh.
* A writer has half the window to commit. Vacuum deletes an object no version names once it is a
  window old, so a commit refuses to name objects whose first put began half the window ago or more,
  and throws `DatasetIntegrityException` with nothing committed. Write those rows again. A window
  shorter than twice your longest append, rewrite or compaction job refuses that job every time.
* The other half of the window is for the clocks and the store's listing. The vacuum's clock may run
  ahead of the store's, a writer's clock may fall behind its own earlier reading, stepped back or
  paused mid-commit, and the listing may lag, by half the window at most together. With the default
  seven days that is three and a half days, far past what synchronised clocks drift. With a window of
  minutes, it is what you must hold your clocks to.
* Compaction commits like any writer, so a concurrent writer can win the race. Check `Outcome`.
  Vacuum deletes only what no retained version references, and deletes nothing until every retained
  version has been walked.
* A dataset that receives small appends every few seconds has its own page, [frequent-appends.md](frequent-appends.md): what such appends cost, where the merges run and what its readers pay for a lag.
* A compaction over an object store needs a scratch on a disk. A job that reads 16 MiB or more copies its inputs there, one request each, and reads them from the disk rather than hold them. A dataset on the local disk reads its inputs where they lie. Give a maintainer in a container a `ScratchDirectory` on an `emptyDir` on disk or a volume, of a few times the bytes of its largest job: a job refuses to start without room for its inputs there, under the session's `ScratchBudget`, or a tenth of the directory's free space kept.
* A job's blocks are counted under the session's jobs' budget (`VortexSessionOptions.JobMemoryBudget`), half the process's limit by default, its container's when it runs in one: its inputs' blocks never pass it, and what a lane of its writer takes in the middle of a chunk past the writer's share is bounded by the process's own limit. A maintainer of several tables in one process shares that budget between their jobs: a job reserves what it holds at least before it starts, and waits while another table's job holds the memory, then runs at its width. Nothing of a job is learned from the job before: each input reserves what it is about to hold just before it takes it, at a size it reads in its file, within the inputs' share of the budget, three fifths of it, the writer's being the other two. A reservation that finds no room has the job give back what it started ahead, then ends the merge at the key it reached: the job commits what it merged, and the next job goes on from there. A job so ended before it sealed an object commits nothing, and `CompactAsync` plans it again with a writer that gathers half as much; a job of the fewest inputs it may take, at its shortest batches and its writer's least, waits for its turn, one such job at a time in the process, then goes past the budget by what it needs. A compaction never fails for want of memory: it takes longer. What a job does ahead of what it must, its inputs' windows decoded ahead, the slices of its merge merged ahead, its writer's blocks in flight, starts only while the room the budget leaves it still holds what its writer was priced at or held at most so far; otherwise it waits its turn, holding no lane, and what is written does not change. `CompactionResult.MemoryReserved` says what a job's blocks held at most. `ConsolidateAsync` merges a partition whose level 0 the budget cannot hold at once by size class first, a pass at a time, so a long backlog of small objects costs several jobs rather than one that outgrows the process.
* A vacuum's work grows with the versions the window keeps. It opens the commit object of each retained version and reads the pages that version wrote, so a dataset that commits every two seconds under a window of an hour gives each vacuum some 1,800 versions to read. Its memory does not grow with them, since it holds the pages of one version at a time. A shorter window, or fewer and larger commits, makes it cheaper.
* A writer that dies mid-commit on `FileObjectStore` leaves no commit: the store shows a commit only
  once it is whole. On a file system that can neither rename exclusively nor link files, where the
  store writes a commit in place, it leaves an incomplete one. Every open and every commit then throws
  `TornCommitException`, which names the version. `VortexDataset.RemoveTornCommitAsync(store)` removes
  it, and the dataset reads as the version before. Run it while no writer commits, since a commit
  still being written can look torn there.
* A compaction that dies leaves what it wrote, which no version names, and vacuum deletes it like any
  other object. An upload in parts it had started is aborted when the job fails, and one the abort
  could not reach, because the process died, stays in the bucket as parts no object shows. Give the
  bucket a lifecycle rule that aborts incomplete uploads after a day. A consolidation of a dataset
  partitioned by day writes a day's objects, up to a gibibyte each, each in one upload, which makes
  the rule worth its line.
* None of this changes the data. After all three operations, the same rows read back.

## Run it

```
dotnet run -c Release --project samples/Vorticity.Samples -- dataset-maintenance
```
