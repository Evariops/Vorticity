# Compaction: when it runs, and what a store that cannot delete does to it

Compaction is the [levels and compaction](13-dataset.md#5-levels-and-compaction) section of the
dataset design, plus what this document describes:

- one planner, whose jobs run one per `CompactAsync` call, one per turn of a background loop, or in
  the commit that takes level 0 past its ceiling ([three drivers](#2-three-drivers-for-one-job))
- a plan that descends the trees rather than reading them
  ([planning](#3-planning-in-the-depth-of-the-tree)), and a partition's objects merged by size class,
  then consolidated once it is calm ([tiers and consolidation](#tiers-and-consolidation))
- purges of marks, and long vectors stored out of line
  ([folding marks](#4-folding-marks-where-no-merge-goes))
- a profile for a store under a retention lock ([stores that cannot
  delete](#5-stores-that-cannot-delete))

The document weighs the ways to drive the same work (inline in a writer's commit, on demand, or in
the background), and what changes on a store under a retention lock, one that refuses to delete or
overwrite an object before a date: S3 Object Lock, Azure immutable blob storage, a GCS bucket lock.
Nothing here changes the commit protocol. The format carries the tallies in a page's summary and a
pointer in each level of a header, a vector's reference in an entry, and the locked-store flag in a
header. A page without tallies still reads, and a reader that does not know about vectors out of line
refuses such an entry rather than reading it wrong.

## 1. What compaction buys, and what it costs

Compaction holds the read bounds of the dataset (see [where the N's
hide](13-dataset.md#1-where-the-ns-hide-and-the-bound-that-replaces-each)), under the organization the
layout declares ([the invariant](13-dataset.md#52-the-invariant)):

- Under tiers, the default with a partition, a partition holds at most `k − 1` objects of a size class
  while it receives rows, and one object a key once it is consolidated, its late rows apart.
- Under levels, the default for a sort key without a partition, level 0 holds at most eight objects,
  and the levels above 0 are key-disjoint, so a lookup touches one object in each of them.
- The marks a delete leaves are folded, so their rows are no longer stepped over and their bytes are
  freed (see [deleting rows](13-dataset.md#12-deleting-and-updating-rows)).

Under tiers it pays a rewrite of each row a size class it crosses, and one more at its partition's
consolidation: two to three times a row ([tiers and consolidation](#tiers-and-consolidation)). Under
levels it pays more. A row appended in a small commit moves up through every level,
and each merge rewrites the part of the next level it overlaps. That is about `F / 2` rewrites per
level at a fan-out `F`, about 5 at the default of 10. A load of gigabytes goes straight to the level
that holds it and is written once (see [the invariant](13-dataset.md#52-the-invariant)). The levels
grow by `F`. With level 1 at 1.25 MiB, a tebibyte of data needs seven levels, so a byte that came in
with a small commit is written about 35 times before it settles.

An object that overlaps nothing in the level above is not rewritten at all: the job that pushes it up
takes its entry out of one tree and puts it, byte for byte, into the other, as RocksDB's trivial move
does. A merge of that object alone would have written its rows again as one object of the same
bounds, so a move changes the bytes written and nothing of the levels' shape. It applies to an object
of a level above 0, sorted on the key as a merge leaves every object there, with no marks and no
fragments to fold, no larger than what an object written into the level above targets, and of the
current schema, which only a rewrite brings an older object to. Its commit makes the checks a merge's
makes: the entry is still the one planned, and nothing came into the part of the level above that its
bounds cover ([three drivers](#2-three-drivers-for-one-job)). With keys that arrive in order, as when
time leads the sort key, nothing ever overlaps, and every row is rewritten once, by the merge
that takes it out of level 0. Measured on 96 appends of 100 rows over five levels, compaction rewrote
9 600 rows and 204 408 bytes with the moves and 25 200 rows and 536 584 bytes without, and on the
churn bench, a thousand appends of 2 000 rows at the tail, 22.0 MiB against 42.8 MiB. With keys that
arrive at random, a move is rare and the bytes barely move: 770 620 against 796 300.

A move keeps the object's size, so with keys in order objects stayed the size they left level 0 at,
whatever their level's target. `CompactionTrigger.Neighbours` makes them grow. An object's size class
in its level is how many times the fan-out `F` fits between its bytes and the level's target, 0 within
`F` of the target. When the objects at a level's end hold a run of at least `F` adjacent objects of one
class above 0, those whose bytes stay within the target are merged into one, in their level. Its class is that of its bytes: the class above when rows make most of them, where it joins the run before it as a carry does, and its inputs' class when they were objects of a few rows, whose bytes are mostly a file's fixed cost. A byte is rewritten once a class,
`log_F(target / size)` times, as the leveled merges of random keys rewrite it once a level, never once
per append, and the objects end within `F` of their level's target. The plan reads the last `F²`
entries of each level for it, a page or two down the tree's right edge, and ranks it after the purges
of marks. On the 96 appends above, at `F = 3`, it halved the objects above level 0, from 32 to 16,
level 4's growing from 6 KB to 23 KB, for 9 600 more rows rewritten.

Such a merge takes only neighbours that nothing of another level sits between. Its output covers the
holes between its inputs, and an object of another level in one of them would overlap it: that
object's later move into this level, or this one's move into the object's level, would read and
rewrite it, and every move after that again. The plan cuts the run at the newest such object and merges
what is left past it when that still makes `F`. Merges of neighbours belong to the leveled style alone:
a tiered level grows its objects by concatenating them already, and a merge across another level's
object would change the order a dataset without a sort key answers in.

Keys in order keep the merges' runs whole as long as each level holds one band of the key space, the
oldest at the bottom, which the pick of the object a full level gives up decides
([the pointer](#the-pointer-and-the-tiered-plan)). On the lifecycle bench, 48 hours of requests in
order (`vortex-queries --micro lifecycle --partition off --late off --writers 1 --deletes off`), merges
across other levels' objects rewrote a row 5.9 times, every move into their range reading them again.
With the bands kept and the merges held to them, a row is rewritten 2.78 times, once out of level 0
and 1.78 times as its objects grow, every job out of a level above 0 is a move, and the dataset ends
with 51 objects, 47.6 in a window of a day, its store having taken 284 bytes a row. A job's objects
end at their target, the rows its writer holds counted: an exit of level 0, 168 KB for level 1's
128 KiB, writes an object of the target and one of the rest, which the merges grow. When an exit wrote
one object past the target, ten of them passed level 2's target before they made a run, and never
merged: 1.85 rewrites a row, 152 objects, 110 in a window of a day, 319 bytes a row. Partitioned by
hour (`--partition hour`), the dataset is tiered instead: 2.92 rewrites a row, 1.94 by the size
classes and 0.98 by the consolidations, and 26 objects in a window of a day. Without the merges a row
is written once.

Three costs remain, and this document is about them:

1. Who pays, and when. On demand, whoever calls `CompactAsync` pays, when they call it. Until then a
   dataset reports its lag, and lookups touch the extra objects.
2. Planning. If a level's bytes were only recorded in its leaves, a plan would walk every level's
   tree. That is nothing at the 40 objects of the churn bench, but at a tebibyte of 4 MiB objects it
   is 262 144 entries of a few hundred bytes each, about a thousand pages and a hundred megabytes, on
   every plan. A plan descends instead ([planning](#3-planning-in-the-depth-of-the-tree)).
3. Marks in levels no merge reaches. Level 4 of a ten-million-row dataset is only rewritten when
   level 3 overflows into it, and the top level never is. The marks there last until a delete would
   pass an object's share or its vector's cap, and that delete then rewrites the object itself.
   Meanwhile each commit that marks a row writes again the leaf page holding the object's entry, and
   that page grows with the vectors it holds ([folding marks](#4-folding-marks-where-no-merge-goes)).

## 2. Three drivers for one job

A job is always the same thing: one plan's inputs read in key order, the outputs written, and one
`ReplaceObjects` committed. That commit names the entries it read, and is abandoned when one of them
changed (see [rebase](13-dataset.md#82-rebase-by-re-applying-operations)). A leveled job also names
the part of the level it writes that its outputs fill, the range of the sort key its sources
span, and the commit looks at that part of the level again: an object there that the job did not read
abandons it. Another compaction moved that object in after the plan, from another level, and the
outputs would overlap it. Two jobs that start from the same level always share such an object, but a
job that empties level 0 into the first level that can hold it and one that pushes an object of
level 1 into the same level may share none, and only that look keeps the level key-disjoint.
A tiered job names its partition's objects alone, and the planner gives no two jobs one partition.
Correctness never depends on who runs the job, so every driver below is safe against every other one
and against every writer. What they differ in is who waits for the work, and how much of it is wasted.

| driver | who pays | the bounds | what goes wrong |
|---|---|---|---|
| inline, in the commit | the writer whose commit crosses a bound | held after every commit | the writer's latency jumps by a merge, a writer does work for everyone, and a crash leaves the outputs for vacuum |
| on demand, `CompactAsync` | the application's scheduler | held when it runs, and `Lag` says by how much they are not | a scheduler that stops leaves lookups touching every object since |
| in the background | a loop in some process | held within the loop's reaction time | two loops on one dataset race for the same inputs, and the loser's outputs are garbage |

### Inline

A commit that takes level 0 past its ceiling runs one job before it returns, so no version the writer
publishes leaves level 0 over its bound for long. The price is the merge's own latency, added to that
one commit. Merging level 0 into level 1 costs 0.3 to 1 ms per commit in the churn bench, spread over
the commits between merges, but a merge into a deep level takes seconds. So inline mode is limited to
level 0, and to inputs under a byte budget. Past the budget, the job is left to another driver and
the writer returns at once. Inline mode suits a dataset with one writer and no spare process, since
the writer is the one party that knows level 0 just grew.

`DatasetOptions.InlineCompactionBytes` (0 by default) turns it on. An append, an import, a replacement
or a change that adds to level 0 runs the level 0 job before it returns, as long as the job reads no
more than the budget. The commit stands whatever happens to the job: a job that fails, or that the
caller cancels, leaves level 0 to the next commit or to another driver, and the caller is told the
commit's outcome. On the churn bench the same bytes are written either way. Inline, the merges move
into the writers' commits, and an append takes 0.9 to 1.1 ms on average rather than 0.5 to 0.7, with a
99th percentile of 6 to 9 ms rather than 3.

### On demand

This is the default. `PlanCompactionAsync` says what is due and what it costs, and `CompactAsync`
runs one job. The application loops, from a scheduled task or after a batch of commits. It is the
right default for a library, because the library never starts a thread of its own, and it is the
primitive the other two drivers are built from.

### In the background

`RunCompactionAsync(schedule, cancellationToken)` is a long-running call that any host runs: a hosted
service, a worker, a console. It asks for the latest version, which costs one round trip for a
handle that knows its own is recent (see [the latest
version](13-dataset.md#83-the-latest-version-in-one-request)), plans, runs the job, and sleeps when
nothing is due. Two limits shape it: a budget of bytes written per second, so compaction never takes
the store's bandwidth away from the writers, and one job at a time per loop. A hosting integration,
such as `IHostedService`, belongs in a separate package, since the dataset package takes no
dependency.

Two loops on one dataset are safe but wasteful: both plan the same job, and one commit loses. A
dataset that several processes write is therefore compacted by a process of its own, which runs the
dataset's only loop, while the writers leave inline compaction off, as it is by default. Two
compactions then never run at once on the dataset, and nothing has to coordinate them. Loops that must share a dataset avoid the waste by a deterministic choice of job, which costs no request. Under tiers, each partition is dealt to one of the `n` loops by the hash of its value, and a loop plans and runs the jobs of its own partitions alone, so no two loops ever take one job. Taking the job ranked at a loop's index did not hold under tiers: the ranks move with every commit, a loop that finished took the job another was running, and four loops on 40 partitions did 20 to 32 % of their jobs twice, one of each pair for nothing. Dealt by partition, they did none twice, for a drain 8 % longer on long jobs, the hash dealing 40 partitions unevenly. Under levels, the planner ranks the due jobs, and a loop that knows it is one of `n` takes the job whose rank is its index.

`RunCompactionAsync` takes a `CompactionSchedule`: the options it plans against, `BytesPerSecond`,
the `Idle` sleep, and `Loops` and `Loop` for loops that know one another. The planner ranks the due
jobs so that no two read or write the same level (a job on levels that share nothing never takes
another's input), and a loop takes the one ranked at its index. A descent and a read of every leaf
rank the same jobs.

When nothing is due, the first loop also runs the vacuum, every `VacuumEvery`, half the retention window by default, a quarter either way, the first within its first four idle turns. A job deletes the data objects it replaced once no retained version reads them, but not the commit objects, which the trees of later versions share: only the vacuum's walk of the retained versions tells which one no version reads any more. Left to the application, the vacuum was forgotten: a pipeline's bucket held 11 664 commit objects for 925 MB. A vacuum is cheap since its walk reads each retained version once, 0.4 to 0.6 s for 800 versions at 20 ms a request. The first one runs soon after the loop starts, since a period of 3.5 days, half the default window, would never come for a maintainer restarted every day. No loop vacuums a store under retention locks, where the vacuum asks for a head per object to read its lock.

Leases were weighed and set aside. A loop would create `leases/<level>/<end of a span>` with
put-if-absent before a job, and hold its levels until the span ends. Once the commit of a job checks
the part of the level it writes ([three drivers](#2-three-drivers-for-one-job)), a lease protects
nothing: it saves the work of a job two loops that do not know each other would both run. For that
it costs a request per level a job touches, objects that vacuum has to list and delete, and on a
store under a retention lock a hundred bytes kept for the lock's term per lease. A process of its own
for compaction saves the same work for nothing.

## 3. Planning in the depth of the tree

Everything the planner needs comes from where a commit already writes:

| what the plan needs | by reading every leaf | by descending |
|---|---|---|
| a level's bytes, against its capacity | the sum of every leaf's bytes | the tallies on its top page, which the header carries. Every page's summary carries the tally of what lies under it, folded by a commit as it folds the bounds |
| the objects a level 0 job takes | level 0's leaves | the same, since level 0 holds at most eight |
| which object of a full level goes down | every leaf of the level, then the largest | one descent along the largest tally, which finds the same object |
| the object past where the level's last job stopped | not applicable | one descent along the keys, past the pointer the header records with the level |
| where a tiered run ends | every leaf of every level | one descent per other level, to its first object past the run's start |
| the objects of the next level a job meets | every leaf of that level | a walk that skips each subtree whose bounds lie outside the job's range |
| whether the job moves its object rather than merging it | the same walk, which finds none, and the object's own entry | the same |
| the objects with too many fragments | every leaf | a walk into the subtrees whose tally holds one |
| which objects hold the most marks | not applicable | the share of marked rows in every tally, for the [purges](#4-folding-marks-where-no-merge-goes) |

A plan reads the header, one path per full level, and the job's own objects. A cold plan over 125 000
objects asks the store for two pages, where reading every leaf would ask for 124. The tallies follow
the same rule as the row sums already carried up the tree: each commit rewrites the path above an
entry it changes, so a tally costs no page the commit does not already write. A level holding a page
without tallies is planned from its leaves until a commit rewrites that page.

### The pointer, and the tiered plan

Each level of a header carries a pointer, the tree key where the level's last job stopped, as LevelDB
keeps one (`CompactionOptions.Pick = RoundRobin`). A job records it with its replacement, which moves
it when the replacement applies and leaves it when the job is abandoned. Every later commit carries it,
and a level that empties forgets it. The level's next job takes the object past it, wrapping around at
the end, so that rewrites sweep every key in turn, where the largest object lies wherever it happens
to be. The object past a key sits at the end of one descent along the keys, just as the largest sits
at the end of one descent along the tallies, so the two picks cost a plan the same.

They do not cost the same in writes. The churn bench on ten million rows and 30 000 commits takes the
same jobs either way for roughly its first 15 000 commits. With two seeds out of three, the round
robin then writes 6 % more in compaction (2 149 and 2 146 MiB against 2 032 and 2 019), and 16 % more
in the objects the updates and deletes write themselves. The third seed takes the same jobs
throughout. So a leveled dataset keeps the largest-first pick by default (`CompactionPick.Auto`).

The default asks one thing first: whether the level's first object moves up whole, overlapping nothing
in the level above. Keys in order make every object do so, and any pick then moves rather than merges,
but the largest scatters the level's band, since objects of one size class differ by a few kilobytes,
where the first keeps the band whole for the merges of neighbours at the level's end. Keys at random
make the first object overlap the level above as much as any, and the largest goes, as before: the churn
bench at random keys takes the same jobs and writes the same bytes either way. The question costs a
walk of the level above that skips what lies outside the first object's range. Under late rows and
four writers, where levels interleave anyway, the lifecycle bench rewrites a row 6.9 times without a
partition, against 2.8 when no row comes late ([late rows under levels](#late-rows-under-levels)).

A tiered job concatenates a run of one level's objects with nothing else between them, and where the
runs are depends on every level's order. The longest run can only be found by reading every leaf. The
run that starts past the pointer needs much less: it ends before the first object another level holds
past its start, and one descent per level finds that object, rather than one per level for each object
of the run. The descents run side by side, and a walk of the source level between the two reads the
run itself. A plan over 100 000 objects by arrival, with levels interleaved object by object, asks the
store for one page, where reading every leaf would ask for 71. A dataset ordered by arrival keeps each
level's objects together, a run of level 0 moving up whole and the next landing past it, so the two
picks take the same runs there, and the round robin is a tiered dataset's default.

A tiered job rewrites nothing a concatenation would give back as it was. From the level whose target
first reaches the cap on an object up, each level aims at the size of the one below, and concatenating
its full objects writes them again unchanged: once a level, past the first gigabyte at the defaults,
three of a row's seven rewrites at a tebibyte. So the job takes of its run what `TieredPart` says. Its
leading objects of at least half the destination's target, holding no marks or fragments, move whole,
their entries changing level, as do an append's objects that large out of level 0. Half, because a
writer rolls an object on an estimate that misses by what a batch or a chunk weighs, so an object
rolled full can fall short of its target, and a concatenation of objects of half the target or more
pays every byte of them to save at most every other object. Otherwise its leading objects under that
are concatenated, a whole number of targets of them when they hold one, the rest waiting in the level,
so that the last object written is about full rather than a remainder every level above keeps; one
object alone, which a concatenation would write again as itself, moves. Below the cap it meets objects
that do not stand yet a level or two up, and goes with their concatenation. From the cap up, where the
objects about it stand for good, it would climb alone to the top, an object for every small append
between large ones: there it joins the object after it when the two fit the target, and moves alone
only before an object that leaves it no room. Appends alternating 32 768 rows and 1 024 at scale 1
ended in 35 objects rather than 49, for 33.4 MB rewritten rather than 19.5.

Over the life of a dataset without a key, appends each followed by the compactions they make due,
scaled down from the defaults to a fan-out of 4, 64 KiB at level 1 and a cap of 1 MiB from level 3 up
(`AuditTieredMovesBenchmarks`), and at four times those sizes:

| 8 M rows, 81 MB, scale 4 | rewritten | time | allocated | objects | top level, of its target |
|---|---|---|---|---|---|
| appends of 16 384 rows, concatenated | 379 MB | 1 456 ms | 509 MB | 30 | 1.02 |
| moved | 158 MB | 922 ms | 292 MB | 37 | 0.91 |
| appends of 131 072 rows, concatenated | 379 MB | 1 266 ms | 466 MB | 20 | 1.02 |
| moved | 76.5 MB | 468 ms | 162 MB | 24 | 0.91 |

The objects stay at the size their writer gave them rather than being repacked at every level: the
first level at the cap concatenates objects a quarter of its target here, a whole number of targets of
them, so its last object falls between three quarters of the target and the target. At the defaults'
fan-out of 10 they are a fifth of it, and the objects nearer their target.

### Tiers and consolidation

A dataset with a partition, or without a sort key, keeps each partition's objects in size classes
(`LayoutOrganization.Tiered`). Level 0 holds every partition's objects not yet consolidated; the
partition leads their tree keys, so a partition's objects lie together and a plan reads level 0's
leaves partition by partition. An object's size class is how many times the fan-out `k` (the layout's
`MergeFanout`, 8 by default) multiplies its bytes before they pass the layout's object size over `k`:
class 0 for an object of 128 MiB or more under objects of 1 GiB, one class more for each factor of `k` below. When a partition holds `k` objects of one class or more, a job merges them, the class of the smallest objects first, since that retires the most objects a byte, and no two jobs on one partition. A merge due as its class reaches `k` takes the `k`. One behind takes the whole class when its bytes stay within the object size and the merge within the jobs' budget ([the memory of a job](#the-memory-of-a-job)), and otherwise as many objects as those bounds let, `k` at least, neighbours in the order of the tree. Neighbours lie in the same leaves, so the commit that takes them away rewrites few: 512 objects taken as they arrived wrote a commit object of 3.1 MB, 512 neighbours one of 294 KB, and the whole class of 3 283 one of 72 KB. A merge of `k` at a time took 469 jobs and 510 MB of commit objects to empty that class, and its output fell back into its inputs' class. A partition so holds at most `k − 1` objects a class while it receives rows and its merges keep up, and a row is rewritten once a class it crosses: once, on appends a class below the object size over `k²`, in `DatasetTiersTests`' 96 000 rows of small appends merged four at a time.

A job ends an object on what its file holds, never on an estimate of it. It asks the object's writer to end a group of rows (`VortexFileWriter.EndGroupAsync`): the blocks in flight land, the whole blocks in transit end their chunk, every column writes what it holds, and the writer says the bytes of data its sink took and the rows its chunks hold (`GroupEnd`). The object is full once its data reaches the object size less a slack, a thirty-second of it (`DatasetOptions.ObjectEndSlack`), and the job seals it at its next key. The object size counts the object's data, its columns' chunks, and not what the file writes past them, its statistics, zone maps, indexes and footer: the index budget keeps or gives up some of those whole as the file ends, and in an object of a gibibyte they weigh a hundredth of it.

The job asks for an end at rows it decides from what it read at the last one. It asks on the writer's grid, every 2²² rows (`DatasetOptions.GroupRows`), where the writer ends a group of its own anyway, so that no estimate spans more than a group. Between two, it asks where the rows, at what a row weighs in the object at its last end, reach the size itself, rounded up to a block's boundary, where every row handed over is in the file. A stream's first end is placed at what a row of the job's inputs weighs, and its next objects at what a row weighed in the one before. The job cuts its merge's runs at that row (`ObjectStream.RowsToReading`), so that an end lands at the same rows whatever runs the merge hands them in, which the batches its inputs are read in decide: the objects are the same at any degree. It starts the object the rows go to before it cuts their run (`ObjectStream.Opens`): the run that started an object used to go in whole, to where the merge's run ended, and an end due in it fell there. An end due within an object's first block, for a size a block outweighs, cuts no run and falls where its run ends.

An end that does not close the object costs reads: every column's chunk ends there, so that a question on one value of the key reads two chunks of each column where it read one. Ends aimed short of the size by a quarter of the gap left, to be sure of landing under it, left every column two chunks more an object, and a question on one value read 1.7 times the bytes (2026-11-21). An end aimed at the size itself closes the object as a rule. One that finds it short leaves it to its next end or to its last row, so that an object may pass its size by what its rows weighed past the weight its end was aimed by: the last object of a consolidation of a service's calls, whose rows weighed twice those before them, ended at 1.6 times the others.

No end is asked by the weight of the rows while the rows the object can still take, the job's not handed over yet and those of its partition value, at what a row weighed and a quarter more (`DatasetOptions.RowWeightDrift`), leave it short of its size: it closes at its rows' end before it fills, and the end would only cost reads.

What a row weighs moves along the keys, and no aim by the rows follows it. Log records sorted by service went from 3.7 to 33.8 bytes a row, and consolidations aimed at 64 MiB ended objects at 125 and 211 % of it, the second read by the writer's grid alone, four million rows past its start. On appends of the same records, four million rows of 6.4 to 7.2 bytes, as steady as any, came before rows of 31.6, and an object ended at 241 %. Ends asked every quarter of an object's rows brought those objects to 97 to 106 % of their size, but every end is a chunk more of each column for a question to read: on the questions of `--micro paths --qp`, one service's routes under 5xx read 106 requests where it read 66, and the 99th percentile of a duration per service 23 where it read 9 (2026-11-21).

So an object of 32 blocks or more (`VortexFileWriter.LineObjectBlocks`) is read by what its blocks name instead. Its writer counts the canonical bytes of each block it assembles, which it sizes the block by to cut its chunks anyway, in the order of its flights (`VortexFileWriter.Weights`, `BlockWeights`): no chunk ends for it, and the line does no work more. The job reads that count as far as the flight four behind the last one flown, the depth of the writer's line, which the writer has landed at any degree, and counts the rows past it at what a row of the blocks counted since the last end named. On each flight's end, it asks for an end where those bytes, at what a byte named took in data over its last window, bring the object to its size. A window runs from the object's first row to its last end, so that it counts what ending a group writes past the rows, and the next object goes by the window of the one before: over the stretch since the last end alone, objects of steady rows took 0.30 bytes of data a byte named where their whole took 0.264, and the next object was read at 87 % of its size, then again.

Where what a row names, over the last four flights counted, drifts by more than a quarter (`DatasetOptions.RowWeightDrift`) from the window, the rows are other rows: the job ends a group there, a window starts, and the job ends another once four flights past it are counted, which measures them. A stream's first window, which starts from nothing, is read at its eighth block, then whenever what it names reaches four times what it measured: what a byte named takes moves along the keys even where what a row names does not, and rows of three keys took 0.084 bytes of data a byte named over the first 4 % of an object and 0.096 over the whole, so that an object placed from the first ended at 114 %. Those ends wait for the writer's next end of a group while the rows up to it, at what a row weighs and a quarter more, leave the object short of its size: read from its eighth block, the first window of a consolidation of 200 million metric records cut every chunk of its first object three times more, all before the writer's first group end. Measured on the backlogs of log records under 16 GiB at degree 14, objects aimed at 64 MiB end at 99 to 107 % of their size in 15 ends where the quarters asked 27, objects of 256 MiB at 97 to 104 % in 21 where they asked 22, and metric records at 100 % in as many ends as before or fewer; past a stream's first object and those a drift reaches, every object is read once. The questions of `--micro paths --qp` read 2 644 requests cold, where the quarters had them read 3 002 and they read 2 632 before: one service's routes under 5xx 66 again, the 99th percentile of a duration per service 9, every answer the same (2026-11-21). What a byte named takes may still move with no drift of what a row names: such rows of a test, placed from 2 048 rows past a drift, ended an object at 124 % of its size.

In a smaller object a stretch of a few blocks weighs its chunks' fixed cost, which read objects short of their size again and again: its ends are aimed at its mean alone, as an object's whose writer's flights are not its blocks.

The planner counts the ends an object holds as its columns' chunks tell them, the fewest chunks a column holds (`PathCosts.GroupsOf`), since each group writes the last chunk of every column together.

The job used to end an object when its writer said the object would take the object size were it ended now, an estimate of what the rows it held would encode to. Measured on backlogs built with an object size of their own (`--micro backlog --object-bytes`, 2026-11-20), a consolidation of 20 million log records aimed at 64 MiB wrote 51 objects of 2 to 12 MiB, a consolidation of 100 million metric records under a limit of 16 GiB wrote 834 objects of 0.6 MiB, and a tier merge of five objects of 370 KB, 1.85 MB together under an object size of 2 MiB, wrote five objects of 370 KB again, which the plan took again without end. Six corrections of the estimate brought the objects to 96 to 107 % of their size, and the ends of their files, kept or given up whole as the file ended, left objects aimed at 64 MiB at 111 and 121 % of it.

A job whose plan chose its inputs to make one object, inputs that weigh the object size or less (`CompactionJob.OneObject`), ends no object by its size: a merge of a class's objects that fit an object writes one, as the classes count on, which weighs what the merge writes of its inputs. The appends above take three merges, of 13, 13 and 6 objects into one each. A job started again under a doubled bound ends objects by their size.

An end of a group writes each column's rows as a chunk of its own, short of its target. Such a chunk measures neither its column's rate nor its memory of its plans unless it holds half a chunk (`Gathering.Measures`, `ColumnWriter.RememberPlan`): its fixed cost and its few rows say little of the column. A column of integers of 19 bits wrote one of 256 rows as it was, the bit-packing's blocks of 1 024 values costing more there, and that plan, remembered, held on every chunk after it, which then priced nothing else: the column wrote 8.25 bytes a row to the object's end where it wrote 2.4, and objects aimed at 96 KiB passed their size by half. Kept apart, they end between 97 and 103 % of it.

An object's end varies with what its index budget keeps (`IndexWriter.SettleBudget`). The counts and sketches of a file's columns and their statistics by granule, 8 to 12 MB an object of log records whatever its rows, are kept or given up whole as the file ends, by the share of its chunks its indexes may take: of the four objects of one consolidation of 10 million log records aimed at 64 MiB, one wrote 12.1 MB of counts, one 7.8 MB of statistics and two a few kilobytes. What the index writer weighs of its builders before the file ends does not tell which, 9.6 MB in two of those objects of which one wrote 8.6 MB and the other 0.8, which is why the object size leaves the end out.

An object aimed at less than a chunk of a shredded variant used to end before its writer held much. It now holds what the writer of a larger object holds, up to the gathering ceiling: 516 to 551 MiB for log records aimed at 64 MiB under 16 GiB, where it held 361 and where objects aimed at 256 MiB hold 492 to 526.

When a partition has received no row for `CalmAfter`, an hour by default, measured by the dataset's
clock (`DatasetOptions.TimeProvider`) from the arrival of its newest row, its next job consolidates it:
its level 0 objects, with the consolidated objects of level 1 they meet, are rewritten into objects
disjoint by key, each up to the object size, a key never cut, at level 1. Objects already disjoint, as
a partition whose keys come in order leaves them, are not all rewritten: a run of neighbours each under
the object size over `k` is merged with what of level 1 lies in its span, so that the partition still
ends in objects of about the object size, and the others move to level 1 whole when it holds nothing
in their span. A move past an object of level 1 would leave that object inside its range, which the
commit refuses ([three drivers](#2-three-drivers-for-one-job)). On the lifecycle bench partitioned by
hour, keys in order, an hour's eight objects moved whole and a window of a day covered 147 objects;
merged, it covers 26, for 0.98 rewrites a row more. A consolidation of several objects' worth runs as
one stream of objects, its merge cut in slices of the key past a slice's rows (below), so that it writes
the same objects at any degree. It ran in ranges of the key side by side, as many as the session's
lanes, each writing objects of its own: a consolidation wrote 12 objects on one lane and 14 on four
(2026-11-17). A piece of a consolidation merges the ranges below its cut as the slices of one stream,
each reading of its inputs the granules of its range alone, the ranges cut from the inputs' sparse
indexes, and counting apart what it takes of each input, the counts added once the stream ends: its
ranges merged side by side before, each writing objects of its own on a worker of its own.

A job writes one stream of objects, each ended where the data its file holds reaches the size its objects aim at, whatever the size of the job. Until 2026-11-21, a merge of several objects' worth was also cut in ranges of the key, each merged by a writer of its own into objects of its own, side by side, because one writer's line had bounded a consolidation of 74 appends of metric records at a block every 474 µs from 12 lanes as from 14 (2026-11-18). Once a writer's line cut its chunks column by column and sent several blocks at once, the ranges gave nothing back. On an M4 Pro at degree 14, a consolidation of metric records aimed at 256 MiB took 10.2 s and 85 s of processor in ranges under 16 GiB, 10.0 to 10.3 s and 73 to 74 s in one stream; one of log records 16.7 to 17.1 s in ranges, 13.6 to 13.7 s in one; and under 2 GiB, 8.5 s in ranges against 7.3 to 7.7 s. Each range ended its last object where its rows ended, so the objects of a job in ranges held 61 to 66 % of the size aimed at, those of one stream 100 %. The ranges were removed, with the rule that cut a merge in a number of ranges dividing its objects evenly. A piece of a consolidation still merges the ranges below its cut, as the slices of its one stream (below), and `RangesAtOnce` says how many of them merged at once.

The calm partitions are taken the earliest arrived first. A calm partition whose consolidation fits the jobs' budget is consolidated even when one of its classes is full, rather than merged by class first: on 40 calm partitions of 30 small objects, the merges by class then the consolidations took 194 jobs and 50 MB of commit objects, the consolidations alone 40 jobs and 10 MB. One whose consolidation does not fit is merged by class until it does. A consolidation of a dataset that declares identifiers writes its partition's index beside its objects ([the index of a consolidated partition](13-dataset.md#44-the-index-of-a-consolidated-partition)), when it rewrites objects: a partition left one object by its merges moves to level 1 whole, its own postings with it. `ConsolidateAsync` consolidates every partition whose level 0 holds an object, calm or not, as after a load of history, the partitions side by side while the jobs' budget holds them, those that end together in one commit (`DatasetCompactor.RunTogetherAsync`), and `CalmAfter = null` leaves consolidation to it alone. A row is rewritten once more by its partition's consolidation: 96 000 rows of `DatasetTiersTests` once by their merges and once by the consolidation.

Rows that come late for a consolidated partition land in level 0 as small objects of that partition,
and wait in its size classes. A calm partition whose level 0 weighs less than an eighth of the
consolidated objects it meets (`LateShare`) is not consolidated again: its late rows wait for more, so
that a late row is rewritten some nine times at most there, rather than each late append rewriting
the consolidated objects it falls among.

A plan reports each partition its level 0 holds (`CompactionPlan.Partitions`): its objects and bytes
there, what its merges owe (`Lag`, the objects past `k − 1` a class), whether it is calm, whether it
never becomes calm (`NeverCalm`: more than `2k` objects of class 0 piled, the first of them 48 calm
periods old, a partition that keeps receiving rows), and whether it holds too little for its objects
(`TooFine`: calm with fewer bytes than the object size over `k²`, a partition finer than its rows fill).
A partition that never calms is reported rather than consolidated over and over; one too fine says the
partition is finer than the rate of its rows, which a coarser partition answers.

What the partition buys is reads that end where its values end. A filter on the partition's column
that keeps whole values reads whole objects but at its ends. An expiry by such a filter
(`ExpireAsync(filter)`) drops whole objects, opening none ([deleting
rows](13-dataset.md#12-deleting-and-updating-rows)). A range asked part by part (`AskByValuesAsync`)
asks each part of objects of its own ([parts of a range](12-index-reads.md#45-aggregations-of-a-dataset)).
An object's counts answer a question keyed by a function of the partition's column the object holds
constant ([the counts](10-indexes.md#49-vorticitycolumncountsv1-a-columns-counts)), and the rollups sum
the counts of runs of objects ([rollups](#rollups)).

A job over a schema with a variant column merges its inputs twice. The first pass reads the sort key
and the variant columns alone, through a projection of each input, and counts the paths of the
partition's rows, from which it chooses what the objects shred, each column in long chunks of its own,
with a path map that lets a question read one key alone ([shredded
variants](11-write-strategy.md#10-shredded-variants)). The second pass writes the objects, each counting
its paths again as its rows are written, at their granules, for its path directory. On a million rows
of six to eight attributes, counting and choosing take 256 ns a row, and the shredded write 310 ns a
row more than the whole one (`vortex-queries --micro shredwrite`). An append shreds nothing, unless the
dataset asks it to shred the paths it declares (`DatasetOptions.ShredOnAppend`), but counts its paths for its
own directory, on another lane than its writer's (`DatasetOptions.PathDirectoryOnAppend`).

The first pass reads an input's path directory rather than parse its rows when the directory tells every count a shredding is chosen from: the input read whole, written under the current schema, and its directory complete, with no list, whose elements' class it does not keep, and no number but 64-bit doubles: it counts doubles and 32-bit floats together, as a question reads them, and marks a path whose numbers are all doubles, which a shredding counts alone (`DirectoryEntry.WholeDoubles`, a flag a reader before it ignores). Unmarked, every path of log records' attributes that held a duration refused its directory, and a tier merge of two objects parsed every row of their attributes again in its first pass, 6.6 s of its 11.3 at degree 14; a directory written before the mark tells no double still. The directory is read from the job's own read of the input, with no request more, and the rows give the census their count and the bytes of their values alone, which size the variant chunks. A merge of 52 appends of metric records spent 15 % less processor (`vortex-queries --micro backlog`, 2026-11-16). A directory of version 3 keeps those two numbers too, as the writer counted them: an input every variant column of which has one is counted from its directories alone, and none of its rows is read, where they were put back together from their shredding only to be sized, a log's attributes from some four hundred keys a row. Its rows are then the object's as written, those a deletion vector removed since included, as its paths always were. A job's result counts these inputs (`InputsToldByDirectories`, internal). Any other input is counted by its rows. A census counts a value that repeats the row before's once, its counts taking the repeats at once and its spans the rows they lie at, as do the shredder and the writer's read of the shredded keys for their indexes: a metric's series holds the same attributes row after row. The rows that follow each other repeating a value are taken as one run: each node of the shredding appends the run's rows and its last value at once, and each key read for the indexes fills the run's slots with the first row's. A consolidation's series holds a run of a thousand rows, sixteen of each of its inputs, which a node took a row at a time.

The merge hands its writer runs of a few rows, one series of one input each. A job's writer stages them until they make a block exactly (`VortexWriteOptions.StagedRows`), the run that crosses the block cut there, then sends the block through: its paths counted, its columns ingested on the session's lanes, its chunks emitted. A block cut a few rows past the boundary left those rows in transit, and every block after it was copied there whole and concatenated again to go out. The writer does not copy a run as the merge chooses it. The merge notes where the run lies, the input's batch, the row and the count, in the map of the block it falls in (`BlockMap`), the run that crosses a block cut there, and sizes it at the bytes a row of that batch names, measured once a batch; it hands the writer a block's map at once (`VortexFileWriter.WriteBlockAsync`), short as an object or the merge ends. The merge's thread spent 2.5 s of a consolidation copying runs before, then 0.9 s handing them over, one call of the writer a run, 1.5 million a consolidation of the metrics. Once the block is full, it is assembled by a loop of the writer's crew while the block before it still goes through: its runs copied out of the inputs' batches, then concatenated into one node. Two blocks may be assembled side by side. Assembled one after another, they made a chain of 6 s of a consolidation's 9.6. A run copied alone pays the slice, the decoding and the copy of every column, and a piece of the concatenation, whatever its rows: a consolidation of 60 appends whose keys interleave closely hands its writer 1.2 million runs for 1.8 million rows, and its blocks took 2.9 s of its 8.3 s of processor to assemble at degree 14. An input's runs in a block follow one another in its batch, so the writer copies a window of each batch once, from its block's first run in it to its last, concatenates the windows and gathers the block's rows from them in the order of the runs (`CanonicalFilter.Apply`). It does so when the runs spared are worth more than the rows gathered and the rows a window copies that no run takes, rows the merge passed over: a run cost 2.4 µs past its rows' bytes on the metrics schema, a row 14 ns to gather and 64 ns to copy. The consolidation of 60 appends assembles its blocks in 0.26 s and runs in 0.8 s instead of 1.4, a consolidation of the metrics, 34 rows a run, in 4.5 s of processor instead of 6.3, and both write the same bytes. A block whose columns are booleans, numbers, texts, variants and structs or extensions of those is gathered without the windows (`CanonicalRuns.Gather`): each column in one pass over the block's runs, read where they lie in the inputs' batches and written once into the block, a text that names the bytes the one before it names, or that equals the one copied last, viewing that copy as the copy of the gathered windows left it. The windows wrote every fixed value and every view three times, once concatenated, once gathered and once copied, 16.6 % of the processor of a consolidation of 74 appends of metric records. The pass takes 7.9 % of it, the job about 21 s of processor instead of 24, and the block is the same node, view for view (2026-11-18). What an input's batch holds of a column, its buffers and where they start, is read once a column and not once a run: a block takes its 240 runs from 80 batches, and reading each batch's records again at every run cost more than the runs' rows. A schema with a decimal keeps the windows, and one with lists copies its runs one by one, since a gathered list would share the elements of its window.

A job's writer sends its blocks through several at once, each column's work on them in the order of the blocks ([the write](11-write-strategy.md#37-memory-allocation-and-threads)), when its object is aimed at 32 blocks or more at the bytes a row of the job's inputs holds (`VortexFileWriter.LineObjectBlocks`), up to four at once (`VortexFileWriter.FlightsAhead`, `FlightDepth`). An object aimed at fewer blocks has its writer send them through one at a time. The bound of 32 blocks was set when a job read its writer's estimate of its size four blocks back, four blocks of lag in thirty-two, and stays the line's until measured otherwise: a job now reads what an object holds at an end of a group of rows, every block in flight landed, so that its objects are the same at any degree whatever the line does.

An input's batch stays as long as a writer reads a run of it. The input's scan hands each batch over to the merge (`BatchHandover`), keeping the lane that decoded it, its arena and the segments it reads, until the merge gives it back; the batch's keys are encoded beside its decode, on that lane. The writers note each run they keep where it lies in a ledger the merge's writers share (`RunLedger`), a count a run, and a staging leaves the ledger once its block's assembly has copied its runs. When an input moves past a batch, the merge sets the batch aside with the number of runs noted then, and gives it back to its scan once every run below that number is copied. The merge's thread neither copies a run nor waits for a copy: before, it asked the writer to copy the runs of a batch about to change and waited for the blocks in flight to copy theirs, 7.0 s over two rounds of the metrics consolidation at degree 14 waiting for whole assemblies, 2.9 s for the copies alone (2026-11-17). A batch now lives until the writers copied its runs, a block or two past the input's move: a consolidation in ranges under a tight budget held 8.77 MB where it held 7.98. As the merge ends, its writers copy what they still keep of its inputs (`LetGoOfInputsAsync`), once. A run of a block or more goes into maps too, a block's at a time, cut at the blocks of the object: it went through the writer at once, where it lay, past its line, and a merge of objects whose keys run long, a level's, sent its writer 33 calls of a test's 744 blocks, none of them on the line, where its blocks now go through the line at four lanes, 730 of them. The copy of a run into the block keeps once a text whose view names the bytes the buffered view before it names (`CanonicalArena.CopyFrom` with `shareRepeats`): an input's reassembled rows view a series' repeated attributes once, and the comparisons that follow, the statistics of the views, the keys read for the indexes and the census of the block, end on two spans at the same address. The writer copies each row's bytes again as it gathers the block's columns, so that no encoder meets a shared view: an encoder sizes a text column by its buffers, and choosing on a shared heap would choose other encodings.

A job's inputs can hand its writers what they took of a variant column's rows, not put back together (`DatasetOptions.TakesVariants`, internal, off by default). A job that writes a variant column under one shredding gives that shredding to its inputs' scans (`VariantTake`). An input whose chunk is shredded takes the chunk's rows into a shredding of the job's plan as the chunk's own shredding holds them, a typed column copied as it lies and no row read (`VariantShredder.Shredding.TakeGroup`). It sizes the rows and does not put them back together: the column's values travel as sized views of values never written (`CanonicalKind.Shredded`), with what took the rows told beside them on the window the scan retains ([variant columns](21-variant-columns.md)). A block gathered run after run, whose every run lies in such a window, gathers the column's values as they are and takes each run's rows from what its window took (`VortexFileWriter.RunsHeld`, `Shredding.AppendRange`). On the writer's line the column's chain takes the block from that, its gathering keeps the rows thin, and its keys and its paths are written and counted from it: no row of the column is read, and none is ever put back together.

What does read a row of such a block has the values put back first, by what the block took of its runs, byte for byte what the input's rebuild writes. The prologue of the block's flight puts them back in the block's arena for a block the line does not cut column by column, whose rows wait whole in transit, for a column no chain takes, and for a column whose keys are read from its rows (`VortexFileWriter.PutBackRead`). A block that goes through alone has them put back before it is written. Two readers find out later, in an item, when the block's arena takes nothing more: a census too near its most keys to count what the block took, and the gathering of a flight whose chain an earlier cut left broken. Each puts the values back in an arena of its own. An input takes a chunk only while the last block a writer assembled was worth taking so: its runs held four rows or more on average, and half its rows at most repeated the row before. A chunk is put back together as before when its shredding types a key the job's does not, types one in another class, or holds an object or a list under a key, and when what was taken is not every byte of its rows (`Shredding.Exact`). Such a chunk is decoded twice, and its file's scan takes no chunk more. Only a job shreds, so an append is never taken, and neither is a file decoded whole before the first block is assembled. The objects written are the same, byte for byte, at any degree. A job's result counts the blocks that took their rows so, those whose values were put back whole, the times an item put them back apart, and the chunks handed over or refused (`WriterBlocksOfRunsTaken`, `WriterBlocksPutBack`, `WriterColumnsPutBackApart`, `InputVariantChunks`, internal).

It stays off because it does not pay for itself on the consolidation of log records it was made for (`bench/speed.sh --only logs --memory 16g --takes`, degree 14, three pairs run in turn with and without it on a loaded machine, 2026-11-20). With the take, about 3 550 of the job's 3 659 blocks took their runs, about 30 had their values put back, and no chunk was refused. The job spent 13 % less processor time, 73.4 to 74.9 s against 84.6 to 86.5. It ran 1.4 to 4.8 % shorter, 12.3 to 14.0 s against 12.8 to 14.7, where 5 % was asked of it. Its inputs held 11 % more, 4 124 to 4 202 MiB against 3 690 to 3 778, where they were to hold less. A fourth pair, run while both sides took twice as long, is left out. A window taken keeps, for each key of the plan, a bit a row and a count a word of rows, by which a range's values are found (`VariantShredder.Ranks`), and the row of each value. For 400 keys a row in thirty holds, that is more than the rows' binary held: 2 to 3 MB more a window of 15 800 rows, an estimate from the structures' sizes that agrees with the 400 MiB measured. The windows the inputs decode ahead then waited for room 1 700 to 1 800 times a job, where they waited 20 to 220 times, and the job's time follows its inputs. Under 2 GiB nothing moved either way. The consolidation of metric records and the merge of short runs take nothing, their rows repeating or their runs short, and do not move. Turning it on needs a window that holds less than its rows' binary, which a plan of many sparse keys does not give while each key keeps a bit a row.

A merge of one piece is cut into slices of the key (`SlicedMerge`), so that it runs on more than one lane. The cuts come from the inputs' sparse indexes, as a piece's do, and their number from the job's rows and its inputs' bytes alone, one slice for 2^18 rows (`DatasetOptions.SliceRows`, internal), 64 at most, and no more than half the chunks an input holds of a column, about, never from the degree: the same job cuts the same slices at any degree. A slice reads, at each of its cuts, the chunk each of its inputs holds there, which the slice beside it reads too: sixty appends of a chunk a column each, cut in six slices by their rows alone, were opened whole by every slice, and four slices at once held the whole jobs' budget before the writer took a row. The job's flow takes the slices in order and writes their runs through one output, while the slices after the one it takes are merged ahead, each on a lane of the session that is free, by a merge bounded by its two cuts, three ahead at most. Their runs wait in order. A slice no lane took, the job's flow merges itself. A batch an ahead slice moves past is dated when the job's flow takes the slice's last run (`KeyOrderedMerge.Retiring`), so that the ledger gives it back once the runs the flow noted until then are copied; a slice's merge is let go once its runs are copied. A job's batches are priced for three slices ahead whatever its degree, and are not priced again during the merge, which would depend on the order the lanes ran in. Each slice counts what its blocks hold in an account of its own (`CountedAccount`), inside the job's inputs' account. The slices ahead start once the slice the flow takes gave its first run: what that slice holds by input open, times the inputs a slice reads, prices a slice when it is more than the price its inputs' batches give. A slice ahead is admitted while the room holds its price and what the slices merging may still take, the one the flow takes included, each up to its price; it keeps runs waiting while it holds no more than its price, then merges a run as the flow takes one. Its runs hold its inputs' batches: kept waiting by their count alone, 16 384 of them, a slice of log records kept every batch of its range, and two slices of two inputs held 608 MiB of a jobs' budget of 672. A run also ends at a slice's bounds, so a merge of two slices or more writes other bytes than a merge of one piece, the same at any degree. A job's result counts the slices it cut and those a lane merged ahead (`MergeSlices`, `MergeSlicesAhead`, internal).

A shredded variant column's chunk takes the most of a job's writer to compress: its rows read and laid out into the shredding's columns, each compressed in turn. As one item of a block's columns, it held every block after it: the chunks that compressed one took 19.9 s of the 31.5 s the backlog bench's writers ran at degree 14. A job's writer takes the chunk from its column as it reaches its target, and compresses it on a lane of the session's of its own when one is free, on the writer's thread otherwise, while the blocks after it go through and the column gathers its next chunk; every column's chunk goes so since, shredded or not, each emitted by a task of its own ([the write](11-write-strategy.md#9-a-datasets-objects)). Two of a column's chunks are in emission at once: one at a time, a chunk of a log's attributes took 139 ms to compress while the column gathered the next in 80, and the writer waited for the one before 1.9 s of a merge's 8.4. The chunk's blob is written where the column's chunk after the next reaches its target, or at a flush, the end of a group of rows or the completion, before anything the columns hold then: the same place in the file whatever lane compressed it and whenever it ended, so that the file is the same at any degree. It is compressed against the file's encoding ids as they stand, and the ids it met past them become the file's when it is written, in the order it met them, its tree renumbered onto them, as a chunk compressed across the writer's threads is. A file that holds no id yet compresses its chunks in place: an id new to a chunk at index 0 is left out of its tree as the default, where no renumbering reaches it. What the chunk holds counts toward the writer's gathering ceiling until it is compressed: the ceiling bounds the chunk and the next one together, which a job's memory is priced by, and counted apart they took 650 MiB of a job priced at 490, whose next plans the handle narrowed to eight inputs. It sends it on a lane of its own when the session's `LaneBudget` has one free, and the merge goes on staging the next block meanwhile; the block before lands first, so blocks go through one at a time and in order, and the file is the same on whichever lane they go. Without a free lane the block goes through on the merge's thread, as at degree 1. A job reads what an object holds at an end of a group of rows, once the block in flight landed, so that its objects are the same at any degree. A block that waits for its chunk counts among the bytes in transit by its rows' own bytes on the three ways it lands: copied into the transit, it holds each row's bytes; cut column by column, each column counts what its rows name; adopted where it was assembled, it counts its buffers, and for a shredded variant column's values what their rows name (`VortexFileWriter.WaitingBytes`). Its buffers alone would not do there: assembled run after run, a block keeps once a value equal, byte for byte, to the one gathered before it, so its buffers' size depended on which rows' values were equal, which a block whose values are not put back together cannot tell. On the three benches of the throughput work the two counts differed on 26 to 204 of the 78 to 204 blocks adopted a process, and no byte written changed (2026-11-20). Anything else that changes the writer, a write of a larger batch, the declaration of the key index at the object's end, its completion or its abandon, lands the block in flight first. At degree 14, the backlog bench's tier merge of 66 inputs went from 17.5 to 15.1 s and its consolidation of 69 inputs from 33.8 to 26.3 s (`vortex-queries --micro backlog --degree 14`, 2026-11-16).

A block's columns go through as items of the writer's fan, a column's statistics one item and its index builders another. A variant column whose shredded keys a job's object indexes feeds every key in its builders' item: each key read from the rows in its class, then its sheet, its locates and its statistics over the granules, every one over the block's rows. A log's attributes shred hundreds of keys, and that one item held every block: in a merge of 12 million log records at degree 14, the blocks' ingest took 9.7 s of the job's 13.8, and the merge waited 8.3 s for it. Such a column's keys now go through in two turns of the fan (`IndexWriter.ReadKeys`, `IndexWriter.FeedKeys`). In the first, beside the columns' statistics, the columns' index builders and each column's gathering of the block's rows into its chunk, one item reads the block's rows once for every key: each row's dictionary, and where each field a key asks for lies (`VariantFieldExpr.KeyReads.Read`). In the second, which holds them alone, the keys are dealt into as many groups as the writer has lanes, a key to each in turn, and each group writes its keys' columns from that read into an arena of its own and feeds their builders. The longest items go first in a turn, since a turn ends with its last item. Only the columns whose chunk is due then go through a turn of their own, to be compressed (`EmitDueAcrossAsync`): before, every block ran that turn for every column, to gather its rows, and a block now runs it in a third of the cases. No builder of a key reads another's, and each is fed the same rows in the same order, so the file is the same at any degree, byte for byte. On the backlog bench's logs (`--logs`, 30 million rows, 2 GiB), the jobs merged 909 and 965 thousand rows a second instead of 637 and 735, and the consolidation of all 30 million rows took 27.0 s instead of 43.6; the metrics' jobs, whose two variant columns shred a few keys each, took the same time (2026-11-16).

### The memory of a job

A job's flows do some work ahead of what they must: an input decodes windows past its own two, a merge in slices merges the slices after the one it takes on lanes of their own, a writer sends up to four blocks through its line at once. Each such unit starts only while its part's share of the job holds it past what the part holds, the inputs' for a window or a slice and the writer's for a block (`JobShares`), and the room the jobs' budget leaves the job holds it (`JobMemory.AdmitsRead`, `AdmitsMerge`, `AdmitsWrite`), the writer first: a window or a slice ahead leaves the writer what it was priced at past what it holds, a block in flight leaves nothing. A unit not admitted waits for its turn on the path the job takes anyway, holding no lane: the window decoded as the input reaches it, the slice merged by the job's flow, the block sent through once the blocks before it landed. What is written does not change. A job's result counts the units it held back (`AdvancesHeldBack`, internal).

A job's flow holds one of the session's lanes from its start to its end, taken once its memory is reserved, and gives it back while an object it writes waits for the store: a pipe the store's put has not emptied, or the put itself at the object's commit (`Execution.HeldLane`). Another work computes on the lane meanwhile, and the flow takes it again after, waiting for it while it holds none, as a job waits for its first. A lane given back goes to a work that waits for one before any work takes a free one, so the flow is served by the next lane anyone gives back: a unit's end, a worker's, another job's flow waiting on its store or ending. A slice merged ahead that waits for the flow to take its runs holds its lane meanwhile, but the flow does not wait for it. A job's result counts these waits (`StoreWaitsWithoutLane`, internal). A range of a piece that a worker writes keeps the worker's lane.

A job's memory is its blocks, counted under the session's jobs' budget (`VortexSessionOptions.JobMemoryBudget`). By default that budget is half the process's limit, read again as the limit moves, and each block a job rents asks the process too, which weighs it against the rest of its memory as it weighs a question's: given the whole limit and never refused there, the jobs' blocks and those the pool parked for them, 1 222 MiB, filled a heap held to 1.5 GiB, and a writer's own array found no room. The blocks of a job's inputs, their reads, their batches and the merge's keys, rent under one budget, which is never passed, and those of its writer, each object's writer and its sink, under another, both under the job's (`JobMemory`). The stores of an append reserve in the same budget what they hold, past it when they must but never past the process's own ceiling by more than a sixteenth, and write their largest partition sooner when it is refused.

Nothing a job's inputs hold is priced before the job runs to keep it within its memory, and no block is refused them to give the job up. An input reserves what it is about to hold just before it takes it, at a size it reads, and the blocks it then rents take the reserved bytes first (`MemoryReserve`, `CountedAccount`, `JobMemory.OpenInput`). It reserves at three moments. Before it reads the segments of a split, it reserves their bytes as the file's footer says them (`ScanSegments.Claim`). Before it decodes what a read of a chunk decodes whole, a dictionary's values, a run's ends and values, a compressed text, it reserves the bytes the chunk's header states: a number's width times its length, a boolean's bits, sixteen bytes a text's view, the uncompressed size its zstd frames declare (`ArrayDecodeContext.StatedBytes`). Before it decodes a batch, it reserves what the heaviest batch of the scan held so far, or before any what the object's entry says its rows weigh decoded, less the blocks its lane keeps of the batch before (`BatchAsyncEnumerator.BatchNeed`). A batch is the one weight no file states. What a step reserved and no block took goes back when the step ends. In a test, an input whose messages name a dictionary of 1.1 MB reserves that much at once before it decodes it, and runs no decode twice (`JobReserveTests`). A job priced each input before it opened any, from the handle's last job and then from the inputs' entries, and a block past the price was refused: the job gave up everything it had written, and the handle's next plan took half as many inputs.

A decode cannot wait in the middle of a chunk, so a lane never waits for room. A lane whose reserve does not hold what it asks, or that needs a block no reservation covered when the budget does not hold it, stops its split, resets its batch and leaves the split to the job's flow (`HoldBack`). The flow reserves what the lane lacked and runs the split again, its segments still held, at twice what it asked before when the run lacks room again, so that a batch heavier than any before it is reserved in a few runs (`RunHeldAsync`). The flow is the one place where a job asks for memory it cannot go on without, and before it is told no the job gives back what it holds past what it needs to go on, a level at a time (`JobMemory.MakeRoomAsync`). At the first level, the writers copy the runs they keep of the inputs' batches, and the inputs done and the windows the merge kept go. At the second, the blocks in flight on the writers' lines land. At the third, the slices merged ahead are given up and the batches decoded ahead given back, each merged or decoded again in its turn. At the fourth, the writers end their group of rows, each column writing what it gathered. The first three change nothing of what the job writes, and the last ends a group, a chunk more a column for the same rows. A slice merged ahead on a lane of its own asks through the runs it hands the flow, and is answered when the flow comes to them (`SlicedMerge.AskRoomAsync`). A job that holds memory never waits for another job's.

The lanes of one input no longer each decode a chunk's dictionary. Lanes that reached a chunk at once each decoded what a read of it decodes whole, into an entry of their own, rather than hold a thread for another's decode: of six inputs of 18 MiB open, read in batches of a mebibyte, the two the merge drained on thirteen lanes held 72 and 60 MiB (2026-11-21). In a scan that reserves, a lane that meets a chunk another lane is decoding stops its split as one short of room does, and the flow runs it once the chunk is published, no thread held meanwhile (`ChunkBusyException`, `RetainedChunks.WhenFreeAsync`). In a test, an object of 120 000 rows read six batches ahead decodes its six such children once in each of eight scans, a split having met another lane's decode 246 times and run after it, where the same scans without a reserve decoded 213 copies past them (`JobInputChunkTests`).

When the job has given back all it started ahead and a reservation is still not granted, the merge ends at the key it reached (`ReserveExhaustedException`) and the job commits what it merged, a piece of itself (`DatasetCompactor.StoppedAt`). The flow counts the rows it hands the writers of each input, and keeps the count as of each object sealed (`Handed`). Whether the object being written ends on a whole key decides what the job commits (`IMergedRuns.Stopped`, `StopVerdict`). A merge stopped as it opens an input knows it from the input's bound and from the next key of every input open. A merge stopped as an open input takes its next batch, the usual case, knows the next key of every other input and not that one: it is read in the input's file once the merge gave its inputs back, through the key's columns alone, from the row after the input's last batch (`DatasetCompactor.NextKeyAsync`, `SortKey.ColumnsOf`). The batch that found no room held every column, a variant's dictionary decoded whole among them; the key's columns hold a chunk of each of theirs. When every key left lies past the last one written, the object is sealed and the job commits every row it handed over. When a row left shares that key, or the key is not read, a value of it being a key of a variant column, or the merge was stopped by a block no reservation covers, the job drops the object it was writing and commits the objects it had sealed, each ended where its key did. The commit marks the rows taken at the head of each input as a piece's does (`PieceCommit`), an input taken whole goes, and the inputs it took nothing of stay as they were. The consolidation after it reads each input from past its marked rows, as a piece whatever it reads, and leaves the objects the stop wrote that end below where level 0 resumes (`PieceAsync`). An input's sparse index tells where its rows left start to a granule only, in which the last object the stop wrote ends: the handle that committed keeps the last key of the objects it wrote at their size, past which every row left lies (`VortexDataset.NoteTakenThrough`), and its next consolidation leaves them, the last too. An object sealed short of its size, the last of a piece that ran to its cut or of a merge that sealed it as it stopped, is taken by the next piece with its own rows, as it was. Without that key, the consolidation after a merge that stopped read again the 27 million rows the merge had just committed (2026-11-21). The key is the handle's own: another handle reads that object once more. A consolidation whose inputs keep no sparse index of their keys runs in one piece, and reads again every object of level 1 its inputs meet. In a test, a consolidation of four objects under 32 MiB, the third naming a dictionary of 32 MB, ends at the third's first key, commits the 6 020 rows below it and leaves three objects in level 0, and a handle under a budget that holds them consolidates the rest, every row read back once (`JobReserveTests`). In another, three objects start at the first key, the third naming that dictionary past its first 8 192 rows: the merge ends where the third's next batch finds no room, reads its next key, and commits 24 632 rows of 30 592 in one object, where it gave up everything. Sorted by a key several rows share, with the stop inside the rows of one service, or with another input still holding the service the last run ended on, it commits nothing. On the speed bench's merge of log records under 2 GiB, the first job ends so 5 s in and commits the 8 million rows it merged, where 7.2 s of merge were thrown away; consolidated to the end, the dataset holds the 30 million rows a consolidation in one job leaves, by their digest (2026-11-21).

A stop commits only where a commit of a part is sound: a tiered merge without late rows, each object of a level past 0 taken whole or not at all, a level's objects being disjoint by key, and no input that carries the counts of rows a delete marked taken in part (`DatasetCompactor.Commits`). A job that may commit nothing, a leveled exit or one stopped before it sealed an object, gives up its objects and its blocks and ends as such, an outcome rather than an exception (`JobRun.Stopped`, `JobStopped`), and the handle plans again. It keeps, for each input the job had opened, what the input held open when that is more than it was counted at (`KeepOpen`, `VortexDataset.MeasuredOpenBytes`), and the next plan counts the object at that. A job that ends so after one of its kind, with nothing learned of its inputs and no fewer of them, has its writer gather half as much (`VortexDataset.NarrowWriter`, `GatherCeiling`), until a job as wide commits. A writer holds some 185 MiB past its columns at degree 14 and 2.3 times what it gathers, so half the gathering takes 100 MiB off it: a consolidation of ten inputs of log records under 2 GiB, 330 MiB in its inputs at their shortest batches and 361 to 385 in its writer under a jobs' budget of 672, ran within 536 MiB, its writer at 274 to 282, once its writer was halved (2026-11-20). A job that still ends so with its writer gathering a mebibyte has nothing left that would make it smaller. The next one runs in its turn, one such job at a time in the process and holding nothing while it waits (`DatasetCompactor.RewriteInTurnAsync`): it gives back what it started ahead as any job does, then goes past its budget by what it cannot go on without (`QueryMemoryBudget.Past`), where another would end. Failed instead, it would fail at each plan after it for as long as the memory lacked, another program of the machine holding it, and its partition would be compacted no more.

The writer can wait on the job's flow alone, between two blocks or before a chunk leaves for its emission: a lane of it is in the middle of a chunk it cannot leave half encoded. There it reserves the copies whose size it counted (`JobMemory.WriterReserve`, `ReservingAccount`): a block's rows as it is assembled, what they name less what its arena already holds, and a gathering column's chunk as its nodes are copied into one. While the job does not admit what it is about to take past what it holds (`JobMemory.AdmitsWrite`), it waits for what it has in the air: its blocks in flight land before the next is assembled, and its chunks in emission end, the oldest first, before another leaves, at the end of a group too, where every column left at once (`VortexFileWriter.RoomAsync`). A wait changes nothing of the file: a chunk's blob is written at a point of the rows' own order, whenever its emission ended. Once it waited for all it had in the air, the job gives back what its inputs started ahead (`WriteRoom.MakeRoomAsync`), and with nothing left to wait for the writer goes on all the same.

The job tells its writer two more things (`WriteRoom`, `JobMemory.WriterRoom`). Whether it holds what the writer holds (`JobMemory.HoldsWriter`): the writer's arenas keep their blocks from one use to the next, a lane's workspace of leaves, an index's keys, a staging, which spares them the pool and the budget each time, and each gives its blocks back where it kept them once the job does not (`VortexFileWriter.KeepsBlocks`). And how many leaves of a shredded variant's chunk it lays out at once: the writer reserves the largest of them each at its own size, as many leaves never laying out more than as many of the largest, without waiting, and writes at once as many as the job admitted, one at least (`VortexFileWriter.LeavesAtOnce`, `VariantShredder.Shredding.LargestLeaves`). It reserved each at what the largest lays out until 2026-11-22, a bound where a size was at hand. Neither changes the file: the leaves are grafted in the blob's order whenever each was written. A consolidation's writer under 2 GiB at degree 14 held 339 to 358 MiB of a share of 269, of which the blocks its arenas kept 70 to 100, the leaves laid out at once on fourteen lanes 84 MB, what its columns gather 100, its sink 27 (`--block-sites-of VortexFileWriter`). Never kept, the blocks brought it to 251 to 284 MiB and took its job from 4.6 to 5.4 s to 7.3 to 8.1 s; given back only while the job does not hold the writer, they leave it at 269 to 274 MiB in the same 5 s (2026-11-21).

A job's parts ask the process too, and leave each other what they need. Work started ahead, a window, a slice, a block in flight, a chunk in emission, is admitted only while the process holds it (`JobMemory.ProcessHolds`): the jobs' budget is a share of the process's limit, set once, and what the process can still take moves with its heap and with the room its slabs keep free. And an input reserves what it cannot go on without within the inputs' share of the job's memory, three fifths of its budget, whatever its writer holds (`JobMemory.AdmitsInput`, `JobShares.Inputs`, `MemoryReserve.Admits`). Without it, the inputs of a merge of 23 objects of log records took the whole of a budget of 672 MiB under 2 GiB, its writer 214 to 227 MiB past it, and a reservation of 4 to 8 MiB was then not granted: the job was given up, 5.5 to 9.1 s of merge, in three runs of three; held to their share, it runs to its end in 5.2 to 7.2 s. For a day the room an input left was what the writer had been counted to take or had held at most, a count made ahead where the share is dealt once (2026-11-22). What these rules were first written against was a loss that came and went. The inputs of a consolidation of 60 million log records took 484 MiB of the budget's 672 while its writer held 190; the writer took the 80 its chunks needed past the budget, and the process, the rest of its memory at 1.2 to 1.35 GB of its 2 GiB, refused a lane of the writer a block of 4 to 64 KiB in the middle of a chunk: the job lost the object it was writing, 8 to 9 s of merge. A lane was refused so in both runs made before the writer gave its kept blocks back, and since in one run of seven: none of three without these two rules, one of two with the first alone, none of two with both. What the two rules change of it is therefore not shown; the writer's 80 MiB less is the likelier cause (2026-11-21).

The refusal itself was the process's and not the job's. Read every 10 ms, the run that lost its object had 287 MiB of work reserved when the lane was refused, under a ceiling of 1 344 MiB, the writer within its share; the process counted 1 203 MiB of rest, of which its pool kept 505 MiB, 464 free in its slabs, and the block asked for would have been cut there. A block the pool keeps is memory the heap holds already: since then the pool is asked first, and such a block is counted by the job's budgets and no longer weighed against the rest of the process ([queries](16-queries.md), the budget). A job's line gives the blocks taken so while the process left its work no room, and those past the sixteenth a block may count past, which were refused before. A block that needs a new slab or an array of its own is still weighed, and a lane of the writer that is refused one in the middle of a chunk still loses the object it writes.

What made the process count itself full was its reading of the rest. Two runs of six still lost their object after that, by an input's reservation of 10 MiB and by a writer's block of 8 MiB the pool did not keep in one piece, the process counting 1 458 MiB where it held 1 276. Read part by part every 10 ms, the rest grew by 201 MiB at one collection: the budget took off the heap the fewest bytes the work had measured since its reading before, 210 MiB, a low the job goes through as its inputs give their windows back at the end of a slice, where it measured 361 to 481 MiB when the collector ran. The budget then noted what the work measured at the first move after each collection and took that off; it has since come to count what the library allocates and lets go of instead, which no give-back moves ([queries](16-queries.md), the budget). Six runs of the same backlog then lost nothing, in 62 to 63 s each; the process counted itself past its margin on 0 to 9 readings of 6 000 a run, for 11 to 37 before, and each of those looked at was the heap's own: 750 to 965 MiB beside the blocks, 390 to 450 of them let go and not yet collected. The heap is used closer to its limit for it: 1 466 to 1 504 MiB at most under a hard limit of 1 536, for 1 373 to 1 467 before. A writer's arenas no longer follow what the process leaves its work (`JobMemory.HoldsWriter`): a block an arena gives back went to the pool, which the process then counted with the rest, and made it no room; they gave their blocks back 61 to 465 times a consolidation, for 1 816 to 3 331 (2026-11-22).

What a lane of the writer takes past what was reserved is still counted past its budget rather than refused, the process's limit bounding it (`QueryMemoryBudget.CountsPast`). On the 60 million rows a writer holds 288 to 292 MiB at most for its share of 269, where it held 357: the plan therefore counted, until 2026-11-22, a writer that gathers to its ceiling at what the writer of the handle's last job had held, a measure of one job counted for the next and the last such number left. It counts a writer by its share and its gathering ceiling alone since. A lane the process refuses a block still loses the object its writer was writing.

On the backlog bench under 2 GiB at degree 14, 10 million log records compact in 4 jobs and 11 s, no job given up, read and written 1.72 times over, the most a job's blocks held 606 to 611 MiB of a jobs' budget of 672, where jobs priced before they ran took 8 jobs and 13 s, one given up, at 2.14, and where, before the writer gave its kept blocks back, a job held 683 to 690. Sixty million compact in 16 jobs and 64 to 67 s at 3.02, no job given up in two runs, the most a job held 652 to 661 MiB, where they took 16 jobs and 59 s at 3.02 priced before they ran (2026-11-21). With memory free, under 16 GiB, the speed benches write the same bytes: 6.4 s for a merge of log records against 6.1, 2.3 s for a consolidation of metric records against 2.1, 1.0 s for a merge of runs against 0.9, one run each.

Objects written before entries said what a reader holds open are counted too light, 5 MiB open for objects that hold 75 to 90, and a handle's first plan over them takes too many. Its merge then ends at a key and commits what it merged, the handle keeps what each input held, and the next plan counts them at that. An object a job writes says what it holds, and is counted right from then on.

A job reserves what it holds at least (`LeastBytes`: its inputs open at the fewest rows a batch takes, and its writer) before it reads anything, in one step (`QueryMemoryBudget.ReserveAsync`). When another work holds the room, another table's job of the same process, the job waits its turn, the oldest first, and takes the room in the step that gives it back, so that none passes it; no thread waits meanwhile. It then runs at its width, where its first block refused gave it up and the next plan narrowed it, the objects it wrote meanwhile smaller for a tier more to rewrite. The grant funds the job's own budget (`HardChild(MemoryGrant)`): its first blocks take the grant's bytes, which the jobs' budget counts already, and ask the budget for the rest; what is left of it goes back when the job ends. Once it holds memory, a job never waits for another job's: its inputs reserve as they read, and it gives back what it started ahead or ends its merge at a key, as said above. A reservation past the budget's ceiling, or one that nothing under the budget holds the memory to make room for, which no release would wake, is not made, and the job starts all the same.

An object's entry says what a reader holds of it open (`ObjectEntry.OpenBytes`) and what its rows weigh decoded (`ObjectEntry.DecodedBytes`), both counted by its writer. An open input does not weigh its batch: eighteen inputs of log records open at once held 404 MB, of which 243 were the values of their variant column's dictionaries, decompressed whole, and 147 the segments they were read in (2026-11-21). A row read needs the value its code names, so a reader of any row of a chunk holds the chunk's whole dictionary, and no setting of the reader lowers it. Nothing in a commit told that weight: a column's bytes and chunks give its average chunk encoded, never what it decodes whole. The writer counts it as it encodes each chunk (`ArrayBlobWriter.Workspace.Whole`): the canonical bytes of the children a read of a part of the chunk decodes whole, a dictionary's values, a run's ends and values, the positions and values of a sparse column and of patches, each in the block a reader's pool hands out for it, the next power of two. A chunk holds open its own bytes and that count. A column holds open its two heaviest neighbouring chunks, since a reader that crosses from a chunk to the next holds both, the batch before still borrowing the first's dictionary while the next decodes the second's. The object holds open the sum of its columns, and its object dictionaries, their bytes and their values. In a test, an object of 210 KB whose messages lie in two chunks, each with a dictionary of 1.1 MB decoded in a block of 2 MiB, says 4.6 MB open; a scan of it held 2.2 MB within its first chunk and 4.3 MB across the two, at its shortest batches. The decoded bytes are what a reader's batches of the rows weigh: the canonical bytes the rows named as they were written, less the texts a column written against a dictionary or in runs keeps once, which a batch names by views into what the reader holds open, and, for a shredded variant, the typed columns and the values a reader decodes beside the rows it puts back together. Those 40 000 rows, which name 22.6 MB of texts, say 1.76 MB, 44 bytes a row.

A job counts each of its inputs at a window, from the input's entry alone, before it opens any (`DatasetCompactor.Window`): what the object holds open, its reader's own 128 KiB, and three batches of its rows, the one the merge reads, the one its scan decodes ahead and the one before, kept until the writers copied the runs they took of it, a row at what it weighs decoded and its key encoded beside it. A merge opens an input when it reaches its first key and lets go of it past its last, so the inputs open at once are those whose keys meet, and what they hold together is the sum of their windows along the keys, an input counted from its first key to its last (`DatasetCompactor.Peak`, a sweep of the inputs in the order of their first keys). The objects one merge wrote lie one after the other along the keys and are never open together. An input done goes once the writers have copied the last runs they took of it, a few blocks later: before the merge opens an input that would not hold beside the ones done, it has the writers copy those runs, their blocks in flight through, and the inputs done go first (`KeyOrderedMerge.LetGo`). On one lane, where no input decodes ahead of its own, the scans of ten appends of log records held 0.87 of their windows at most, and those of three merged objects of 2.5 million rows 85 MiB where their entries say 82 and 83 open (2026-11-21). It priced an input by what the handle's last job had measured its inputs to hold a row of their batch, and before any job by a measure of one input and a first guess of three times a row's weight, and counted every input of level 0 as open at once: a job of inputs of another shape than the last was refused a block and given up, and a partition whose objects two merges had left one after the other was said as wide as before.

The count of an input's window chooses a job that has every chance to hold. It no longer keeps a job within its memory: an input that holds more than it was counted at reserves it all the same, as it reads it in its file. An object written before entries said what a reader holds of it is counted at its open chunks' bytes as its commit says them, encoded, the least it holds and a number read. It was counted at three times that, a guess: 14 MiB counted an input of log records that held 90 to 150, and the first job of a handle over such a store was given up, 4.9 s of work thrown away (2026-11-21). A job that ends short of room with nothing it may commit keeps, for each input it had opened, what the input's own account held at most when that is more than it was counted at (`DatasetCompactor.KeepOpen`, `VortexDataset.MeasuredOpenBytes`), and the next plan counts the object at that.

A job is bounded by three quantities, none of them a model. Its width, by what its inputs open at once hold of the budget less its writer, each at its window. Its bytes, by what the session's scratch leaves, its budget's room or nine tenths of its directory's free space, and by what it can commit in time: a quarter of the retention window at the bytes a second the handle's last job read, since a commit refuses objects begun half the window ago. The same bound sizes a piece of a consolidation, an object's size at most. A merge of a size class takes as many inputs as the three hold, the fan-out at least.

A job that reads 16 MiB or more reads its inputs through the local scratch (`JobInputs`): each object is copied once, as the first pass asks for it, to a directory of the job's own, its bytes as the store holds them, sealed when the dataset seals them, and decrypted segment by segment as the job reads them from the disk. The copy is one request to an HTTP store (`IObjectStore.CopyToAsync`), its body written to the file as it arrives, where reads of 4 MiB cost 256 requests an object of a gigabyte. A store on the local disk or in memory (`CostProfile.LocalDisk`, `CostProfile.Memory`) is read in place: a copy would only move the bytes to the disk they lie on, or that the process holds already. That takes a scratch on a disk, the session's `ScratchDirectory` or the default one, never a file system in memory, which would take the memory it saves, and room there for its inputs: under the session's `ScratchBudget`, or a tenth of the directory's free space kept. Without one or the other the job reads its inputs from the store, in more requests. The directory goes with the job; one a dead process left is removed by the next job once a day old. Below 16 MiB the copy saves nothing: a maintainer's 49 jobs of a few small objects each made 2 443 requests in 35.3 s read from a store answering in 20 ms, and 2 450 in 36.4 to 36.7 s through the scratch.

A merge reads its inputs in batches of the most rows at which its inputs open at once hold what the budget leaves once its writer is counted (`DatasetCompactor.InputBatchRows`): a power of two between 1 024 rows and a window, counted from the inputs' entries alone, so the same at any degree and on any run, each batch decoded on its own, so that what a merge holds of its inputs does not grow with them. A merge in slices sizes them for the slice it takes and as many of the three priced ahead of it as that room holds at the shortest batches. The backlog bench's consolidation of 9 million rows merged 345 000 rows a second from 74 inputs under 2 GiB, at the narrowest batches its budget left, and 263 000 from 300 inputs under 8 GiB, at a block and more. A job's budget is dealt in shares as the job starts (`JobShares`): two fifths to its writer and the rest to its inputs. Under 2 GiB at degree 14, a tier merge of log records held 428 MiB in its inputs at their peak and 279 in its writer at its own, and a consolidation of log records 361 to 385 MiB in its writer, of a jobs' budget of 672 (2026-11-20 and 2026-11-21). The writer's columns gather what its share leaves them at most, the share over 4.5, past which a column writes its chunk early: a writer held 3.3 to 4.6 times what its columns could gather, their chunks in emission and their copies, its shredding's copies, its flights and its lanes' workspaces past them (`JobShares.WriterPerGathered`). That is 60 MiB under 2 GiB. It was an eighth of the jobs' budget, 84 MiB there: a quarter left the inputs less room, and the backlog compacted under 2 GiB in 17 jobs and 55 s instead of 11 and 49; a sixteenth took 8 jobs and 48 s, its object 2.3 % larger. The shares bound the writer by what it counts, never by the memory it measures as it goes: a chunk written early, or one landed early, because of what the writer held at that instant would make the file's bytes depend on timing. A writer whose shape holds more than 4.5 times what it gathers, a sink that holds an object below the bytes it streams from, blocks of 8 192 rows of a kibibyte each, still passes its share. Which column writes early is decided before a block's columns gather, from what they held then: the one that held the most, when together they held past the ceiling. Read as the columns gathered side by side, the total moved under the lanes, and an object's bytes changed by a few hundred from one run to the next at one degree. A writer is priced at 4.5 times what its columns gather, its share at most (`WriterCost`), and one that gathers to its ceiling at what the writer of the handle's last job held when that is more: under 2 GiB at degree 14 a writer gathering to 60 MiB held 320 to 354 MiB of a share of 269, and counted at its share it left its inputs 403 MiB, which they took, and the job was refused a block for the writer (2026-11-21). It was priced at what the handle's last job measured, and before any, a writer that shreds variants at five times its gathering ceiling: priced at the ceiling alone, the first job held 322 MiB in its writer over log records and 332 to 368 over metric records under a ceiling of 84 MiB, and was refused, then narrowed, twice; priced at four times, once every column's chunk was emitted by a task of its own, it held 344 to 384 MiB, its gathered chunks in emission 204 to 246 of it, and a consolidation of 74 appends was given up after 8 to 10 s of its 11 four times in ten. A floor of a block of 8 192 rows held 4.7 GB for a merge of 201 inputs of metric records; under a block, the decoders decode a range of a chunk all the same. Each input decodes its next batch on a lane of its scan while the merge takes the runs of the one before, so that the merge's thread chooses runs rather than decodes them: it decoded every input's columns before, their variants rebuilt, a tenth of a consolidation's processor on the chain every lane of the writer waited for. An input then holds two batches and the one before them, which its window counts. Past its two, an input the merge reads decodes further windows ahead, from a pool the merge's inputs share, as many as the session's lanes but the merge's own: it takes one once the merge reads it, from its second batch on, and gives it back as the merge passes the window, so that the input the merge drains decodes on several lanes while those it waits on hold their two. The merge takes its inputs in the order of their keys, so the windows start in the order of their first keys whatever input they belong to. A window is taken only while the inputs' share holds it past what the inputs hold and what those the merge has yet to open were counted to take (`JobMemory.StillToOpen`), and while what the jobs' budget leaves the job, less the window, still holds what the writer was priced at, or held at most in the job when that is more, past what it holds now: an input the merge reaches finds the room its window was counted at, the writer's room comes first, and a writer whose chunks come and go takes again what it held once. A window is counted at its batch alone, which its lane reserves as it comes to it, the split left to the job's flow when the reserve does not hold it. It was counted at a batch of its input's rows and at what the input holds open once more, while the lanes that reached a chunk at once each decoded what a read of it decodes whole: of six inputs of 18 MiB open, the two the merge drained on thirteen lanes held 72 and 60 MiB, the others 24 (2026-11-21). The batches are the inputs' splits either way, so the bytes written do not change. An input's scan holds in flight its own two windows and the shared ones it took, whatever a split holds: the bound any other scan keeps on the bytes of its splits in flight, 48 MiB, is that of a consumer that reads each batch as it comes, and it held an input of log records, whose split of 15 000 rows holds 40 MiB, to one split in flight where its job prices it at two. That input took no shared window, and the merge waited for 31 % of its inputs' batches with half of the session's lanes idle. Held to its window, a consolidation of 23 such inputs runs in 6.1 s where it ran in 7.2, on the same processor time, its inputs holding the same 3.7 GiB (`BatchAsyncEnumerator.InFlightSplits`). A consolidation's census counts its inputs on as many lanes as the room the jobs' budget leaves holds, each priced at an input and a slice of a wide shredding. An input whose count the room refused beside the others is counted again alone once they are done, rather than give the job up. A large input whose directories do not tell every variant column, of a million rows or more twice over (`DatasetOptions.CensusPartRows`), of one value and without deleted rows, is counted in parts of its rows side by side, each whole chunks of its first variant column and a million rows at least, cut where the file's chunks end and never by the degree. The parts' censuses are added in their order, then the paths its directories tell, which is the census of its rows counted one after the other while a path holds fewer keys than a census counts (`PathCensus.MaxKeys`), and the same at any degree past them. The first pass of the metrics consolidation, 74 appends written before their directories counted doubles, took 1.3 s of its job's 6.3 s on one core: 72 inputs counted in 2 to 8 ms each, side by side, and the largest, 21.4 M rows, in 1 336 ms alone. Counted in parts, it takes 0.3 s, and the job 5.2 to 5.7 s, the same bytes written (2026-11-18). A job's result counts these inputs and their parts (`CensusParts`, internal). A piece's ranges run side by side as many as that room holds, each priced at its inputs and its writer, one at least.

A merge puts the rows of one key in the order of the job's inputs, as a key-ordered read does, whatever the batches its inputs are read in. An input that held the smallest key used to run on through the keys equal to another input's, which kept its run longer, but whether it did depended on where its batch ended, and the batches follow what the job measured: the same rows compacted at one lane and at four wrote objects whose rows of one key came in another order. Compacted on copies of one store, an object is now the same bytes at any degree and on any run, segment for segment.

`ConsolidateAsync` consolidates a partition at once when what its inputs open at once hold at their shortest batches, and its writer, fit the budget (`DatasetCompactor.Fits`). Otherwise it merges the partition's size classes first, a pass at a time, each pass committed, until they do: the passes of an external sort, each one durable and visible to readers. A partition with no merge of its classes due merges, of the objects of level 0 open together where its inputs hold the most (`DatasetCompactor.OpenAtPeak`), a run of neighbours in the order of the tree, those between them with them: as many as a merge holds or as leave that many once merged, whichever is fewer, and of such runs the one of the fewest bytes that fits (`CompactionPolicy.NarrowingOf`). The maintainer's plan does the same for a calm partition. The objects a merge writes are open one at a time, so each such merge leaves fewer inputs open where the partition held the most, even when it writes as many objects as it read. The rows of the inputs merged are written once more for each pass, a logarithm of the inputs in base the width: 35 objects under a width of 14 take two merges, of 14 and of 9 at most, then the consolidation. It took the lightest neighbours of the whole level, counted all open at once: under 2 GiB, a backlog of 240 appends of log records, 60 million rows, was merged 262 times, two objects of 145 MB into two at the end, and failed before its consolidation ever fitted. Narrowed so, it consolidates in the jobs and the time said above, into four objects of 99 to 100 % of the 256 MiB aimed at and a rest of 71 % (2026-11-21). A merge of size classes takes the fan-out at least, but no more than a merge holds open at once, two at least.

A variant shredded into many columns is read a window and a slice at a time ([shredded variants](21-variant-columns.md#5-the-worst-cases)), and written a typed column at a time ([the write](11-write-strategy.md#10-shredded-variants)). What memory cannot hold goes to disk: the runs of an object's hashed key index and of a partition's postings past their scratch's memory. `CompactionResult.RangesAtOnce`, `MemoryReserved` and `ScratchBytes` say how many ranges a piece ran at once, 1 for any other job, what it reserved and what it spilled, and `vortex-queries --print-jobs` prints them beside the process's memory over each pass.

### Late rows under levels

Under levels, a row that comes after rows of later keys reaches level 0 with its append, and a job that
merges it into the level below rewrites what its key meets there: a row a few seconds late made almost
every exit of level 0 read the last object of level 1, and write it whole again. So an exit keeps such
rows apart. The rows at or before the last key of the objects it meets in its destination lead its
merge in key order; it writes them back to level 0, reads its sources alone, and those objects stand.
Level 0 holds overlapping objects anyway, which every question reads by their summaries. The rows stay
apart while they weigh an eighth of the rows of the objects they meet at most, and while level 0 holds
fewer such objects than half its ceiling: an exit then takes the objects that came in order alone, once
they pass the ceiling, and may leave late objects up to that half. An object is late when every key it
holds lies at or before the greatest key of the levels above 0, which the last object of each level
gives. Past either bound, an exit takes all of level 0 and merges it with what it meets, as before.
Level 0 keeps within its ceiling throughout. On 9 600 rows appended 100 at a time, 2 % of them a little
late, the exits read 7 785 rows of the level below and rewrote 17 100 rows, 1.78 a row, against 13 000,
1.35 a row, when they all come in order (`DatasetLateRowsTests`).

### Rollups

Once no job is due, the background loop sums the counts of the deepest level's objects into rollups (`RollUpAsync`): runs of about `DatasetOptions.RollupFanout` consecutive objects, 64 by default, cut where the partition changes, a rollup of rank 1 each, then runs of as many rollups a rank up, each summed from what its children keep, with no row read. The tree of rollups lies beside the levels, and the header carries its root (field 26). A commit that puts or takes away an object takes away every rollup whose range holds a key it changes, which a later call sums again.

An encrypted dataset's rollups are sealed as its data objects are ([datasets](18-encryption.md#63-datasets)): each bound to the uid its entry records, which its reader checks, and its entry records the bytes the store holds, as a data object's does. A rollup is read through the same sealed reader as a data object, so a reader of 0.14, which already opened rollups that way, reads them too. Before, a sealed store wrote none: a question over a long range of an encrypted dataset read the counts of each object.

A question takes a whole rollup, from the highest rank down, when the union of its objects' summaries
proves the filter and the constant keys as one object's would, and its totals carry what the question
reads. Otherwise it may take the rollup bucket by bucket, each bucket's summaries the rollup's with the
key's first column bounded by the bucket's values, when that costs less than the children's counts, a
request weighed as a mebibyte read. The walk then skips the subtrees a rollup it took covers whole. A
rollup's counts and sketches give each chunk its first entry and its XXH3, and end their header with
its own, so that a question on a few values reads the header, then the chunks of those values. Over
thirty days of 2 000 routes, an object a day, a count of every route reads two rollups and the counts
of the three objects no rollup covers yet, 7 requests and 324 254 bytes, where the objects' counts take
a request each (`RollupBudgetTests`).

A rollup also sums the trees of the paths of each list the handle declares (`DatasetOptions.ListPaths`), when every
child keeps them: each emitter's trees folded into one, an emitter one child gave its tree up for, or whose sum passes
16 384 nodes, kept with no tree. A group by prefixes of one emitter takes the rollups whose summaries prove its other
conjuncts before the objects, as a count takes them ([indexes](10-indexes.md#4101-vorticitypathcountsv1-the-paths-of-a-list-by-emitter)).

### Resuming a long job

A job that consolidated a day of the design's rate into one object would read and write some 170 GB;
its objects of 1 GiB each make that some 160 objects, each a job's part, and a failure
starts it again from nothing: its object is one upload, whose writer holds until the end what the end
writes, the chunk directories, the zone maps, the postings' pages, the census of the paths. Three ways
to lose less were weighed, none built:

| | how | what it takes | what it leaves |
|---|---|---|---|
| a checkpointed upload | at the end of a part, the writer saves its state beside the upload's parts, and a job that fails takes the upload back from there | every builder of the writer able to save and restore itself: its open chunks, its pages in the scratch, its counts, the granule being written | gigabytes of state saved at each checkpoint, and a writer twice as hard to change |
| the object built from parts | a partition's rows written as several objects first, each committed alone, then the partition's object assembled from theirs | parts that keep the shredding they chose; the object's tables merged from the parts' | the partition rewritten whole a second time, unless it is assembled by copying the parts' segments, a format change |
| a smaller object | the size the layout's objects aim at (`DatasetLayout.ObjectBytes`) cuts a partition's rows into objects of that size | nothing new | more objects over a window, a request each |

A fourth way is built: a consolidation that reads more than the layout's object size runs a piece at a
time (`DatasetCompactor.Pieces`). Each job takes the keys of the partition below a cut, the first key of
a granule of its inputs' sparse indexes past eight objects' size of what is left (`DatasetOptions.PieceObjects`,
internal), moved up so that no object of level 1 lies across it; it writes them to level 1 and commits.
The size is fixed: sized by the session's lanes, a piece wrote other objects at another degree. The inputs of level 0 it took rows of go
back to level 0 in the same commit with those rows marked, as a delete marks them, a run from row 0 since
an input's rows are in the key's order; one it took every row of goes. The next job's plan finds what is
left and consolidates the next piece, each input read from past its marked run, the objects of level 1 the
earlier pieces wrote left out. A failure loses one piece, and each piece commits within its own share of
the window. A consolidation runs in one piece when an input keeps no sparse index of its keys, or carries
the counts of rows a delete marked, which a piece's marks would leave behind. Each piece writes the
partition's index again, its objects' postings with those the index before covers still: a partition of
`P` pieces writes its index `P` times, a cost that grows as `P²` in the index's bytes, measured before it
is changed.

The third is there today: a dataset whose failed jobs cost too much declares a smaller size, and each
job at risk is that much smaller. The second is the shape of a job that resumes, at the price of a
format change, and waits for a measure of how often jobs fail. A delete that marks an input while the
job runs is the common reason a job starts again: its commit abandons the job, whose outputs no version
names and which the job deletes at once. Carrying the delete's marks over to the outputs would answer it
without either, and is not done.

### Cleaning up after itself

A job deletes what it replaced, after its commit and never before. The handle notes the objects the
commit took out, with the version that took them out and when it knew that version to be the latest. A
version stays retained while the commit that superseded it is younger than the retention window, or
while it is among the versions the dataset keeps whatever their age, as the vacuum judges it: an object
taken out by version `R` is read by version `R - 1` last, and goes once that version is no longer
retained. The handle deletes what is due at the end of each job, and when a step finds nothing to
compact, in batches of a thousand keys, without listing the store or walking a tree. Its clock reads the
time a little after the store dated the commit, so it deletes a little later than a vacuum would, never
sooner. A job whose commit applied nothing deletes its own outputs at once.

The notes live in the handle. What a handle closed or a process ended leaves noted, the objects of a job
that crashed before its commit, and every commit object, stay the vacuum's: a commit object is shared by
the trees of the versions after it, and only a walk of the retained versions tells which ones nothing
reads. A store under a retention lock deletes nothing before its lock lets go, which the vacuum waits
for: there, the handle notes nothing.

## 4. Folding marks where no merge goes

A purge is a job with a single input: an object rewritten alone, without its marked rows, in its own
level. Its keys stay inside the old range, as with a rewrite by a delete (see [deleting
rows](13-dataset.md#12-deleting-and-updating-rows)). It is the trigger the top level otherwise lacks.
That level is never compacted into itself, because its objects are key-disjoint, so its only dead
rows are those a delete marks.

An object is purged when its marks pass a threshold below the delete's own: half the share, or half
the vector cap. The object is then rewritten by maintenance, rather than by the delete of an
application that asked to remove ten rows. Purges are ranked by the bytes they free per byte they
write, which for one object is its marked share, and the descent of the
[planning](#3-planning-in-the-depth-of-the-tree) section finds it.

The reason is the leaf pages. A vector lives in its object's leaf entry, and every commit that marks
a row in any object of a page writes that page again, so a page's bytes grow with the vectors it
holds. The churn bench measures it on ten million rows. Each update or delete takes ten keys in a row,
one run in one of the 31 objects of level 4, and those objects' entries share one leaf page. A commit
writes 23 KiB while the vectors are empty. With vectors capped at 1 KiB, the default, the fullest
objects start being rewritten after 15 000 commits, and a commit writes 63 to 101 KiB from then on. At
a 4 KiB cap no object has been rewritten after 30 000 commits, and a commit writes 116 KiB and is still
growing. A purge that keeps the vectors under their cap keeps that page, and every header, smaller
than the cap would let them grow.

`CompactionTrigger.Marks` implements it, at half a delete's limits, ranked by how due an object is:
its marked share or its vector size, relative to half its limit, whichever is further along. The
vector's limit grows with its object, a thousandth of its bytes and never under 1 KiB. Under an
erasure delay (`DatasetOptions.ErasureDelay`), the age of the object's oldest mark relative to half
the delay takes the place of the vector's size, and a purge it makes due is
`CompactionTrigger.Erasure`: the delay is a bound the application owes, the vector's bytes no
longer trigger anything there, and the tallies then lead the plan to every object with marks. The
tallies carry the largest share and the largest vector under every page, so the plan only walks to
objects that may be due. On the churn bench the purges move the rewrites more than they remove them.
Once the vectors have filled, a commit writes about 56 KiB rather than 77, compaction about 83 KiB
rather than 65, and the two together the same 140, with the same reads and the same store size. What
the purges buy is where a rewrite happens: in compaction rather than inside a user's delete, which a
background driver takes off the write path altogether, plus the fold the top level otherwise lacks.

### Keeping marked pages small

Three measures keep the cost of marked pages down.

A commit writes the pages it changes once, in its pages region, with no second copy in the header.
The region follows the header, so a page that ends inside the read that opens the commit needs no
copy in the header: the reader keeps the part of the region that read brings back. Inlining those
pages in the header as well would make a commit object 39 % larger on the churn bench (26.6 KiB on
average over the first 15 000 commits, against 16.2) for nothing a reader needs. What a header carries
is the pages its own commit wrote that end past that read.

A header carries no page another commit wrote, marked or not, and says instead where the version that wrote it keeps its pages, so a page only costs the commits that change it. A reader that opens the version reads that page in one ranged read when it walks the level. A handle keeps, from one version to the next, the pages it read and the regions its last versions' open reads held (see [objects and keys](13-dataset.md#3-objects-and-keys)), so neither its commits nor its refreshes read the page again until a commit changes it. Leaving out the leaves with marks alone made a commit object 30 % smaller on the churn bench (11.3 KiB on average over the first 15 000 commits, against 16.2), with the same reads. Leaving out every page another commit wrote took 43 % off an append on a dataset of 40 consolidated partitions (122 KB against 212), for one request more to a cold question whose path the last commit did not write.

A vector past 256 bytes is stored out of line. The commit that writes the entry puts the vector's
bytes into its own commit object, as an index fragment is (see
[fragments](13-dataset.md#64-fragments-in-commit-objects-transient)), and the entry carries a
reference in their place. Its inline length of zero, which no vector in an entry can have, tells a
reader that only knows vectors in line to refuse the entry. The entry keeps its count of marked rows,
so a plan, a tally and a count without a filter still need no read. A read of the object fetches the
vector alongside the object's open, through the version's pages: the region the commit's opening read
holds, the handle's cache, where the writer leaves what it wrote, or one ranged read checked against
the reference's hash. Vacuum keeps the commit object a vector lies in, and verification reads every
vector. This is how Delta Lake stores a deletion vector past its inline size, and how Iceberg stores
every one, in a Puffin file. The price is one more ranged read per marked object a scan opens, in
parallel with the object's own open rather than dependent on it, and kept with the open object. On the
churn bench a commit object stays flat once the vectors have grown, at 7.5 to 10 KiB per commit where
vectors in line grow it to 15, with the same requests: the leaf page an object's marks rewrite carries
a 37-byte reference for each, where a vector in line takes up to a kilobyte.

## 5. Stores that cannot delete

A store under a retention lock accepts a new object, and refuses, until the object's retention date,
any overwrite and any delete that would destroy its bytes:

- S3 Object Lock: governance mode, which a privileged caller may bypass, compliance mode, which nobody
  may, and legal hold.
- Azure immutable blob storage: time-based retention and legal hold.
- GCS: a bucket's retention policy, and its lock.

On S3 the lock requires versioning. A delete without a version id then succeeds by adding a delete
marker: the key leaves every listing, and the bytes stay until their date passes and a lifecycle rule
expires the old version.

Much holds as it is. The dataset never overwrites anything: every object it writes is created by
put-if-absent under a fresh key, and read as it was created. The commit protocol, the rebase, every
read, verification and time travel within the retention window are unchanged, and are what such a
store is for. A lock is just the store keeping its promise for longer.

What changes:

1. Vacuum frees nothing before the date. On a versioned bucket its deletes become delete markers. The
   keys leave the listing, which is all vacuum needs, but the bytes are billed until the lock expires.
   On a store that refuses the delete, vacuum must know the date, so `HeadAsync` reports the
   retention date and the legal hold, and vacuum only deletes what is past both its own window and the
   lock, reporting the rest as locked until a date.
2. Every byte written is kept for the lock's term, so write amplification becomes storage
   amplification multiplied by a term of years. A copy-on-write of 4 MiB to delete ten rows (3.3 MiB
   per commit on the churn bench) is 32 GiB a day at ten thousand commits, and a seven-year lock keeps
   82 TiB of it. The same changes made by marks write 23 to 101 KiB per commit, mostly leaf pages,
   which is a few hundred megabytes to a gigabyte a day.
3. A rewrite frees nothing and only adds. A compaction's inputs stay as long as its outputs, so a
   merge bought for the read bounds is paid twice over the lock's term, and a purge frees no byte and
   only makes reads cheaper.
4. Commits are data too. Each commit object stays for the term. Ten thousand commits a day of leaf
   pages is the gigabyte above, so the group commit a writer can already make, one commit of many
   appends, pays off in bytes.
5. A put may have to carry a checksum, and must still be conditional. S3 refuses a put into a bucket
   under a lock without a Content-MD5 or a checksum header, which a streamed put of known length sends
   as a trailing checksum. The store library also has to confirm that its put-if-absent still holds
   on the versioned bucket a lock requires. Both are that library's work rather than this one's (see
   [the store abstraction](13-dataset.md#11-the-store-abstraction)), but they belong in the store's
   contract tests.

One option switches the whole profile for a locked store:

- deletes always by marks, with no rewrite below a size, and a vector cap raised to the page's
  bound, since a rewrite would add bytes and free none
- purges off
- compaction held to the read bounds only: level 0's ceiling, and key-disjoint levels at a larger
  fan-out, or tiers without a sort key, since each merge is paid for the whole term
- vacuum aware of the retention date

`ObjectHead` carries `RetainUntil` and `LegalHold`, which a store under a lock reports, and vacuum
only deletes what is past both its window and the lock. The rest is `Locked`, with `NextUnlock` the
date the first of it may go. `DatasetOptions.LockedStore`, fixed at creation and carried by every
header, is the profile. Every handle on the dataset then marks whatever an object's size or the share
of its rows, with vectors up to the page's bound, plans purge nothing, the levels merge at a fan-out
of 100 unless the dataset states one, and vacuum asks for the head of each object old enough to go
when the store's listing does not say its lock, as S3's does not. `MemoryObjectStore.RetainFor` and `Hold` simulate a
locked store, refusing a whole batch of deletes when one key in it is locked, as such a store does.
The checksum a locked bucket asks of every put, and the conditional put on a versioned bucket, remain
the store library's to prove in its contract tests.

The right to erasure deserves a word. A mark removes a row from every read at once, but its bytes
stay in the object, and in every object a rewrite replaced, until the lock expires: a store in
compliance mode refuses to destroy them before then, by design. Physical erasure under such a lock is
impossible for any layout, and so is not part of this design. The known answer is crypto-shredding,
an encryption key per data subject destroyed in place of the rows, which belongs to the store library
or to the application.

## 6. What the library implements

1. Planning from the top of the tree ([planning](#3-planning-in-the-depth-of-the-tree)): a tally in
   every page's summary, one descent to the largest object or to the one past a level's pointer, one
   per level to where a tiered run ends, and walks that skip whatever the bounds and tallies rule out.
2. Purge jobs ([folding marks](#4-folding-marks-where-no-merge-goes)): a `Marks` trigger after the
   levels' bounds and before the fragments, at half a delete's limits. The churn bench measures a
   commit's bytes with and without it: the purges move a fifth of them into compaction and leave the
   total the same.
3. The background driver ([three drivers](#2-three-drivers-for-one-job)): `RunCompactionAsync`, with
   a byte budget and one job at a time, and loops that know one another spread by the rank of
   independent jobs.
4. Inline level 0 compaction ([three drivers](#2-three-drivers-for-one-job)):
   `DatasetOptions.InlineCompactionBytes`, off by default, bounded by its byte budget.
5. The locked-store profile ([stores that cannot delete](#5-stores-that-cannot-delete)), and the
   retention date on the store interface: `DatasetOptions.LockedStore`, and `ObjectHead.RetainUntil`
   and `LegalHold`.
6. Marked pages left out of the header, and vectors out of line ([keeping marked pages
   small](#keeping-marked-pages-small)): over a handle that keeps its pages across versions, a header
   leaves out a marked leaf its commit did not write, and a vector past 256 bytes lies in the commit
   object that wrote it.
7. Tiers and consolidation ([tiers and consolidation](#tiers-and-consolidation)): a partition's size
   classes merged `k` at a time, the consolidation of a calm partition in key ranges side by side, the
   late rows held to a share, the census of the variants' paths by partition, and the report of each
   partition.
8. Rollups ([rollups](#rollups)): `RollUpAsync`, called by the background loop once no job is due,
   and a planner that takes whole rollups, or their buckets, where their objects' counts would answer.

Each one is measured the way the churn bench measures the dataset, from the first commit to the
ten-thousandth (see [how the dataset is tested](13-dataset.md#15-how-it-is-tested)), and keeps every
cost flat.
