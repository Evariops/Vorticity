# Dataset: a log-structured tree of Vortex files

`Vorticity.Dataset`, experimental under `VX0001`, keeps a versioned table over an object store: rows
appended over time into plain Vortex files, compacted in the background, indexed progressively, and
read as one table at any version. [datasets.md](../guide/datasets.md) and
[dataset-maintenance.md](../guide/dataset-maintenance.md) show it in use.

The requirement is that no read-path cost grows with any N: not the bytes of data, not the number of
data objects, commits, appends since the last compaction, blocks of an object or index fragments.
Every bound is a constant of the design (a fan-out, a page size, a level count) times a logarithm,
plus the size of the answer. The write path pays instead, once and amortized, in compaction, and the
price is stated (see [the price](#54-the-price)).

Some things do not bend. Every data object is a plain Vortex file that a strict Rust 0.95.0 reader opens, with this library's structures invisible to it. The core takes no third-party dependency. An index is a hint unless it is proven complete (see [indexing after the fact](10-indexes.md#7-building-appending-and-indexing-after-the-fact)). No interleaving of readers, writers, indexers, compactions and vacuums produces a wrong answer. And the dataset depends on no service: it talks to a store interface ([the store abstraction](#11-the-store-abstraction)), which `Vorticity.ObjectStorage` implements for S3, Azure and Cloud Storage without the dataset package referencing it, and which any other library can implement.

## 1. Where the N's hide, and the bound that replaces each

| N | the bound | mechanism |
|---|---|---|
| bytes of data | nothing on the read path | identity from bytes the open already reads. The content hash is the writer's, checked only offline ([identity](#7-identity-and-integrity)) |
| data objects | O(log N) pages read; a key lookup touches the objects of the partitions it reaches, one of a consolidated partition and its few late ones | a copy-on-write tree of objects led by the partition, with summaries per node ([the tree](#4-the-tree)), size classes and consolidation within a partition, or levels for a sort key without one ([levels](#5-levels-and-compaction)) |
| commits | one `List` finds the latest, and a commit writes O(depth) pages in one object | newest-first keys ([the latest version](#83-the-latest-version-in-one-request)), path copying into one commit object ([commits](#43-commits-are-paths-written-as-one-object)) |
| bytes a commit writes | the pages of its path, one per level and 64 to 256 KiB each, plus what its header inlines: bounded by the tree's depth, never by its objects, and held by a ratchet | path copying, and the header's inlining ([the price](#54-the-price)) |
| appends since compaction | at most four runs per index entry per object; at most `k − 1` objects a size class in a partition, or 8 objects in level 0 under levels | one rule inside a file and across files ([the invariant](#52-the-invariant), [runs](#61-one-run-per-entry-per-object)) |
| blocks of an object | `1 + 16 · log₁₆ blocks` filter reads, output-sensitive | the filter tree ([the directory and the runs](10-indexes.md#3-the-directory-and-the-runs)) |
| entries of a run | two fence pages up to 10¹² entries | fence pages ([the directory and the runs](10-indexes.md#3-the-directory-and-the-runs)) |
| fragments | one ranged read each, inside the commit object that wrote it | [fragments](#64-fragments-in-commit-objects-transient) |
| distinct keys, on a Bloom filter | the structure is chosen by cardinality | [which structure](#65-which-structure-for-which-column) |
| rows deleted since compaction | a binary search over at most 1 KiB of runs per batch or step, and at most an eighth of an object's rows stepped over | a deletion vector per leaf entry, folded by compaction ([deleting rows](#12-deleting-and-updating-rows)) |

## 2. Principles

1. Objects are immutable, with one commit object per version. Nothing committed is rewritten, and a
   reader holding a version's header holds a snapshot.
2. Metadata is a tree, not a list. The set of data objects is a copy-on-write tree whose nodes carry
   summaries. Reading descends and committing copies a path, and neither is O(objects).
3. Fan-in is bounded everywhere: four runs per index entry per object, `k − 1` objects a size class in
   a partition and one object a consolidated partition for a lookup by key, or, under levels, 8
   objects in level 0 and one object per level. Compaction holds the bounds, and a plan reports when
   it lags.
4. Cost is output-sensitive or logarithmic, never proportional to the dataset. A predicate that
   matches everything reads everything, which is the answer's own size.
5. The write path pays: merges when a file completes, filter trees, fences and compaction, each
   stated as a write amplification.
6. Identity comes from bytes already read, and integrity from checksums of what is read. Pages are
   referenced by their XXH3-128, commit headers and index regions carry an XXH3-64, and nothing on
   the read path hashes data.
7. Derived data folds back into the data. A compaction that rewrites an object embeds its indexes, so
   external fragments are a transient layer between "written without an index" and "next rewritten".
8. A commit writes in proportion to its change. Its metadata is a cost of the write path like its rewrites of rows, bounded and held by a test, so that a dataset that takes a small append every few seconds does not keep more metadata than data.

## 3. Objects and keys

A dataset is a store prefix holding two kinds of immutable object:

| object | key | content |
|---|---|---|
| data object | `data/<uid>.vortex` | a plain Vortex file, its indexes embedded, its identity in its postscript ([identity](#7-identity-and-integrity)) |
| commit object | `commit/<inverted version>.vxc` | everything else one commit produced: a header, the tree pages it wrote, the index fragments it wrote, a table of both, and a trailer |

The commit object opens by its head, where a Vortex file opens by its tail: magic `VXCOMMIT`, a format
version, the header's length, the header (Protobuf), then pages and fragments in the order they were
added, the table, and a 32-byte trailer. The trailer holds the table's offset and length, the
object's own length, an XXH3-64 over the header and the table, and magic `VXCT`. Recording the length
turns any truncation into a stated error rather than a shorter object. The format version is 5, the
only one this library writes and reads: formats 1 to 4 were the dataset before its layout was rebuilt
around partitions, sort keys and objects addressable to the granule, and a commit of any of them, or
of a later format, is refused with a message that says which, never read in part.

The header holds the version, its parent, the schema and the names its columns gave up (see [schema
evolution](#13-schema-evolution)), the layout (its partition, sort key, indexed prefix, organization
and policy), the declared identifiers and shredded paths, the indexes every writer builds into the
objects it writes (see [fragments](#64-fragments-in-commit-objects-transient)), the tree's chunking
parameters and seed, the compaction and retention settings, the last version that changed rows, the
offset up to which each source's entries are counted, and, per level, where its last round-robin
compaction stopped, its top page, and the pages of it this commit wrote, inlined top first as long as the header stays within 192 KiB.

The last version that changed rows is set by a commit of rows or of the schema one of whose
operations applied, to its own version, and copied from the parent by every other commit, a
compaction, an index fragment, a repack or a rekey, so that a result worked out at a version is known
to hold from the header alone. A writer that predates the field writes a header without it, and such a
header reads as its own version: the field needs no new format, since its absence only makes a
reader recompute what it might have kept. One ranged read of the first 256 KiB opens a commit. The pages region
follows the header, so a page the commit wrote itself that ends inside those 256 KiB is not inlined,
since the read that opens the commit brings it back once, where inlined it would be written twice.
A page an earlier version wrote is never inlined: carried by every header, it would cost each commit its bytes for the reader that opens the version cold and whose question passes through it. On a dataset of 40 consolidated partitions, the pages so carried were the first leaves in the tree's order, those of the oldest partition, which almost no question asks for, and they took 93 KB of a 212 KB append. For every page it names without carrying it (a level's top an earlier version wrote, or a child of a page it carries), the header records where that page's version keeps its pages, as far as the writer knows, so a reader fetches such a page in one request rather than two, and a handle keeps it across versions.

A page reference is a fixed 36 bytes: the version that wrote the page, its offset relative to that
object's pages region, its length, and its XXH3-128. A commit references every page it did not change
where it already lies, in an older commit object, and checks the hash on read. Fixed-width, relative
references are what let a header name offsets that depend on its own length, and what make two
identical trees identical page for page. There is no separate page object, no orphan page after a
crash, and one conditional creation per commit.

A reference names its page in every version that shares it, so a handle keeps what it has from one
version to the next: the pages it read from the store, with no budget of their own, given back least
recently used first above `DatasetOptions.PageFloorBytes` (4 MiB by default) when the process's work
needs the room or no walk read them of late; what the reads that opened its last sixteen versions
brought back of their pages regions; and where each version's pages start. A refresh or a commit only
asks the store again for the pages that changed. Pages are kept page by page only when read from the
store, and kept by version when a read brought them back with their commit, since most of what a
version wrote the next one rewrites, and the pages kept would fill up with those.

The handle's other caches follow the same rule: the objects it keeps open (above `DatasetOptions.OpenObjectFloorBytes`, 8 MiB by default), the synopses it parsed, its partitions' indexes and the entries found in them, its filters' pages, its index entries and its sealed store's trailers each keep what questions read, with a small floor of their own. None has a ceiling: what a handle keeps grows with what its questions read, not with the number of handles, and the process takes back what they hold above their floors, the open objects before the pages and the pages before what is parsed, when its work needs the room, or once nothing read it for a turn of a slow timer. With a synopsis cache on the session ([the synopsis cache](19-object-storage.md#105-the-synopsis-cache-on-the-local-disk)), a page read from the store is also kept on the local disk under its XXH3-128, which names those bytes in every version and dataset: a handle opened later, after a restart or in another process, whose memory starts empty, reads the tree from the disk and checks each page against its hash. A walk of a tree of 20 000 objects that asked the store for 20 pages asks for none after a restart.

A sealed dataset's pages are plaintext of its commit objects, so the disk keeps them as the store holds them: under the same hash, the header of the commit object that holds a page, which names its data key wrapped, and the frames that hold the page, after the places they lie at. A handle opened later opens each as it opens a commit object read from the store: the header checked against the dataset and the page's version, the key unwrapped by the session, every frame authenticated, then the page checked against its hash. What fails is dropped and read from the store. A page of 64 to 256 KiB costs the disk its frames of 64 KiB, about one frame more than the page. The disk only opens them once the handle knows the dataset from the store: the commit object it read to open names the dataset, never a page the disk holds.

`<inverted version>` is `10²⁰ − 1 − version` in twenty digits, so the newest commit sorts first and
the first key of a listing of `commit/` is the latest version (see [the latest
version](#83-the-latest-version-in-one-request)). There is no mutable object anywhere.

An existing Vortex file becomes a leaf by import, without a copy: the store only grows by the commit
object. A process that lists `data/` and reads every file sees uncommitted and superseded objects, as
in every table format. The latest commit object is the only definition of the content.

## 4. The tree

### 4.1 A prolly tree per level

Each level ([levels](#5-levels-and-compaction)) is a copy-on-write search tree over data objects,
ordered by their tree keys: the partition, then the sort key's components over each object's first
row, or the first row position without a key ([what a node carries](#42-what-a-node-carries)). It
is a prolly tree, the probabilistic B-tree of Noms and Dolt. Once a commit is a sorted batch of
changes per level, a prolly tree and a B+tree with path copying are the same algorithm (load the
touched leaves, merge the changes, emit them again, rebuild the nodes above up to the top), and only
the rule that places page boundaries differs. The prolly rule alone gives history independence,
deduplication across writers and the strongest test oracle available ([how it is
tested](#15-how-it-is-tested)).

A boundary is decided per entry from the XXH3-64 of the entry's key alone, seeded with sixteen random
bytes the dataset draws once, so values never move a boundary and an indexer that updates an object's
descriptor rewrites exactly `depth` pages. It is normalized by size: no boundary before 64 KiB of
entries, then a probability proportional to the room left, `k · entryBytes / (max − bytes)` with
`k = 2`, which puts the mean page at 128 KiB by construction, and a forced boundary at 256 KiB, the
page cap. After an edit, chunking continues until a new boundary meets an old one, so the tree is a
pure function of the key set and the parameters: the same objects committed in any order give
byte-identical pages and one root hash. The rule sits behind an interface whose other
implementation, a B+tree's fill factor, is measured on the same bench.

An entry weighs what the columns of its object make it. For objects of 22 columns, measured on metric records, a leaf entry takes about 0.9 KB for a small object, whose file holds its table of contents, and 3.3 KB for a larger one, and an internal entry about 0.8 KB, so a leaf holds 40 to 145 objects and an internal page about 160 children. A table of fewer columns has lighter entries and a wider tree. The header inlines the pages its commit wrote, the path from the leaves it changed to the level's top, so a cold lookup reads one dependent page per level that its path shares with no page of that commit: 0 or 1 while the objects of a level fit one leaf, 1 or 2 up to about 6 500 of them, and 2 or 3 up to about a million, the lower count when the commit changed the level. A handle keeps the pages it read across versions, so it reads each of them once (see [objects and keys](#3-objects-and-keys)).

### 4.2 What a node carries

A leaf entry describes one data object:

- its key: the row encoding of the layout's partition and of its key's components over the object's
  first row, each ascending with nulls last, which every object's rows are sorted by; without a key,
  the partition and the object's first row position; then the object's uid, which makes the key a
  function of the object rather than of the tree it was committed into (see
  [rebase](#82-rebase-by-re-applying-operations)). The partition leads, so a level's tree holds each
  partition's objects together, and a walk filtered on the partition's column passes the others'
  subtrees over by their summaries
- its size, row count and identity: the uid in its postscript, the store's token when the store
  provides one, and the XXH3-128 the writer computed ([identity](#7-identity-and-integrity))
- summaries: per summarized column, its minimum, maximum and null count, taken from the object's own
  file statistics before its put, so they cost the append no request. The first 32 top-level columns
  are summarized by default (`DatasetOptions.SummaryColumns`), and the columns the layout reads always are
- its index descriptor: indexes embedded in the object, or per entry the fragments that cover it (see
  [fragments](#64-fragments-in-commit-objects-transient))
- its deletion vector, when a delete marked rows in it: their positions as sorted runs, placed after
  everything else the entry holds, so an entry without one keeps exactly the bytes it always had. Its
  row count is then the live rows, and its summaries become bounds only ([deleting
  rows](#12-deleting-and-updating-rows)). A vector takes at most 1 KiB, which reduces the fan-out of
  the page holding it until the object is next rewritten: a page of entries all at the cap holds
  about a hundred
- under a key, the same encoding of its last row's partition and key (tagged field 4), which bounds
  its keys from above as its tree key bounds them from below
- when its rows arrived, in seconds since the Unix epoch (tagged field 6): the commit's clock for an
  append, the latest of its inputs' for a merge, never a column's
- what a reader holds of the object open, besides its batches, and what its rows weigh decoded (tagged fields 7 and 8), both counted by its writer: what a merge counts the object at as an input, before it opens it ([the memory of a job](15-compaction.md#the-memory-of-a-job)). An entry written before the fields existed says neither, and a library that does not know them carries them as it read them
- the length of its footer, when it passes the 64 KiB an open reads first: the bytes from the
  object's statistics to its end, which the writer knows when it completes the object. An open then
  asks for that many and reads the footer in one request, where it would take two, which matters
  for objects of hundreds of megabytes and wide tables. This field and those like it come after the
  summaries, as a zero where a count of deleted rows would stand, which no earlier entry holds there,
  then their length and their tagged bytes, so an entry without them keeps its bytes
- for an object with a table of contents, the table: the object's schema, or the XXH3-128 of its bytes in their place when the object is small and its schema the dataset's, which a reader finds among the schemas of the versions its process read and reads as no table when it met none of that hash, the encodings its blobs
  name, its rows, the regions of its sparse index ([the sparse
  index](10-indexes.md#44-vorticitykeyindexv1-the-first-key-of-each-granule)) and the region of each
  column's chunk directory, or of its page table with the first row of each page,
  each variant column's path directory, each column's sheet ([the column
  sheet](10-indexes.md#48-vorticitycolumnsheetv1-what-a-column-holds)), its columns' counts ([the
  counts](10-indexes.md#49-vorticitycolumncountsv1-a-columns-counts)) and their sketches ([the
  sketches](10-indexes.md#410-vorticitycolumnsketchesv1-the-sketches-of-a-columns-counts)), each column's
  statistics over its granules ([the granule
  statistics](10-indexes.md#411-vorticitygranulestatsv1-a-column-over-the-granules)) and its measures'
  histograms, where each of its values lies, granule by granule ([the
  locates](10-indexes.md#413-vorticitylocatev1-where-each-value-lies-granule-by-granule)), the marks of its
  chunks, the bytes, the chunks and the encoding classes of each of its columns, which a planner weighs
  a path against, the region of the object's index directory, and where in it the entry of each
  locating index lies ([the directory](10-indexes.md#3-the-directory-and-the-runs)). With no open of
  the object, a reader of a span of rows reads its columns' directories, then their chunks; a question
  on a value reads the sheets of its columns in one request, or where their values lie when the object
  keeps it for each, and passes the object over when they prove the value absent, or reads only the
  granules the values lie in; a question on one column reads that column's counts in one request
  instead of its rows; and a lookup by a value reads its index entries with its columns' page tables,
  then its postings, the pages of its rows and its chunks. It is a tagged field
  like the footer's length, about 2.2 KB for an hour of the design's requests, and 19.7 KB for a
  day, where it took 318 KB while it held every table's chunks
- for an object of 64 KiB at most, a lean table in place of that one: the hash of its schema, its rows, and whether its own table names counts. The object's file holds the whole table itself, under the postscript metadata key `vorticity.contents`, and the read that opens such an object brings it whole, its table with it. A question reads the object through its open. What needs the table before the rows, a rollup of the object's counts, the verification of a layout or the advice of one, opens the object and gives its entry the table. A read of the regions that table names then goes through the object's open, and asks the store for nothing while the object stays open

An internal entry holds a page reference to a child, the sum of its rows, the union of its children's
summaries, and the tally of the objects under it: their bytes, the largest of them, the rows marked
deleted in them, the most index fragments any one of them carries, the most any one of them has
marked, both as a share of its rows and as the bytes of its vector, when the latest of their rows
arrived, and how many of them each size class holds (twelve at most, as the layout's top and fan-out
size them), which a compaction plans by (see [what a compaction does](#53-what-a-compaction-does)). The union behaves like an intersection, which
is the one thing about it a reader must get right. A column only travels up when every child carries
it, and a bound only when every child has one, since keeping a bound because another child was silent
would prune a subtree that holds the answer. One inexact child makes the union inexact.

The walk skips a subtree whose union refutes the predicate without reading it. An object whose own
summaries refute it is not opened, and an object outside a row range is neither read nor counted,
thanks to the row sums at every level. The question is asked by the core's own pruner, the same one
a file's statistics use, so there is one implementation of [statistic
precision](08-semantics.md#1-statistic-precision-what-inexact-licenses) and two callers. Measured: a
filter inside one of eight objects opens one object with the summaries, and eight without, for the
same rows.

### 4.3 Commits are paths, written as one object

A commit is a sorted batch of changes per level: entries added, removed or updated. Adding an object
chunks its leaf again along with the pages above it, O(depth) pages, laid out inside the commit object
with the header and the fragments. Every page the commit did not change is referenced where it lies,
and a page whose new content equals one the writer has already read is referenced rather than
rewritten, which the prolly rule makes common after a rebase. One conditional creation commits it
([the commit protocol](#8-the-commit-protocol)), its cost does not depend on the number of objects,
and a crash leaves nothing to clean up except data objects.

### 4.4 The index of a consolidated partition

A consolidation of a dataset that declares identifiers writes, beside the partition's objects, one
index object for the partition (`vorticity.partition.index.v1`), and the objects it writes keep no
postings of their own: each one's hashed postings hand their hashes to the index as its rows are
written. A lookup of a value over a window of days then reads a page of the index a day, where it read
the postings of each object, some 160 for a consolidated day of objects of 1 GiB. An object the index covers is
read by the blocks its postings name, its chunk directories then its chunks, with no open of it; one
that holds none of the values sought is passed over unread. An object outside the coverage, or one
with rows marked, is looked up by its own postings, or read.

The object holds each identifier's postings in pages of about 64 KiB: hashes ascending, each the
XXH3-64 of a value's bytes as hashed postings key it, cut to the bits that number the entry's postings
and ten more, so that a value the index lacks meets a hash of it about once in a thousand lookups.
Each posting is the gap to the hash before, 0 for another place of the same hash, and its place: the
units of every object in rank order, each object's followed by one that says the value lies in most of
its granules. A page packs its gaps, then its places, at the bits the largest of each needs, about 14 and
12 to 16: a unique identifier takes 2.25 bytes a row on a day of 600 000 rows, where hashes whole and
varints took 9.9. A directory follows: the objects the index was written for, by uid, rows and rows a
block, a rank being a place among them; for each identifier, the bits it keeps of each hash, its
postings, the ranks it covers and its pages, each by its first hash, length and XXH3-64. A tail of 24 bytes ends it:
the directory's offset, length and XXH3-64, and the magic `VXPI`. A sealed dataset seals it as it
seals a data object.

The header's field 28 names a tree of these indexes, by partition: the partition's value row-encoded as
it leads its objects' tree keys, behind a byte of its own, so that a dataset without a partition keys
its one index all the same. An entry names the index object, its uid and bytes, the version that wrote
it, and the uids of the objects it answers for. The consolidation puts its index in the commit of its
replacement, over the index it merged it from, or not at all: a partition that holds another index by
then abandons the replacement, whose objects keep no postings. The new index carries the postings the
one before holds of the objects the job leaves, read from its pages at their new ranks, then those of
its own objects, its hashes cut to no more bits than the index before kept. A replacement that takes a covered object away, a purge, takes its uid out of the
entry in the same commit; the objects written in its place keep their own postings, as every object
written since the consolidation does. A vacuum keeps the index objects the versions it keeps name.

## 5. Levels and compaction

### 5.1 Why levels are part of the read bound

Without a merge policy, the objects a lookup touches are the appends themselves. The bound of the
[principles](#2-principles) only holds if compaction maintains an invariant, so the invariant is
specified, and a plan (`PlanCompactionAsync`) reports every violation of it as a lag without opening
a data object. A lag is reported, never refused: compaction is the caller's background job, and a
library never stalls a writer.

### 5.2 The invariant

Every object holds the rows of one partition, sorted by the sort key, appended objects included
([the layout](23-query-architecture.md#4-laying-out-the-rows)). How the objects of a partition are
organized is the layout's organization, fixed when the dataset is created:

- **Tiers**, the default with a partition or without a sort key. Level 0 holds a partition's objects
  until it is consolidated, by size classes: when it holds `k` objects of one class (`MergeFanout`, 8),
  a job merges them into one object, of the class above once its rows outweigh a file's fixed cost, up to the layout's object size
  (`ObjectBytes`, 1 GiB), so a partition holds at most `k − 1` objects a class. A partition that
  received no row for `CalmAfter` (an hour) is consolidated: its objects are rewritten, in key ranges
  side by side, into objects disjoint by key, each up to the object size, at level 1. Objects already
  disjoint, as keys in order leave them, move there whole when level 1 holds nothing in their span, a run
  of them under the object size over `k` merged first, so that the partition still ends in objects of
  about the object size. A lookup by key in a consolidated partition touches one object. Rows
  that come late for a consolidated partition wait as small objects of its size classes, and are merged
  into the consolidated objects they overlap once they weigh an eighth of them (`LateShare`), which
  bounds a late row at about nine writes. Without a sort key, a consolidation concatenates.
- **Levels**, the default for a sort key without a partition, whose one partition never becomes calm.
  Level 0 holds appended objects as they came, at most 8 of them. Levels 1 to L hold objects with
  disjoint key ranges within a level, so a lookup by key touches at most one object per level, 8 + L in
  all: leveled compaction as RocksDB does it, with Vortex files as the sorted tables. Level `i` holds
  `128 KiB × F^i`, with `F` = 10, and an object written into it targets `128 KiB × F^(i−1)`, capped at
  the layout's object size. The capacities keep growing past the cap, so a level holds `F` times the
  one below whatever the size of its objects, and a dataset of `N` bytes spans about
  `log_F(N / 128 KiB)` levels. A level holding a single object is never over its size.
- A key's nulls sort after every value, in each component, in every object and every merge, so the
  order a level is disjoint on gives them a place, and a read in key order gives them last.
- Inside every object, an index entry has at most four runs, the same rule as for a single file
  appended in place (see [the directory and the runs](10-indexes.md#3-the-directory-and-the-runs)).

`CompactionOptions` carries, for levels, the fan-out, the level 0 ceiling, the level 1 target and a cap
on the number of levels. Under a level cap, the top level has no size bound and only grows, since
merging it into itself would rewrite key-disjoint objects into the same objects. A plan reports what
each partition's merges owe (`CompactionPlan.Partitions`), and whether one never becomes calm.

### 5.3 What a compaction does

A compaction reads `k` objects and writes one or more at its destination's target: a k-way merge of
the inputs on the sort key when there is one, and a concatenation otherwise. The
writer builds the outputs' embedded indexes once, dropping the inputs' fragments, so compaction is
also the index compaction of everything it touches.

Every object's rows lie in the tree's order, the partition and then the key's components, each
ascending with nulls last: an append sorts each partition's rows in memory before it writes them, and
a merge's outputs are sorted by construction. A compaction reads each input in its own order, and no
object needs an index to be read or walked in the key's order. A read in the order of columns that
lead the key takes each object's rows as they lie, downward in reverse, the rows whose first column is
null last; across objects, a merge of them. A key cursor walks a single column's values with the
column's zone map as their index, and a tuple's encoding with the object's sparse index as its own
([the sparse index](10-indexes.md#44-vorticitykeyindexv1-the-first-key-of-each-granule)), bisecting the
granules and then the rows of one. No object keeps a sorted run on the key, which on a narrow table
was as large as the column it ordered.

Every object keeps the sparse index of the key's indexed prefix, the first key of each granule, which
a filter on the key's leading components bisects to read the granules it reaches alone, an appended
object as much as a merged one.

Under levels, level 0 empties into the first level whose capacity can hold it, not always into level 1. A few
small commits of a few kilobytes merge into level 1, rewriting a level a few times their size rather
than the levels that hold the dataset. A load of gigabytes skips the levels it would only overflow,
and is written once rather than once per level on its way up. Nothing orders the levels among
themselves except their sizes: a row in any level is a row of the dataset, and each level above 0
only has to stay key-disjoint.

A job that pushes one object up from a level above 0, where nothing in the level above overlaps it,
moves its entry from one tree to the other and rewrites nothing, when the object holds no marks, no
fragments and the current schema, and fits what the level above targets
([what compaction buys](15-compaction.md#1-what-compaction-buys-and-what-it-costs)).
A tiered job of a dataset without a key moves the objects of its run that are at least half what the
level above targets, which a concatenation would only cut or write again, and concatenates the others
([the tiered plan](15-compaction.md#the-pointer-and-the-tiered-plan)).
`CompactionResult.ObjectsMoved` counts such objects, and their bytes are in neither `BytesIn` nor
`BytesOut`.

The merge emits windows, not rows. At each step the input holding the smallest key emits every row at
or below the smallest key the others hold, which is a contiguous window of its current batch, so the
cost is `k` comparisons per window. Rows are compared by their row encoding, the order the tree, the
runs and the seeks already use. An output is sealed at the first key change past its target, never
inside a key, since two outputs sharing a boundary value would overlap, and the destination inputs
are chosen against the union of the source range. The commit looks for them again in that range, and
abandons the job when it finds one the plan did not take ([rebase](#82-rebase-by-re-applying-operations)). A composite key merges on its tuple,
its nulls last in each component. The rows written are checked against the inputs' count, because a
rewrite that loses rows is the one failure it must not have.

The triggers, in order, are, under tiers, a size class of a partition holding `k` objects and a calm
partition's consolidation, under levels, level 0 above its ceiling and a level above its size; then an
object whose marks are due ([deleting rows](#12-deleting-and-updating-rows)), the erasure of deleted
rows within a declared delay, and an entry with more than four fragments, which is a compaction of index
bytes only (see [fragments](#64-fragments-in-commit-objects-transient)).

A plan descends the trees rather than reading them. A level's bytes are the sum of the tallies its top
page carries, and the header carries that page, or the handle keeps it when it is a leaf with marks.
The object a job pushes down from a level over its size sits at the end of one descent: the largest,
the default for a leveled dataset, found by following the largest tally at each page, or, under a
round robin (`CompactionOptions.Pick`), the first one past the key where the level's previous job
stopped, which the header records with the level, found by following the keys. The objects of the
level below that the job's key range meets, the objects with too many fragments and the one whose
marks are most due are found by walks that skip every subtree whose summary or tally rules it out. A
cold plan over 125 000 objects asks the store for two pages, where reading every leaf would ask for
124.

Under tiers, a plan finds each partition's size classes in the tallies of its subtree, which count the
objects of each class, so it reads the pages of the partitions that hold a full class, and the
consolidation of a calm partition reads its objects' sparse indexes to cut its key ranges. When many
processes append, one coordinator batching their rows into one commit solves the contention. Without
it, the [commit protocol](#8-the-commit-protocol) stays correct, only slower.

### 5.4 The price

Under tiers, a row is rewritten once a size class it crosses, about `log_k` of a partition's objects,
and once more by its partition's consolidation: two to three times on appends of a mebibyte or more,
about 3.7 times on the layout sample's appends of 4 000 rows ([the layout
guide](../guide/dataset-layout.md)), 2.89 times on the lifecycle bench, late rows included
(`vortex-queries --micro lifecycle`). Under levels with `F` = 10, each row is rewritten about `F/2`
times per level it crosses, about 20 to 25× the appended bytes over four levels: the price of the
one-object-per-level bound, which every LSM store pays. Keys that arrive in order are the exception
there: nothing overlaps, so past level 0 every crossing moves an object up rather than rewriting it
([what compaction buys](15-compaction.md#1-what-compaction-buys-and-what-it-costs)), and a row is
rewritten once by the merge that takes it out of level 0, then once a size class as the merges of
neighbours grow its objects: 2.78 times on the lifecycle bench (`--partition off --late off`).

A commit's metadata has a price of its own, in bytes rather than in rewrites. A commit rewrites the pages of its path whatever it changed, a page of 64 to 256 KiB per level, and its header inlines none but those it wrote. On real rows of 22 columns, an append writes about 8 KB of commit object to a dataset whose writer merges level 0 in its own commits, with or without consolidated partitions above it, since an append leaves the levels above level 0 alone: one leaf of some ten entries of 0.75 KB. It writes 70 to 85 KB once 296 objects were left in level 0, and some 200 KB once 3,300 were, a page of the tree at its target size whatever its entries weigh. `CommitBytesBudgetTests` holds five commits under ceilings, with synthetic entries and fixed keys, and a change that writes less lowers them.

A small object keeps each fact about it once, where a question needs it first. An object of 8,192 rows at most, one zone, keeps no zone map: its bounds are in its statistics, which its entry's summaries repeat, so that a question rules it out unopened. An append's object of one granule keeps no geometry of its chunks, which only a read of a part of an object uses. And an object of 64 KiB at most, which the read opening it brings whole, holds its table of contents itself: its entry keeps the hash of its schema, which its dataset holds, and its rows. An object of one row and 22 columns weighs 11.4 KB where it weighed 22.3, and its entry 0.75 KB where it weighed 3.1, in every leaf a commit rewrites: a flush of one row writes 19.2 KB, object and commit, where it wrote 46.9. No question sends a request more for it, and a question that reads small objects reads 44 to 47 % fewer bytes.

Who pays it, and when, is the caller's decision. Compaction runs when `CompactAsync` is called, in a
loop any host runs (`RunCompactionAsync`, which plans, runs the job that is due at the rate it is
given, and sleeps when nothing is due), for level 0 under a byte budget in the writer's own commit
(`DatasetOptions.InlineCompactionBytes`), and a partition's consolidation on demand as well
(`ConsolidateAsync`). [15-compaction.md](15-compaction.md) weighs those
drivers (inline in a commit, on demand, in the background), planning from the top of the tree, and
what a store that cannot delete does to the price.

## 6. Indexes at scale

### 6.1 One run per entry per object

An index entry has one run per object, merged when the object completes, and an append in place keeps
it at no more than four runs by merging past that (see [the directory and the
runs](10-indexes.md#3-the-directory-and-the-runs)). A lookup on a key uncorrelated with row order
therefore reads at most four fence pages per object, never one per chunk.

### 6.2 The filter tree and the fences

Bloom filters form a tree with a fan-out of 16, and long runs page their segment tables into fences
(see [the directory and the runs](10-indexes.md#3-the-directory-and-the-runs)). A point probe reads at
most `1 + 16 · log₁₆ blocks` filters, and a lookup reads two fence pages before its payload, whatever
the object's size.

### 6.3 Checksums

Every page, fragment and index region carries its checksum ([identity](#7-identity-and-integrity)),
and a region that fails claims nothing. A reader still answers exactly without it, and `VerifyAsync`
names it.

### 6.4 Fragments, in commit objects, transient

A fragment is one entry's runs over a block range of one object, in the container the core builds for
a file it cannot append to (see [indexing after the
fact](10-indexes.md#7-building-appending-and-indexing-after-the-fact)), with its own encoding table
and dtypes so that it decodes without the object's footer. An indexer works by object and block
range, and each batch is one commit whose commit object carries the fragment's bytes. The leaf entry
references it by `(version, offset, length, XXH3-64)`, one ranged read. Coverage may be partial: a
pruner uses the covered blocks, and a key source waits for complete coverage, which the entry states,
so an object can be indexed progressively without ever answering wrong.

A fragment is identified by its content. Two indexers of the same range write one fragment, and
dropping a fragment removes the fragment with those bytes wherever it lies. Past four fragments, an
entry's fragments are bundled (the containers copied as they are, one after another, behind a table)
rather than merged, since a Bloom tree's upper filters cannot be rebuilt from its leaves and a run's
payloads hold offsets into their own container. A data compaction that rewrites the object embeds the
index and drops every fragment, so at steady state the external layer only holds the indexes of
objects nobody has rewritten yet.

That last rule holds only if the compaction knows the index, and a compaction is another process,
with its own options, as often as not. So the indexes a dataset is given live in the dataset, not in
a handle. `IndexAsync` first commits them into the header's policy, joined to the policy the version
it lands on already holds, so two indexings of two columns committed at once both keep their column.
Every write and every compaction builds the policy of the version it builds on into the objects it
writes, on top of its own options, and its budget spares those indexes, which were asked for by name. The indexing then gives fragments to the objects that lack an
index, by batches of commits, and walks the objects again until a walk finds none: a compaction that
read a version from before the policy still writes its output without the indexes, and the next walk
finds that output.

| step | the indexing | a compaction in another process, its options without the index |
|---|---|---|
| 1 | commits the policy | |
| 2 | gives objects X and Y their fragments | |
| 3 | | merges X and Y, building on a version with the policy: Z holds the index |
| 3' | | or, having read a version from before the policy, merges them into Z without it |
| 4 | the next walk finds Z, if it lacks the index, and gives it a fragment | |

An object that carries no identity, written by another writer, cannot take a fragment. The
indexing's result counts it, and a compaction that rewrites the object builds the index. A library that predates the policy copies it from header
to header without applying it, which leaves objects without the index for the next walk to find,
never a wrong answer.

### 6.5 Which structure for which column

| distinct keys | structure | point lookup |
|---|---|---|
| few, or dictionary-encoded | zone map and dictionary probe | one values child per chunk the zone map keeps |
| up to about 10⁵ per 16 blocks | Bloom filter tree | `1 + 16 · log₁₆ blocks` filters, output-sensitive |
| many, or a range or an order, in a file | one sorted run per object, with fences | two fence pages and two segments per object touched |
| a value looked up one at a time, an identifier | hashed postings, gathered by the partition's index once consolidated | a page of the partition's index, then the granules of the object that holds it |
| the dataset's sort key | the order of every object's rows, and the first key of each granule | one object of a consolidated partition, or one per level, then its granules: the only structure that bounds the objects |

`Auto` gives up a Bloom filter on a column whose first node exceeds a filter's capacity, where a
sorted run is the right structure in a file (see [the policy](10-indexes.md#6-the-policy)); a
dataset's objects keep no sorted run, their rows being in the key's order.

### 6.6 Order beyond the lookup

The trees are ordered by the partition and the sort key, so the order of that one key is bounded
everywhere within a partition, and across partitions when the key leads with the partition's column:

| need | mechanism | cost |
|---|---|---|
| walk the objects by key | an in-order walk of a level's tree, with the next pages prefetched eight ahead | O(log N + objects touched), about one dependent round trip per window of eight pages |
| rows in key order, `OrderBy` | a merge of each object's rows, which lie in the key's order. A consolidated partition's objects, and a level's above 0, are key-disjoint ([rows in key order](12-index-reads.md#5-rows-in-key-order)) | the objects of level 0 and one a consolidated partition or a level open at once |
| rows by position, `Rows(a, b)` | the row sums of every node | O(log N) plus the objects the range touches |
| count and rank on the sort key | objects whose summaries lie wholly inside the range are counted unopened, and the core's exact cover handles the boundary objects | the boundary objects opened, two a partition or a level |
| an order on another column | no tree helps | one cursor per object the summaries cannot refute |
| the rows of a span, a range of granules | the object's sparse index and chunk directory ([the rows of a span](12-index-reads.md#51-the-rows-of-a-span-without-the-footer)) | a few small requests once per object, then the granules, and never the object's footer |

An object opens when it could hold the next row, and not before. Objects are offered in the order of
a lower bound on their keys (on the sort key, ascending, a leaf key is the object's exact
minimum), and one is only opened once that bound is at or below the smallest key an open input holds.
So a consumer that stops after `k` rows opens no object whose minimum lies past the k-th key, and
`LIMIT 10` opens one object of four. Measured on the same rows: four cursors over four interleaved
level 0 objects, and one over the key-disjoint level a compaction made of them. A float has no such
bound, since a zone's minimum and maximum exclude NaN while the key order places NaNs at the ends, so
float objects open before the first row, and an object whose first row lies below the bound it was
ordered by raises `VortexFormatException` rather than deliver a wrong order. An extension's bounds are
its storage's, which the key order encodes it as, so the objects of a timestamp open as a read reaches
them too: the 200 newest rows of a dataset partitioned by hour read the newest objects and never open
the hours behind them. Ties between objects follow the dataset's order, so a descending read is the exact
reverse of an ascending one.

A key cursor walks both ways. Walking down is the same merge with a max-heap. The objects of a
consolidated partition, or of a level above 0, are key-disjoint, so the minimum of the next one is a
strict upper bound on an object's keys, and the object only opens once the walk passes below it. Level
0's objects, which their last keys bound from above, open as the walk reaches them. A step
against the walk's direction seeks every object again just past the current entry, whose place in the
order is its key and then its row in the dataset: an object before it in the dataset's order lands at
or before the key, one after it strictly before, and its own object steps. That is the change of
direction every merging iterator pays for (see [stepping and
direction](12-index-reads.md#32-stepping-and-direction)), and the walk down is the walk up reversed,
ties included.

A key cursor only reads the trees where it walks. In each level the walk stands between two objects,
a place found by one path down the level's tree and moved one object at a time, with a page read only
when the walk crosses into it. The pages read, and the objects' entries in them, are parsed once per
version and shared by its cursors. An object's first row is counted when the walk first takes one of
its entries, from the rows of every level's objects before its tree key, along one path of each. A
seek on a handle that holds nothing yet therefore reads the depth of each level, whatever the number
of objects: over 20 000 objects in one level it reads one page, where a listing of the objects would
read every leaf, 23 pages.

Any other order costs, at best, one cursor per object the summaries cannot refute. `ORDER BY x LIMIT
k` prunes by the summaries, which is good in practice and output-sensitive, but never bounded. A
second bounded order requires a second copy of the data sorted by that key, a dataset of its own.
A global secondary index is excluded, since every compaction would rewrite it.

## 7. Identity and integrity

- Every postscript this library writes mints a uid: sixteen random bytes in the metadata entry
  `vorticity.identity`, written right after the footer, so the open's tail read covers it and reading
  it costs no request. It identifies a version of the bytes, not a file: an append in place mints a
  new one, and a fragment bound to the old uid is refused. It costs 72 to 96 bytes per file, and
  `VortexWriteOptions.Identity` pins it for a reproducible write.
- The store's token (a version id or an entity tag, or, on a file system, the length and the
  modification time) is recorded when the store provides one and compared as an opaque string. It is
  the only binding for a foreign file without a uid. On a file system it is a heuristic, and the entry
  says so. `VortexOpenOptions.IndexFragmentsNeedIdentity` refuses a fragment bound that way.
- The content hash is the writer's. The writer sees every byte it emits, so an XXH3-128 of the object
  costs nothing at that point and is recorded in the leaf entry. No reader computes it, and only
  verification does, offline.
- Pages are addressed by their XXH3-128, and a commit object carries an XXH3-64 over its header and
  table, which gives integrity, deduplication and idempotent retries in one mechanism. A torn page or
  header makes its version unreadable, with the reason. A corrupt fragment or index region claims
  nothing. A corrupt data segment raises `VortexFormatException`. XXH3 guards against accidents, not
  forgery.

## 8. The commit protocol

### 8.1 A commit is one conditional creation

A writer reads the latest commit `N`, uploads its data objects under fresh uid keys, in parallel, then
creates `commit/<inverted N+1>` (header, pages and fragments in one object) with the store's
put-if-absent, streamed from a pipe whose length is given up front, so the store can choose between
one request and a multipart upload. Put-if-absent linearizes commits with no lease, no lock and no
external service.

Uncontended, a commit is three dependent requests: the listing, the read of `N`'s header, and the
creation. The data objects add nothing to the commit itself. A handle that knows its version was the
latest less than half a retention window ago (see [the latest
version](#83-the-latest-version-in-one-request)) builds on that version directly, so its commit is a
single request, the creation. A refusal tells it another writer went first, and it then reads the
version that won while a head asks whether another followed, both at once, and rebases. Past that
half window it lists first. Either way, it
reads the version it created as it wrote it, with nothing read back. A handle whose commit found
nothing to change reads the version that decision was made on, which is fetched first when the batch
was decided on the version it held, since a no-op names the latest version.

A creation is the one commit that does not rebase. It is two requests, the listing that finds no
version and the creation of the first, and one that finds a version there, or loses the creation to
another, throws rather than taking up the winner's header: two processes that create one dataset
with two schemas get one dataset and one error, never two handles on one schema.

A creation whose answer the store lost, and whose outcome it cannot tell once its retries are spent,
throws an `ObjectStoreException` whose `OutcomeUnknown` is true, passed on as it is: the version may
have landed ([writes whose outcome is unknown](19-object-storage.md#64-timeouts-retries-and-writes-whose-outcome-is-unknown)).
A writer that declares the source ranges its rows come from makes the commit again and has them
counted once ([sources and offsets](#84-sources-and-offsets)), and one that declares none may count
them twice.

### 8.2 Rebase by re-applying operations

If `N+1` already exists, the writer reads it and applies its logical operations again on that
version's trees (add objects, add fragments, drop fragments, replace objects by a compaction's
outputs), and never merges two trees. Each operation carries its own answer to a moved ground:

| concurrent operations | result |
|---|---|
| append, append | both objects land in level 0 |
| append, compaction of level 0 | the compaction took a snapshot, so the new object is not among its inputs and stays |
| indexer, indexer on the same range | the second finds the same fragment already there and writes nothing |
| indexer, compaction of that object | the object is gone, so the fragment is dropped and never written |
| compaction, compaction on overlapping inputs | the second finds an input missing and abandons, and its outputs are garbage |
| compaction, compaction into the same level from another one, on inputs they do not share | the second finds, inside the range of the sort key its sources span, an object of the level it writes that it did not read, and abandons, since its outputs would overlap it |
| vacuum, anything | vacuum only deletes what no retained version references and what is older than the window ([lifecycle](#10-lifecycle)) |
| a compaction's deletes, a reader of an older version | a job deletes the objects it replaced after its commit and never before, each once the version before the one that took it out is no longer retained, by the vacuum's own rule: a reader within the window still finds every object of its version ([15-compaction.md](15-compaction.md)) |
| delete or update, append | the appended object is not among those the change read, so it stays and its rows are not touched |
| delete or update, anything that rewrites or marks an object it read | an input is gone or its entry changed, so the replacement is abandoned and the change is worked out again on the version that won ([deleting rows](#12-deleting-and-updating-rows)) |
| compaction, delete or update that marks one of its inputs | the entry the compaction read changed, so it abandons, since its outputs would bring the marked rows back, and they are garbage |
| schema change, schema change | the second finds a different schema from the one it was checked against, and is dropped ([schema evolution](#13-schema-evolution)) |
| append, schema change | the object lands as it was written, and reads as the new schema like any earlier one ([schema evolution](#13-schema-evolution)) |
| indexing, indexing of another column | the second's indexes join the policy the first committed, and the header keeps both ([fragments](#64-fragments-in-commit-objects-transient)) |
| indexing, compaction that read a version from before it | the compaction's output holds no index and replaces objects that had fragments, and the indexing's next walk gives it one |
| source range, the same range | the first applies and moves the offset, and the second finds its range counted and adds nothing ([sources and offsets](#84-sources-and-offsets)) |
| source range, a range of the same source that overlaps it or leaves a gap | the second's range no longer starts at the offset, so it throws with the offset recorded, from which its writer takes up |
| source range, the range that follows it | the second starts where the first moved the offset, and applies |
| source range, anything that declares none | the table is carried on, whatever the other commit changed |
| reader, anything | the reader holds a version, and everything it references is immutable |

An object's key ends with its uid, which makes it unique and a function of the object. Without it,
two appenders that read the same version would compute the same key, and the second would replace the
first's entry, a case the interleaving fuzzer found. Because a commit header carries the pages it wrote, from the leaves it changed to the top, one rebase iteration is also three dependent requests when the winner changed the leaves the loser touches, and one more read of a leaf otherwise, which the loser's handle keeps from then on. A writer that loses too many times (`DatasetOptions.MaxAttempts`) is told to use a coordinator, in the exception's own words.

### 8.3 The latest version in one request

Commit keys sort newest first, so the first key a listing of `commit/` yields is the whole discovery,
and the listing stops after one page. That wants a strongly consistent listing, which S3 has offered
since 2020. A listing that lags finds a passed version, which costs a commit a rebase, and [the store
abstraction](#11-the-store-abstraction) bounds its lag. A reader that wants to read its own writes is
handed the version by its writer. There is no hint object.

A handle that knows its version was the latest less than half a retention window ago asks for the
versions after it instead. Every one of them was created after that moment, and vacuum only takes a
commit a full window after the next one superseded it, so they are all still there and the first
missing one ends the run. The first request reads the next version's commit object while a head
asks for the one after it, both at once. Nothing after the one read, and it is the latest, read
already, or there is no new version when the read found nothing: no commit or one costs a round
trip, where heads alone took one round trip and four. Something after it, and versions came in,
whatever the read found, since the store may answer the two in either order and a version never
exists without the one before it: that second version is read while a head asks for the one after
it, a round trip more, and most refreshes end there. When that head answers as well, a listing names
the newest, read the same way: two round trips more however many versions came in, where heads in
doubling steps and a bisection took fourteen for a hundred. The head after it answering in its turn,
the listing lagged or a commit landed since, and heads go on from there in doubling steps and
bisect. The answer is a version that was the latest at some moment during the call, which
is all a refresh can promise, since a commit may land just after. The price is a request more when
nothing is new, the read of an absent key, which the stores bill as a head. Past that half window,
the handle lists. Below the
window the commits are not contiguous: vacuum keeps an old commit object whose pages a retained
version still names and removes the unnamed ones after it, so a handle that took the gap above its
own version for the end would read it as the latest and commit on it. The other half window is what
the clocks and the listing may cost together. The vacuum's clock may run ahead of the store's, whose
dates it ages objects by. The handle's clock may fall behind its own earlier reading, stepped back or
paused between a reading and the request it decides. The listing may lag, and a refresh then takes a
passed version for the latest. A constant offset of the handle's clock from the store's costs
nothing, since the handle compares two of its own readings.

A writer commits on the version it holds without asking, while it trusts it: alone, a commit is one request. A writer that is not alone loses that first put whenever another committed since, after sending its whole commit object: two handles committing every two seconds each lost half their puts. A handle whose last commit met another writer's, a lost attempt or a version created past another's, asks for the latest version first at its next commit, and goes back to committing outright once a commit finds that nobody committed since. Two handles appending in turn twenty times each lose their first put once each, where they lost 39 of 40.

A version whose number a reader already knows, because a writer handed it over, needs no listing at
all. A commit object's key is a function of its version, so `OpenAsync(store, version)` is the one
read of that key. The handle it returns does not take its version for the latest: its first refresh
or commit lists, as a handle past the half window does. A version vacuum took no longer opens, and a
version superseded for longer than the window may lose objects while it is read, in both cases with
`ObjectNotFoundException` naming what is gone, so a version number is good for well under the
window.

### 8.4 Sources and offsets

Put-if-absent orders the commits, and a rebase applies two appends both, which is right for two
writers of different rows and wrong for two writers of the same input. An aggregator that turns the
entries of a source into rows, a shard of raw data or a partition of a log, can always meet another
on the same entries, after a garbage collection pause or a rebalance, and both would count them.

The header records, for each source, the offset up to which its entries are counted: a name and a
number the application chooses, which the dataset does not interpret. A commit may declare, per
source, the range `(from, to]` it consumed, and every attempt judges the ranges against the offsets
of the version it lands on, before its operations:

| the source's offset r in that version | the attempt |
|---|---|
| r = from, for every range | applies its operations, and the offsets move to the ranges' ends |
| r ≥ to, for every range | publishes nothing and names that version: the ranges are counted |
| anything else | throws `SourceOffsetConflictException` with the offsets, a gap or an overlap |

An offset moves only by a commit whose range starts exactly at it, and the store orders the commits,
so the ranges applied tile `(0, r]` without a gap or an overlap: each entry counted once, however
many writers took it. A verdict other than applying stands only on a version the store said was the
latest. On a version the writer held, another writer may have filled the gap since, so the attempt
asks for the latest and is decided again there. A batch that
consumes ranges publishes even with no operation, so that entries a writer filtered out are counted,
and publishes nothing when one of its operations did not apply, so that an offset never moves
without its rows. A replay after a lost answer finds its ranges counted, which makes the commit
idempotent with no identifier the caller chooses, and the commit that applied is the one writer that
may act outside the dataset on them. Compactions, indexings and vacuums declare nothing and carry
the table on, as they carry the rest of the header.

Every header carries the whole table, about 30 bytes a source: 256 sources take 7.5 KiB of the
192 KiB a header keeps for itself and its pages.

A commit object is written in commit format 5, and a library reads that format alone: a commit of
another is refused with a message that says whether an earlier release or a later one wrote it, never
read in part, and a dataset of an earlier format is rebuilt from its rows. Every field of a header of
format 5 is one each reader of it understands, so a header names no features. Besides the levels and
the sources, it carries settings, most fixed when the dataset is created: the erasure delay, the
identifier columns, the shredded paths, the layout, the tree of rollups and the tree of partition
indexes ([the index of a consolidated partition](#44-the-index-of-a-consolidated-partition)). A library
refuses a header that carries a tree of rollups it does not name. The fields earlier formats held and format 5
retired are never reused ([the registry](90-registry.md#7-vorticitys-own-formats)).

The layout (`DatasetOptions.Layout`) is field 27 of every header: the partition, a function of a
column with its unit or width; the sort key's components, each a column, a field of a struct or a key
of a variant column read in a class, and a function of it; the indexed prefix; the organization; and
the policy, the object size, the fan-out, the calm and the late share, which a later commit may
change, so that every writer sorts, cuts and merges alike. The creation refuses a function that does
not apply to its column's type, a column of no order (a list, a map, a variant, a union), a key of
more than sixteen components or one named twice, and a prefix past the key. Field 25 held the
clustering options the layout replaced, retired with them.
Identifier columns (`DatasetOptions.Identifiers`) name the
columns whose values questions look up one at a time; each names a column of the schema, once. An
identifier whose column a change of the schema drops or renames names nothing the writers hold any
more, and they leave it out rather than fail. A key
that leads with a timestamp is encoded as the timestamp's storage, its seek keys too
([06-row-encoding.md](06-row-encoding.md#6-unsupported-types)).
Shredded paths (`DatasetOptions.ShreddedPaths`) name keys of variant columns, each read in one class as a
filter reads it, `Attributes['status'].AsInt64()`: every job shreds them into columns of their own, the
keys its census counted or not, as it shreds an identifier's key, so that a question on one reads its
column. Each names a key of a variant column of the
schema, once, in a class among string, integer, double and boolean.

Both lists change after the creation, each in a commit that rewrites no object. `AddIdentifiersAsync`
joins identifiers to the version's, as two indexings join their policies, so two writers that add one
each keep both; it is dropped on a version whose schema is not the one it checked them against.
`SetShreddedPathsAsync` puts a list in place of the version's, and is dropped on a version whose list
or schema is not the one it was worked out against, since it would undo another writer's list. A
writer reads both from the version it builds on, as it reads the index policy: an append from the
handle's version, a job from the version it read, whatever the handle's options say. The objects
written before keep what they hold: a lookup of an added identifier reads an object without its
postings as a scan reads any object, and a question on a key reads it typed or from the residual as
each object lies, so a change of either list changes what a question costs, never what it answers.
A column renamed is indexed again once its new name is added.

## 9. The read-path budget

### 9.1 Dependent round trips, not bytes

On an object store a request costs 10 to 100 ms whatever its size below a megabyte, so the budget is
counted in dependent round trips. Cold, a point lookup on the sort key costs:

| step | dependent requests | cached by |
|---|---|---|
| list the latest commit, read its header | 2, or 1 for a version known by its number | version |
| descend the tree to the partition and the key | 0 or 1 while a level's objects fit one leaf, 40 to 145 objects of 22 columns, 1 or 2 up to ~6 500, 2 or 3 up to ~1 million, the lower count on the path the version's commit wrote | page, across versions, since pages are immutable |
| open the object's tail, which holds its sparse index | 1, in parallel across the objects touched, one a consolidated partition | object |
| the granules the index keeps | 1, coalesced | none |

That is about 4 to 7 requests cold and 1 to 2 warm, for any number of rows and objects. A lookup of an
identifier reads a page of the partition's index in place of the descent and the open
([the index of a consolidated partition](#44-the-index-of-a-consolidated-partition)). Latency does
not choose the structure. It sets the page cap, the inlining, the one-object commit, the in-process
cache of immutable headers, pages, tails and fences, and the parallel requests. Hedged requests belong
to the store library.

A scan in the tree's order opens the next object ahead once its consumer reads past the first batch (see [the first batch of each source](16-queries.md#26-the-first-batch-of-each-source)), so an object's tail and its first data request wait on each other rather than on the object before it, and a scan that stops at its first batch opens a single object.

A question over many objects opens them ahead of their turn as well, side by side, at any degree: a scan of rows every object it covers rows of, a count those its entries do not settle, an aggregation the objects of the pieces its lanes take. One opener per question does it, as many opens at once as the session reads at once, while what they hold stays within what a pass reads ahead, 16 MiB, reserved in the question's memory. A scan of rows opens one ahead for its second object, then twice as many each time it comes back for another, eight at most until it has read four, so that a scan that stops at its first objects opens few more. Objects of one batch or less are decoded side by side on the scan's lanes, which one of them alone gives nothing to do, and handed over in the dataset's order. A count, which reads every object it does not settle, opens them all from its second. An aggregation's opener opens its pieces' objects in the order its lanes come to them, the first object of each piece the lanes hold together, then their second ones, and each object a lane takes makes room for the next. A count's lanes wait for an object's open holding no lane, and take one to answer it: an open is a wait on the store, which a lane does not compute. Over a store whose profile prices a request at no latency it opens none ahead. On 1 712 small objects of level 0 at 20 ms a request, a count of one service took 37 seconds at one lane, one request after another, and 4.7 s at eight, each lane opening its object as it took it; it takes 0.4 s at either. A read of every row of 3 306 objects took 72 seconds and takes 0.7 s. An aggregation at two lanes over twenty new objects had two opens in flight, ten round trips; it has twenty, one. The requests and the bytes do not change: an object that a question cannot rule out costs it one request and all its bytes. A scan's activity says how many opens it had in flight at most, and how many lanes its pass ran on ([observability](../guide/observability.md#the-activities)).

A take of a few rows by their places, the rows a top or a chosen row reads after its pass, reads its objects ahead too, sixteen at once, or sixty-four of those a single request reads whole, and keeps a copy of each batch that holds a taken row until the consumer comes to it. The copies are the question's: counted in its account, each let go once the consumer asks for the batch after it, and narrowed to the rows they hold, a list's elements included. The window reads the object after the one given whatever the copies hold, and the others while the question's memory could grant again what they hold, so that a question short of memory reads its objects at their turn rather than holding them all. Uncounted, held to the take's end and copied with their chunks' elements, the copies of a top of 5 000 stacks over a week of profiles held 4.9 GB that no budget saw; they now hold the rows taken.

The opener reads what the question asks first of each object as well, as soon as it is open: the segments of the splits its zone maps leave, 4 MiB of them at most, into the session's cache, where the lane that comes to the object finds them. Opened ahead alone, an object larger than its tail still cost its lane a round trip for its columns, one object after the other. A count, an aggregation over whole objects and a filtered minimum or maximum do so from their first objects, a question that may stop from its fourth; what is read and not taken yet stays within 16 MiB more, reserved beside the opens', the first objects' first. It is only an advance on the lanes: a read that fails is let go, a session without a cache of 32 MiB at least, which would keep them until then, makes none, and neither does a store that may answer at once, a local file, whose reads are work for the lanes rather than a wait.

An open reads an object's last 64 KiB, and an object no larger comes whole with it. A read of rows asks for more than the tail. An object that goes past it by no more than the gap two ranges are read across as one, 256 KiB at the remote tier and so 320 KiB in all, is read whole by the open of a read of its rows: one request, where the tail and then the data took two. A count its tail settles opens the tail alone, and a larger object keeps its two requests, the second made along the open. On 24 objects of 75 to 164 KB of metric records in level 0, the rows of one service took 24 requests where they took 48, for 8 to 16 % fewer bytes. A count by hour took 25 where it took 49, for the same bytes at 75 KB an object and 72 % more at 164 KB, which a request's worth of 293 KB an object repays. The planner prices the rows of such an object at that one request and its bytes, and the handle's cache of open objects keeps it at its bytes.

### 9.2 Held by a counting store

- For one file of any size, opening it and answering a count through a sorted run in fence pages, a
  scan through a filter tree, a key seek and the roots costs the same 13 requests and 415 811 bytes on
  a sparse 1.31 GiB file and on a sparse 13.1 GiB one (`ReadBudgetTests`). A content hash on the read
  path would turn that into 1 157 against 11 525 requests, and the test would fail.
- For any number of objects, a cold lookup on the sort key costs 2, 2, 3 and 4 requests over datasets
  of 1, 1 000, 100 000 and a million objects, the tree's pages read past what the header carries
  (`DatasetBudgetTests`).
- On the critical path, with 20 ms of injected latency, the lookup waits for its round trips one after
  another, which no count of requests can show.

## 10. Lifecycle

- Vacuum (`VacuumAsync`, and the background loop's first loop of a dataset when nothing is due, every half of the retention window by default, `CompactionSchedule.VacuumEvery`, none on a store under retention locks) marks everything the retained versions reference
  (a subtree already seen is not walked again, so the versions cost their distinct pages), then
  deletes the unmarked commit objects and data objects older than the retention window, seven days by
  default (`DatasetOptions.RetentionWindow`), always keeping the latest version. What ages is the
  moment a version was superseded, by the store's own clock. An unreferenced object younger than the
  window may belong to a writer in flight and is kept. A commit therefore refuses to name objects
  whose first put began half the window ago or more, by the writer's clock, and throws
  `DatasetIntegrityException` with nothing committed: the writer writes those rows again. The window
  must be longer than twice the longest append, rewrite or compaction job. The writer measures from
  before the object's first byte leaves, since a store may date an upload by its start, as S3 does.
  The other half of the window is what the vacuum's clock running ahead of the store's, a writer's
  clock falling behind its own earlier reading, and the listing's lag may cost together, as for [the
  trust span](#83-the-latest-version-in-one-request). Only `commit/` and `data/` are swept, and an
  imported file belongs to its owner. On a store with retention locks, whatever the lock or a legal hold still keeps
  is left and reported with the date the first of it may go (`DatasetOptions.LockedStore`, see
  [stores that cannot delete](15-compaction.md#5-stores-that-cannot-delete)). A reader that outlives
  the window gets an `ObjectNotFoundException` naming the version it was reading, never a partial
  answer. A dry run reports without deleting.
- A vacuum reads the commit object of every version it retains whole, in one request from the length its listing gave, several side by side within what 32 opens of 256 KiB would hold, and marks them from the oldest to the latest. Every page a version wrote lies in its own object, so a later version names only pages an earlier one walked or pages it wrote itself, and the pages the vacuum reads on their own are those of versions past the window that the oldest retained still names, read side by side a window at a time. Its requests and the bytes it reads grow with the versions the window holds, its round trips with the ones it reads ahead: over 800 versions at 20 ms a request, a dry run took 0.4 to 0.6 seconds where marking from the latest took 8 to 22. Its memory does not grow with them: it keeps no page it has marked, and lets go of what a version's read brought as soon as that version is marked.
- Repacking is internal for now. A commit object kept alive by a few live pages among dead ones is
  detected as sparse during vacuum, and a metadata-only commit can copy those pages and fragments
  into itself so the old object can go at the next vacuum, but neither the detection nor the repack
  is exposed in the public API yet.
- Verification (`VerifyAsync`, offline) checks every object's length, content hash, rows and
  identity, every fragment against its reference and its object, every rollup and partition index its
  trees name, in the store at the length its entry says, and every commit object whole. It reads the
  pages from the store, not from a header's inlined copies, which is the only way to see a
  torn stored page that a reader never reads. It reports every problem by name and throws none. Given
  an older version, it only walks the difference between the two trees, O(changed pages).
- Indexing (`IndexAsync`, explicit) gives the dataset indexes, which every writer builds from then
  on, and the objects already written fragments that hold them (see
  [fragments](#64-fragments-in-commit-objects-transient)). It runs beside the writers and the
  compaction loop, and every version it commits answers as the dataset without the indexes does.
- Rebuilding an index drops an object's fragments and attaches one over the whole object in the same
  commit, so no version holds the object with neither. Rewriting the object, as a compaction does,
  embeds the index instead.

## 11. The store abstraction

`IObjectStore`, in the core's `Vorticity.IO`, is what a store library implements. Its design, and the
stores this repository ships for S3, Azure and Cloud Storage, are in
[the object storage design](19-object-storage.md#4-the-store-interface-revised).

| operation | used by |
|---|---|
| `ReadAsync(key, offset, destination, ifToken)` reads into the caller's memory and returns the bytes read, the object's length and its token from one answer | every read. A data object's segment source plans its reads with the core's coalescer, issues them together, and reads each into the aligned block the scan decodes from |
| `ReadIfPresentAsync(key, offset, destination, ifToken)` reads as `ReadAsync` does, a missing key answered `null` | the commit after the one a refresh holds, absent whenever nothing is new: the absence is an answer, not an exception, so a reader that refreshes every second throws nothing |
| `ReadTailAsync(key, destination)` reads the last bytes with the object's length | opening an object whose length nothing recorded. A data object's entry records it, so its open is one read of the tail |
| `CopyToAsync(key, offset, length, stream, ifToken)` writes a range to a stream as it arrives | a compaction's inputs, each copied once to the local scratch. An HTTP store asks for the whole object in one request, where reads of 4 MiB cost 256 requests an object of a gigabyte |
| `HeadAsync(key)` returns the size, the token, the store's creation time, and the retention date and legal hold on a locked store | the versions after a known one, and the lock of an object about to go when the listing does not say it |
| `PutAsync(key, pipe, length, condition)` writes if the key is free, if the object still has a token, or always | every write, streamed. A dataset only creates, with the key free as its condition |
| `DeleteAsync(keys)` | vacuum, a batch at a time, where an absent key is not an error |
| `ListAsync(prefix, startAfter)` yields each object with its head | the latest version, in one page ([the latest version](#83-the-latest-version-in-one-request)), and vacuum's ages, with no head per object |

A store must document an atomic creation, reads and heads that see every write that completed, a
listing in ordinal order whose lag fits in the half window the clocks share ([the
lifecycle](#10-lifecycle)), a token that changes whenever the bytes under a key change, and ranged
reads on objects of any size. A store declares what it does
in one request (`Capabilities`), and a dataset refuses a store that does not list in order. It also
refuses to write to a store that does not declare an atomic creation (`CreatesConditionally`), since
two commits of one version would both land there, the second's object over the first's. A reader
needs no such creation, so a handle on that store reads, and each of its writes throws before it
writes anything. Three
behaviours are part of the interface: a put streams and writes nothing when its content ends early or
runs long, a delete takes a batch and reports nothing, and a listing pages by itself as it is
enumerated. Retries, hedging, connection pools and credentials belong to the store library, never to
the dataset.

Three stores ship. `FileObjectStore` writes each commit object beside its key and moves it there whole, by a rename the kernel refuses when the key is taken, so a crash leaves nothing under a commit's key. Any other object, under a key its own, it creates in place with the kernel's create-new. On a file system that can neither rename exclusively nor link, a commit is created in place too, and there a crash may leave its content short, which the format detects. `MemoryObjectStore` has injectable failures and crashes after a put, and answers at once: a latency is a store wrapped around it, whose calls wait before they forward. `CountingObjectStore` is a decorator that counts requests, bytes and the dependent steps of the critical path. The contract is a test suite, `ObjectStoreContractTests`, which an S3 library runs against its own store.

## 12. Deleting and updating rows

A delete marks rows, and does not rewrite any object it can mark. It takes the rows its filter is true
for (a row it is false or unknown for stays, as a scan would not return it) and records them in the
leaf entry of each object that holds one, as a deletion vector: the sorted runs of the object's own
row positions it takes, two varints per run, placed after everything else the entry holds (see [what a
node carries](#42-what-a-node-carries)). The object's bytes do not change, so the commit writes the
pages on the path to the entries it changed and no data object. An object whose summaries prove the
filter true for every row, its bounds inside the filter's range and no null on a column a comparison
reads, is removed from the tree without being read, and one whose summaries refute the filter is not
opened. Bounds only loosen as rows are marked, so a proof over the physical rows holds for the live
ones.

An expiry (`ExpireAsync(filter)`) removes, in one commit and from what the leaves say, every object the
filter covers whole, reading none: the delete's path, the objects it does not cover left as they are
rather than rewritten. Under a partition every object holds rows of one partition value, so a filter
on the partition's column that keeps the values from one on covers whole objects, and a row outlives it
by a partition at most. An object's
bounds are its summaries', which a number and a time have and a text has not: a filter on a text
covers no object. `DatasetValueRangeTests` counts no read of a data object for an expiry of two days of
five, and `DatasetUnreadDeleteTests` none for a delete of the hours before a bound.

A dataset knows no tenant. An application that keeps the rows of several tenants, sources or retentions
apart opens a dataset for each, which expires on its own schedule, or lays its rows out as it chooses.

An update is a delete and an insert applied together. The rows it takes are marked where they were,
read as records, passed through the caller's function, and written into new level 0 objects, where
appended rows go, because a changed row may carry a different key. One `ReplaceObjects` commits the
whole change, so a reader sees all of it or none of it.

### When a delete rewrites instead

An object is rewritten without the rows, rather than marked, when the marks would cost its reads more
than they save the write. That happens under `MarkedObjectBytes` (64 KiB), where a rewrite is a few
requests and a few milliseconds and leaves the object exact, when the rows marked in it would pass an
eighth of its rows (`MarkedShare`), since every read of it steps over them, and when its vector would
pass its bound. An object of a mebibyte takes some 25 ms of one core to write again: a delete of a
thousand rows spread over 163 of them took 4.0 s and wrote 147 MB, for objects the next compactions
merge, where marking them takes 70 ms and costs a scan of every column until then a half more. The
bound grows with the object: a thousandth of its bytes (`MarkedVectorShare`), and never under 1 KiB
(`MarkedVectorBytes`), a few hundred runs. A rewrite costs the object's bytes read and written, and a
vector costs its own bytes at each open of the object and each delete that grows it, so a vector of a
thousandth of the object stays cheaper until the object has been opened and marked some two thousand
times: an object of 4 MiB keeps 4 KiB of marks, one of 64 MiB keeps 64 KiB. The vector is counted as
the runs it will form: one run per row when that already fits, and otherwise from the rows'
positions, read before anything is written, since the rows a range takes form one run whatever their
number.

An application that owes the erasure of deleted rows within a delay declares it,
`DatasetOptions.ErasureDelay`, when it creates the dataset. Every header carries the delay. An
entry then records when its oldest mark was made, and the planner rewrites an object whose oldest mark
is half the delay old, with every delete gathered since, so that the rewrite has the other half to
run (`CompactionTrigger.Erasure`). The vector's bytes alone no longer make an object due: the delay
does, and the share of rows marked still does. The bytes are gone from the store once the vacuum
takes the old object, past the retention, so the delay the application owes is this one plus the
retention. A dataset on a store that locks what it keeps cannot erase before the lock's term and
refuses a delay.

The vector lives in a leaf page, so a commit that marks a row in any object of a page writes that page
again, and the bounds weigh the rewrites the marks save against the bytes they add to each of those
commits. A commit that does not change the page leaves it out of its header (see [objects and
keys](#3-objects-and-keys)). A vector past 256 bytes lies out of line instead: it is written once into
the commit object that made it, like a fragment ([fragments](#64-fragments-in-commit-objects-transient)),
and its entry names it by reference, so the page carries 37 bytes for it whatever the marks. A read of
the object fetches it alongside the object's open, from where the version's pages lie or from what the
handle kept. Vacuum keeps the commit object it lies in.

The rows a rewritten object keeps are a subset of its rows, so its keys stay inside its old range: a
consolidated partition and a level above 0 stay key-disjoint and the tree's order holds, and without a sort key the
rewritten object keeps the old one's position. Either way, rows are judged by the scan's own
evaluator, so a delete and a scan with the same filter agree on every row, nulls included, and a
rewrite checks that it kept exactly the rows the count left.

### What a read does with a vector

An entry's row count is its live rows, so a count without a filter and every position stay
arithmetic: a position maps to the object's own through the runs before it. The rest is the object's
own read with its marked rows left out, at the cost of a binary search over the runs per batch or per
step:

| read | with marked rows |
|---|---|
| a filtered count, an any | the object's count with the rows left out, tier by tier, in one pass: arithmetic on a sorted column's slices, a test of each row on an index's rows, the zone's rows minus the marked ones on a zone the maps decide whole, and the marked rows cleared before counting on a decode |
| rows in file order | a batch without a marked row is delivered as it came, renumbered, and one with some is gathered without them. An aggregation's batches stay whole, with the marked rows deselected and their columns still encoded |
| rows in key order, a key cursor | the key source steps over the marked rows' entries as it walks, and a rank subtracts the entries marked below it. That is arithmetic when the ranks are rows (a sorted column's, or the layout's key, whose order every object's rows lie in), and otherwise uses the marked rows' keys, read by one take when the cursor opens |
| a minimum, a maximum | on a column the object's statistics say is sorted and that holds no null, its first or last live row: the statistic while that row is the column's end, and one row read once a delete took it. Otherwise the object's extreme when a count finds a live row holding it, and its live rows read when none does |
| the summaries | an entry with marks keeps its bounds, which its live rows still lie inside, and drops what they no longer prove: exactness, a null count other than zero, a column left with no bound. They prune, but no longer answer |
| counts, sums, means, distinct values | the object's counts less those of its marked rows, below |

### What a question of counts does with marks

A delete that marks rows in an object whose counts answer for the version's columns counts those rows
too (`DeletedCounts`): for each column the object counts, an entry for each value of the rows it took,
with their rows and, for each measure the object's counts carry, the count of values and the exact sum,
in the counts' own format ([10-indexes.md](10-indexes.md)). The pass that finds the rows' positions
reads the counted columns and their measures for it, and the object's counts are read from its table of
contents for their measures. A delete after another adds its rows to the earlier ones', entry by entry.
The counts always lie out of line, written into the commit object that made them as a vector past 256
bytes is, and the entry names them by reference, its field 5, 36 bytes. Vacuum keeps the commit
object they lie in, a repack moves them, and verify reads them and counts the rows the vector names
again from the object, which must give the same values, rows and sums. An update counts the rows it
takes as a delete does. An object marked before its marks were counted, or whose counts changed columns
or measures between two deletes, keeps none, and is read as rows.

A question of counts, sums, means or exact distinct values then answers a marked object from its counts
less those of its marked rows: each entry's rows and measures less the marked rows' of the same value,
or of the values the object's counts leave out when they leave that value out; an entry left with no
row goes, and its value with it. An integer sum subtracts exactly. A float sum is an indexed sum, exact
under its top bin: it subtracts exactly when a value that calls for that bin stays, which the least and
the greatest of the value's rows lying past the marked rows' own prove (`WideIndexedSum.TryTakeOut`);
otherwise the object is read as rows. Extremes do not subtract, nor sketches, nor the registers of
approximate distinct counts: a question asking one of them reads the object's rows, as does a question
whose marked rows' counts leave values out.

The blocks' statistics ([22-on-the-fly-and-synopses.md](22-on-the-fly-and-synopses.md)) are not
negated: a question the blocks answer settles the blocks of a marked object that hold no marked row,
and reads the others as rows, numbered as the object's live rows. An erasure of a few rows touches a
block each at most, whose rows of the question's columns are read, against negated statistics that
would take some bytes; it stays bounded by the object's rows, and lasts until compaction folds the
marks. `DatasetNegativesTests` holds counts by service and status over a marked object to its rows'
answer, in 83 KB where the rows take 215 KB.

What it costs follows from the counts' format. The marked rows' counts take, for each counted column,
an entry for each distinct value of the rows taken: a few hundred bytes for an erasure of a handful of
rows of an object, against the object's columns for its rows. A question reads them in the commit
object's open read when they lie in the latest commits, and one ranged read of the commit object
otherwise, a request beside the counts'. `DatasetNegativesTests` holds measures by service over two
marked objects of 80 000 rows to 332 bytes, where their rows take 540 KB, and every question to its
rows' answer.

### Compaction folds the marks

Compaction reads each input's live rows and writes objects without marks, so a vector only lasts until
its object is next compacted. A level no merge reaches, the top one above all, is purged instead. An
object whose marks reach half a delete's limits (a sixteenth of its rows or half a kilobyte of vector)
is rewritten alone, in its level and inside its range, by a job of its own
(`CompactionTrigger.Marks`), the most marked first, and the plan finds it by descending the shares and
vectors the tallies carry (see [what a compaction does](#53-what-a-compaction-does)). A delete that
would pass the limits only rewrites the object itself when compaction lags. A compaction that read an
object before a delete marked rows in it would bring those rows back, so its `ReplaceObjects` names
the entries it read (uid, key and vector) and is abandoned when one of them changed (see
[rebase](#82-rebase-by-re-applying-operations)).

### What it costs

The churn bench ([how it is tested](#15-how-it-is-tested)) measures it on ten million rows and thirty
thousand commits of ten rows at random keys. An update takes 1.9 to 2.9 ms and a delete 0.9 to 1.6 ms,
where rewriting the 4 MiB objects that hold the rows takes 19 and 14 ms. A commit writes 12 KiB at
first and 16 to 55 KiB once the vectors have filled, where a rewrite writes 3.3 MiB (the rows' own
objects), with a commit object of 8 to 10 KiB throughout, whose leaf page carries a reference for each
vector past 256 bytes. Compaction, merges and purges together, writes 61 to 111 KiB per commit. After
a thousand commits the store holds 137 MiB rather than 449 MiB, since the retention window keeps every
object a rewrite replaced. Reads cost what they cost on the rewritten dataset: a filter over every
object makes the same 220 requests, and a point lookup, a seek, a count under a key range and the
largest key stay where they were. What the marks keep is space, up to an eighth of an object's rows,
until its next compaction.

### Concurrent writers

The change is worked out on the version the handle holds. An append that lands first adds objects the
change never read, and their rows are not touched. A commit that removes, rewrites or marks an object
the change read (a compaction, another delete) makes the replacement abandon (see
[rebase](#82-rebase-by-re-applying-operations)), and the change is worked out again on the version
that won, up to `MaxAttempts` times. Whatever a lost attempt wrote is left for vacuum.

## 13. Schema evolution

A change of schema is a commit that changes the header's schema and rewrites no object. Per top-level
column, a change is one of the following: a nullable column added, a column dropped, a column
renamed, a number widened within its kind (a signed integer to a wider signed one, an unsigned to a
wider unsigned, a float to a wider float), or a column made nullable. Each keeps every value already
written readable, and anything else is refused before the commit. The columns the layout reads keep
their names and types in every object, since they partition and order the objects and the trees: none
of the four changes applies to them.

Names are identities. An object's field belongs to the column with its name, or to the column a
rename moved that name to. The header records every name a column gave up, along with the column
that carries it now, or none when it was dropped, and no column ever takes one of those names again.
That is what makes names enough: an object written while a name was in use never lends its values to
another column, and the summaries its entry carries, keyed by the names it had, never describe
another column. A summary under a former name prunes nothing for the new one, which is conservative
and ends at the next rewrite.

When an object's dtype is the version's, as for every object written since the last change, its read
is its own scan, after one comparison of dtypes whose hashes are cached. Otherwise its columns are
mapped when it opens, and each batch its own scan delivers is reshaped in the batch's arena: a struct
over its fields in the dataset's order, a missing column filled with nulls, a column written
non-nullable declared nullable over the same buffers, and narrower numbers widened into a buffer of
the arena. The filter reaches the object in its own terms. It is renamed, and each predicate over a
column the object lacks is folded to what a null makes it (a comparison unknown, `IS NULL` true), so a
filter over an added column refutes every earlier object without a read. Under a negation an unknown
is not false, so a predicate that cannot be stated over the object's columns there is evaluated on the
reshaped batches instead. Key cursors, key-ordered reads, compaction, deletes and updates read through
the same mapping, and an object that lacks a cursor's column holds no entry.

Compaction folds the change into the data, as it folds indexes ([principles](#2-principles)): every
object it writes is in the current schema. Until then, reading an earlier object costs the reshaping
(records per batch, and a copy for a widened column), and reading any other object costs nothing
more.

The operation carries the schema it was checked against. A rebase onto a version with a different
schema drops it, since what it checked no longer holds, and the caller is told to refresh, while one
that finds its own schema already there is done. An append prepared under the earlier schema lands
after the change, and its object reads as the new schema like any other.

## 14. Alternatives weighed

| question | chosen | rejected, and why |
|---|---|---|
| metadata structure | a prolly tree per level | a flat manifest per version (O(N) per open and per commit), a checkpoint plus deltas (the checkpoint is still the list), a manifest list of manifests as in Iceberg (fine up to 10⁶ files, but not a bound), an external catalog (a service dependency) |
| prolly or B+tree | prolly | the same lookup and commit costs, but the prolly tree adds history independence, deduplication across writers, a one-hash equality of datasets, an incremental diff across lineages, and a rebuild-from-scratch oracle, for a chunker of about a hundred lines |
| the latest version | newest-first keys and one listing | a hint object and probes (O(lag), and a mutable object), a pointer updated by compare-and-swap (one more mutable thing) |
| concurrency | put-if-absent, rebase by operations | leases and lock files, three-way merges of trees |
| counting an input once | source offsets in the header, judged at every attempt | fencing by epoch (it repairs a lease without doing away with it, and the lease's exclusion, timeouts and pauses stay outside the dataset), object identifiers the caller chooses (an append becomes idempotent, but a gap or an overlap between two writers' ranges goes unseen, and rows derived from several entries have no single identity) |
| data across objects | size classes within a partition, consolidated once calm; levels for a sort key without a partition | no compaction (O(appends)), a global secondary index (rewritten at every compaction), levels across partitions (20 to 25 writes a row against 2 to 3) |
| index placement | in the file, with transient external fragments | in-file only (adding an index rewrites data), external only (the index no longer travels with the file) |
| deleting rows | a bounded deletion vector in the leaf entry, folded by compaction | copy-on-write of every object a row is taken from (an object per delete, 3 MiB per commit of ten rows, each kept through the retention window), positional delete files as in Iceberg (a read joins them, and they pile up until a rewrite), equality deletes (a read evaluates each of them against every row) |
| binding | uid and store token, with the writer's content hash for verification | a content hash on the read path (it reads the data) |
| metadata objects | one commit object per version | an object per page or per pack (sequential reads, orphans after a crash, two creations per commit) |
| Iceberg or Delta as the table layer | neither | their data formats are Parquet, ORC and Avro, and a Vortex data file would make the table unreadable to every engine that reads them, which is the only reason to adopt them |

Not in this design: a layout picked automatically, since it decides the write amplification and is the
application's to state (`RecommendLayoutAsync` advises the next one), and evolving the fields of a
nested struct, or changing a column's type
other than by widening a number or making it nullable ([schema evolution](#13-schema-evolution)).

## 15. How it is tested

- The counting matrix of [the read-path budget](#92-held-by-a-counting-store).
- An interleaving fuzzer over the in-memory store: readers, writers, indexers, compactions and vacuums
  in seeded schedules, with commits prepared on a stale version and crashes after a put. Every read
  must equal a scan with indexes and summaries off on the same version, and every version a vacuum
  retains must verify whole. A third schedule holds compactions planned on one version and commits
  them after others, from three handles that plan with different options: after every step each level
  above 0 is key-disjoint and a walk of the key cursor meets every row. Two compactions that write one
  level from two others are also replayed step by step, the second abandoned.
- The rebase matrix, covering every row of the [rebase table](#82-rebase-by-re-applying-operations).
- Sources: four writers take the entries of three sources in any order, through handles many versions
  behind, with commits of two sources at once, replays of a commit whose answer was lost, and
  compactions between them. For each source the ranges applied tile `(0, r]`, and the rows are the
  entries of that span once each. Apart from the fuzzer: the two-writer table of
  [sources and offsets](#84-sources-and-offsets), an overlap and a gap with the offsets recorded, the
  ranges of one commit applied together or not at all, an update, a delete and a replacement replayed
  from a handle that missed them (the update adds to a measure once), the format a header is written
  in, and a ratchet on a header of 256 sources.
- The last change of rows: each kind of commit records its own version or its parent's, and the
  lifecycle fuzzer checks the value of every version it opens against its model.
- [The invariant](#52-the-invariant), checked after every step of a randomized append stream drained
  at random moments.
- Progressive indexing: at every intermediate commit, the answers equal those without indexes.
- The tree's oracles: incremental edits equal a rebuild from scratch, byte for byte, and the same
  operations in two orders give one root hash.
- Order: key-ordered reads across levels equal a sort of the rows, in both directions, with and
  without summaries. A key cursor's walk down is its walk up reversed, a step against its direction
  lands next to the entry before it, and its seeks below a key land where one sorted file's would.
- Deletes and updates: the rows left equal the rows written, filtered in C# under three-valued logic,
  across levels and partitions and without a sort key, and a delete that loses its objects to a compaction is
  worked out again.
- The plan: a descent chooses the job a read of every leaf chooses, on random shapes and options that
  reach every trigger, every page's tally is the one its leaves add up to, and a cold plan asks for
  the same one or two pages over 3 000, 31 000 and 125 000 objects.
- Marks: a dataset that marks reads like a second one taking the same changes by rewrites, through
  every read (rows by position, rows in key order both ways with null keys around the marks, key
  cursors with their ranks and seeks, counts, extremes, aggregates), under a seeded fuzzer of deletes
  and updates. A compaction that read an object before rows were marked in it is abandoned, a count
  told to leave rows out counts none of them on any tier, each switched off in turn, an object whose
  marks are due by share or by vector is purged alone in its level, and a range too long for a
  vector's worst case is marked as the single run it is, with an update's rows written once.
- Schema evolution: objects of each earlier schema read as the current one through scans, counts,
  extremes, key order, key cursors, deletes, updates and compaction, filters over added columns
  included, and every change that would lose a value is refused.
- Tampering: an object replaced at equal size, and a page, a root and a fragment torn at every byte, or
  a fragment of another object. Readers answer exactly, and verification names each one.
- Rust: compaction outputs are among the files the cross-check hands to Rust 0.95.0.
- The churn bench (`bench/Vorticity.Benchmarks.Churn`): ten million rows, then thirty thousand commits
  of ten rows (appends, updates and deletes at random keys), with compaction drained and vacuum run
  between them. Every cost stays flat, or levels off once the marks have filled: an append takes 0.5
  to 0.7 ms, an update 1.9 to 2.9 ms and a delete 0.9 to 1.6 ms, each making five to six requests, one
  of them its commit. Compaction costs about a millisecond per commit, and a commit writes 12 KiB, then
  16 to 55 KiB, of which its commit object is 8 to 10 KiB. A point lookup takes 0.7 to 1.0 ms in three
  to four requests, a seek and ten steps either way 0.3 to 0.7 ms, a hundred rows by position 0.2 to
  0.4 ms, and a scan of every row 30 ms, with the heap between 60 and 92 MiB. Rewriting instead of
  marking, an update takes 19 ms and a commit writes 3.3 MiB.
