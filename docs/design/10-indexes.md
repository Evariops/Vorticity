# Skipping and locating indexes

What an index is in a Vorticity file: its kinds, its bytes, where it lives, how it survives an
append, and how it stays invisible to every other reader. What a caller can ask of an index (a
cursor, a count, key-ordered rows) is covered in [12-index-reads.md](12-index-reads.md), and how the
writer builds one in its single pass in [11-write-strategy.md](11-write-strategy.md).

An index is an optional accelerator. A reader that ignores it returns the same rows as a reader that uses it, and the pruning invariant (pruning never removes a row a full scan returns, see [statistic precision](08-semantics.md#1-statistic-precision-what-inexact-licenses)) holds for every kind. It is also ahead of upstream. Vortex 0.99.0 ships a Bloom filter aggregate its authors call unstable and no edition declares, where 0.93.0 had its `UNSTABLE` draft edition declare it, and its index designs are still proposals. This design takes their structure and adds one rule they have not fixed: a file with an index stays readable by a strict Rust 0.99.0 reader, with the index simply invisible to it. That rule decides [where an index lives](#2-where-an-index-lives), and the rest follows.

## 1. Terms

| term | meaning |
|---|---|
| skipping index | a conservative summary per region, "no row here can match", which clears bits of a block mask |
| locating index | a value-keyed structure, "the rows or blocks where this value occurs", which may answer a predicate outright |
| exactness | *Exact* means the rows it names are exactly the matching ones. *Superset* means what it clears is proven and what it keeps is "maybe" |
| granularity | a row, a block (the zone length, 8 192 rows by default, counted from row 0), a node of 16 blocks, or the file |
| run | an immutable payload over a contiguous range of blocks. An index is a sequence of runs |

An index is a kind (a versioned string), a column path, a block length and its runs, which are
ordinary Vortex arrays. Everything a reader needs to decide whether it can use an index is in its
directory entry, and everything it needs to probe it is in the runs.

## 2. Where an index lives

The rule is that a file with an index opens and scans, with no configuration, in Rust 0.99.0 with a strict session (the default, and what DuckDB, DataFusion, Spark and the Python bindings use), in any earlier Vorticity, and in this one, which then uses the index.

The carrier is a postscript metadata entry. The postscript already carries up to sixteen
`(key, segment)` pairs that every reader only loads on request (see [the
postscript](02-format.md#2-postscript-footerfbs)). One entry, `vorticity.index`, holds the index
directory ([below](#3-the-directory-and-the-runs)). The directory points at run segments: regions
written after the data and before the footer, 64-byte aligned, referenced by neither the layout tree
nor the footer's segment table. A reader that does not ask for the key never touches them. Rust
checks that the directory's own segment lies inside the file, which it does, and does not know the
runs exist. A second entry, `vorticity.identity`, is the file's identity (see [identity and
integrity](13-dataset.md#7-identity-and-integrity)), which leaves fourteen entries for the caller.
A dataset's object that ends within the 64 KiB an open reads first holds a third, `vorticity.contents`: its table of contents, which its entry then need not repeat ([what a node carries](13-dataset.md#42-what-a-node-carries)), and thirteen entries are left.

The carriers not used:

| carrier | in a strict Rust 0.86.1 reader | verdict |
|---|---|---|
| a new aggregate in `vortex.zoned` | the open fails on an unknown aggregate | only once an edition declares one, with upstream's id and bytes ([the road upstream](#8-compatibility-and-the-road-upstream)) |
| a wrapper layout, upstream's `vortex.indexed` | the open fails, and the data beneath is unreachable | the migration target once it freezes ([the road upstream](#8-compatibility-and-the-road-upstream)) |
| a new field in the postscript table | ignored | refused, since it would take a field id upstream may assign |
| a second object next to the file | unaffected | used, for stores that cannot append, as a fragment ([indexing after the fact](#7-building-appending-and-indexing-after-the-fact)) |

## 3. The directory and the runs

The directory is a Protobuf message of this library's own, preceded by a version byte the way
`vortex.zoned`'s metadata is, and followed by an XXH3-64 of both (`Vortex/Indexes/IndexDirectory.cs`). It
holds the file's row count when it was written, the write policy (so an append needs no options),
the index budget, and one entry per index: its kind, column path, block length, kind-defined options
and runs. A run names its first block and block count, its payload regions (each with its offset,
length, alignment, XXH3-64 checksum and array dtype), its entry count for a locating kind, and
kind-defined options.

A reader checks the following before it believes an entry, under the policy for [untrusted
hints](08-semantics.md#5-untrusted-hints-a-three-class-policy):

- the directory's checksum, and that its row count is the file's. Otherwise the whole directory is
  ignored, and the file reads without it.
- that the column path resolves to a column whose dtype the kind supports, that the kind and its
  options are known, and that the runs are disjoint, in order and inside the file. Otherwise the
  entry is ignored, never the file.
- every region it reads, against its checksum. A region that fails claims nothing in a pruner, and
  makes a key source refuse.

An index can therefore only ever cost pruning, never correctness. A block no run covers stays live,
and a zeroed filter is caught by its checksum rather than dropping rows.

A lookup by a value needs the entries of the indexes that locate it, not the whole directory. The
table of contents a dataset's entry carries for an object ([what a node
carries](13-dataset.md#42-what-a-node-carries)) names each entry of a locating kind (sorted runs,
block postings, hashed postings, trigram postings and the dictionary probe), and each Bloom filter's,
which refuses the blocks that cannot hold a value: its column, the key of a variant column it lies on,
its kind, the bytes of its segments (a Bloom filter's whole tree), and where its message lies within the
directory, with an XXH3-64 of those bytes. A plan prices placing a value through it by those bytes,
before reading anything: a Bloom filter of a user's key nearly all of whose values are distinct took
787 KB of an object whose rows took 1.1 MB. A lookup reads the messages of its filter's
columns alone and checks each against its checksum, so an entry that fails costs only itself; the
Bloom filters are asked, with no open of the object, where no postings answer, and give the blocks
that may hold a value left out ([22-on-the-fly-and-synopses.md](22-on-the-fly-and-synopses.md#6-deletes-exclusions-late-rows-window-edges)). A day's directory held 11.5 MB, of which the identifier's hashed postings, what a
lookup reads, took 558 bytes. An object whose table of contents names none is looked up through its
whole directory.

Runs are ordinary arrays. Each payload is an array blob, the same form as a `vortex.flat` segment,
written with the file's encoding table and compressed like data under the same target edition. An
index therefore inherits every encoding: a sorted key column bit-packs or FSST-compresses like any
column, and no index defines a binary format of its own, which matches upstream's own design decision
for locating indexes. The footer may list an encoding used only by an index run, which is harmless
since every id is in the target edition.

A run is immutable and covers a contiguous range of blocks. A write produces one run per entry. Chunk
runs are spilled as they close and merged when the file completes, plus a separate run for the last
chunk when the rows do not fill whole blocks, since an append reopens that chunk. An append adds runs,
and merges an entry's runs once it holds more than four, so a lookup reads at most four runs. A
rewrite writes a single run.

Long runs are paged. A locating run of at most 64 segments of 65 536 entries lists its segments
inline. A longer one writes its segment table as fence pages of at most 64 KiB, forming a tree whose
root is inline in the run's options and whose pages carry their children's checksums. Two levels
cover more than 10¹² entries, so a lookup reads at most two fence pages before its payload
(`Vortex/Indexes/FenceTable.cs`). A page read is checked whole in one pass, then held as its bytes and
where each fence's keys lie in them: a descent compares keys where the page holds them, and parses
the regions of the fence it takes alone. Parsed into a key array and a region array a fence, the
pages of a lookup that leaves one identifier out over three objects of 180 M rows were half of what
it allocated.

Bloom filters form a tree. A run's filters are laid out with a fan-out of 16: the leaves are the
per-block filters, an internal node filters the union of its 16 children and lists their sizes, and
the children of a node sit contiguously behind it. A probe reads the root and then one region per
node that still says "maybe", level by level, in one coalesced read per level
(`Vortex/Indexes/BloomTree.cs`). A node whose union exceeds what `max_blocks` can hold at the target rate is
built without a filter, and the descent starts below it.

## 4. Skipping indexes

### 4.1 `vorticity.bloom.sbbf.v1`: a split-block Bloom filter per block

A filter is `n` blocks of 256 bits (eight 32-bit words). To insert, compute `h = XXH3-64(bytes, seed 0)`, pick block `((h >> 32) × n) >> 32`, and in it set one bit per word using the eight Parquet salts applied to `(uint)h`. A probe checks that the same eight bits are all set. The layout and salts are Parquet's and the hash is upstream's, so a filter is bit-identical to Rust's `BloomPartial` of 0.86.1, of 0.90.0, of 0.93.0, of 0.95.0 and of 0.99.0, tested against vectors each built, and becomes upstream's by a change of id the day they freeze it. A variant using Parquet's xxHash64 is bit-identical to a Parquet SBBF, tested against the `parquet` crate's own filters, for a caller who exchanges filters with Parquet tooling.

What is hashed is chosen so that equal values hash equal whatever encoding they came from:

| dtype | bytes hashed |
|---|---|
| integers, floats, decimals | the value's little-endian bytes at the column's width. Floats hash by bit pattern, so `-0.0` and `+0.0` are two values |
| text, binary | the bytes |
| extension | its storage value's bytes |
| the elements of a list | each element, into the row's block, which answers "does any element of a row in this block equal v", the question `ListContains` asks |
| bool | not indexed, since a two-value domain has nothing to skip |
| null | not inserted, since `x = v` and `x IN (…)` never match a null |

A filter is built when a block closes, sized from its exact distinct count: the smallest power of two
of blocks that gives the target false-positive rate (1 % by default) by Parquet's sizing formula,
clamped to `max_blocks` (4 096 blocks, 128 KiB). A block with fewer than `min_distinct` (8) distinct
values gets no filter, since the zone map or the dictionary answers equality there. A tree node is
sized from the exact union of its blocks' values, never clamped into a saturated filter. The
file-level filter is the root of the tree when the policy asks for three resolutions (see [the
file-level filter](#414-the-file-level-filter)).

The filters act as a pruner after the zone maps in the scan's block mask (see [reading what the
writer produced](11-write-strategy.md#6-reading-what-the-writer-produced)), with these rules:

| predicate | proof |
|---|---|
| `x = v` | a block whose filter does not contain `v` is pruned |
| `x IN (v1 … vn)` | pruned if the filter contains none of them, asked while the filters pay for themselves (below) |
| `AND`, `OR` | a conjunction of proofs, and under `OR` a block is pruned only if every arm prunes it |
| `ListContains(x, v)` | as `x = v`, over the element filters |
| `!=`, `<`, `LIKE` | no claim (see [trigrams](#42-vorticitybloomngram3v1-trigrams-for-text-predicates) for `LIKE`) |

A literal is only hashed when it converts exactly into the column's type. An integer beyond 2⁵³ from
a double, a non-integral float or an out-of-range integer claims nothing, a zero asks for both zeros,
and a NaN asks for nothing.

An `IN` of many values is where a filter can cost more than it saves. A block is pruned only when its
filter refuses every value, and each value passes a filter that does not hold it with the filter's
false-positive rate p, so a block holding none of n values is pruned with probability (1 − p)ⁿ. That
probability falls fast: at p = 1 %, it is 37 % for 100 values and almost nothing for 1 000. The rate p
is not the one the policy asked for either. Rounding each filter up to a power of two leaves it 50 to
100 % full, so the real rate of most filters lies 10 to 60 times below the nominal one, and a block
of few distinct values has a nearly empty filter that refuses almost anything. And when every block
holds one of the values, nothing can be pruned at all, whatever p.

No fixed threshold on n can follow all of that, so the pruner counts what the filters cost against
what they save, in probes, as it asks them. A probe and a value hashed cost one, and a block pruned
earns two per row, since a scan that reads a block decodes and tests each of its rows. On an M4 Pro
a probe takes 3 ns (3.5 ns in a filter of a megabyte), a value's hash 4 ns, and a row 5 to 7 ns when a
scan tests an `IN` on an Int64 column. Each level of the tree gives the question the worth of one of
its nodes. The question stops at the level where its credit runs out and asks nothing below, and a
level no question still asks is not read. A filter answers maybe at the first value it may hold, so
the values are hashed as the probes reach them, and only a node proved absent needs them all.

The waste is then bounded by one node's worth per level, whatever n, the filters' rates and where the
values lie, and a question whose filters pay never runs out. Over 4 096 blocks of 64 rows, the rule
asks every filter up to 64 values and prunes the same blocks as asking them all. At 1 024 values and
beyond it stops within 0.3 to 0.4 ms, where asking every filter took 8.5 to 400 ms to prune nothing or
next to nothing. Counting the scan of the blocks left live, it stays within 1 % of the better of
asking always and never up to 64 values, and within 8 to 17 % of never asking beyond, which is the
price of reading the roots and one level before it gives up. Not asking a filter only leaves blocks
live, so the rows a scan returns never change.

### 4.2 `vorticity.bloom.ngram3.v1`: trigrams for text predicates

This is the same structure over every byte trigram of every value of a text or binary column.
`StartsWith`, `Contains` and `LIKE` require the trigrams of each literal run of three bytes or more
between their wildcards, and one absent trigram prunes the block. An option folds ASCII case on both
sides. A folded index still answers a case-sensitive predicate, since a value containing `Foo`
contains `foo` once folded. It is a superset index, so the predicate is always evaluated on the
survivors.

### 4.3 `vorticity.dict.probe.v1`: the dictionary is already an index

When the writer dictionary-encoded a chunk, the chunk's values child already is the exact set of its
distinct values. This kind therefore has no payload. Its entry says which chunks of the column are
dictionaries, and the pruner answers `x = v` and `x IN (…)` from those values without decoding the
codes, last in the chain since it reads the column's own bytes. A chunk only claims the blocks it
covers whole. It costs nothing to write. Reading it costs the chunk's segment, since a flat chunk is
one segment, so it pays off when the probed column is one of several (on a 1M-row table of six
columns, an absent value reads 0.073× the bytes of the scan) and breaks even on a file with a single
column. A scan probes only the chunks that hold a block the earlier structures left live among its
own rows, a lane's part of an object its part's, and reads them together, 32 MiB a round trip; each
chunk's values are looked up among the literals, sorted once, where they lie, nothing sorted per
chunk, and a chunk that is not a dictionary claims nothing.

### 4.4 `vorticity.key.index.v1`: the first key of each granule

A sorted object a dataset's job writes carries the sparse index of its key: the key of the first row of
each granule, cut to the layout's indexed prefix, and the key of its last row ([the sparse key
index](23-query-architecture.md#52-the-sparse-key-index)). The entry is on the root, one run over every
block. Its options hold, behind a version byte (1 or 2) and, for version 2, how the keys are coded, the
rows of a granule (the writer's block, 8 192 by default), the object's rows and the components a key
holds, the granules a page holds (128) and the pages; then each page's first key, coded forward against
the page before (the bytes they share as a varint, then the rest's length and bytes), where the page lies
in the payload and its XXH3-64; then the last row's key whole. The payload holds the pages: in each, every
granule's key coded forward against the one before, the first against the key the options give the page.
An object of one page keeps it in the options and writes no payload. A granule's rows hold keys from its
key to the next granule's, both included, since granules are not cut where the key changes.

A key of version 1 is the row encoding of the prefix's components, nulls last, the one the tree and the
merges compare, which pads a text to blocks of 32 bytes. Version 2 (coding 1) writes each non-empty text
and binary unpadded: its leading byte, its bytes with a zero written `01 01` and a one `01 02`, then a
zero that ends it; empty values, nulls and fixed widths as the row encoding has them. The code keeps the
order and is free of prefixes, so keys and bounds of whole values compare as row-encoded ones do. The
writer builds both and keeps the smaller, version 1 on a tie, which keys of integers alone always are; a
reader that knows neither version or coding reads the object without its index. Each reader compares in
the coding of the index it reads: a filter's bounds are coded once a question for each coding met, and a
consolidation, which compares the keys of several objects, widens them to the row encoding.

The object's table of contents names the entry and its payload, so a reader reads the options with no
open of the object, then every page in one request, and keeps them with the entry's table of contents.
A scan under a filter on the key's components reads the granules whose bounds may hold a row it keeps.
Two keys bound the rows between them: on the components they share, those values; on the next one, a
value between theirs; on the rest, anything. That box, mapped to the columns the components read, a
function's bounds through its preimage, is judged by the pruner of the summaries; a range of entries it
refutes is passed over, and any other of more than one entry is cut in eight, each judged in turn, over
the pages first, then over the granules of the pages kept. Leading components bound a range of granules
in a few judgments; a later one prunes where the components before it hold few values, as a filter on
the hour under `(service, hour)` keeps in each service the granules of its hours. An object's own key
range, from its tree key to its last key, is judged the same way before it is opened. With its texts
unpadded, the index takes 12.6 bytes a granule for the requests of the reference store and 8.2 for its
spans, where row-encoded keys took 31.9 and 19.4 *(measured, `--micro keyindex --store`)*: an object of a
gibibyte, some 3 300 granules, holds an index of some forty kilobytes. A dataset's writers build it at completion from the keys they declare,
over the object's own granules and rows. It replaces the slices of `vorticity.slices.v1`, cut at
changes of key, retired with it.

A file with a table of contents also says where its chunks lie, under the kind `vorticity.slices.chunks.v1`, on the
root. Its options hold the file's table of array encodings, and its one run has a payload region per
top-level column, in column order. A column's region holds, behind a version byte, its chunks, each
its offset, length, alignment and rows as varints. That is about ten bytes a chunk, 250 KB a column
for a day of 10⁹ rows, so the regions are read when needed rather than kept in the options every open
reads, and a read of one column fetches that column's region alone. With it a reader decodes the chunks that hold a span of rows from their own bytes, since a chunk's
segment ends with its encoding tree, and never reads the footer ([the rows of a
slice](12-index-reads.md#51-the-rows-of-a-span-without-the-footer)). An append drops it, since it
describes the file as its writer cut it.

Beside it, under the kind `vorticity.marks.v1`, on the root, a file with a table of contents keeps the
geometry of every top-level column's chunks, unless one granule holds its rows and its writer leaves the geometry out, as a dataset's appends do, since no read takes a part of such a file: a payload region per column, each chunk's encoding tree, and
where each granule starts in each of its buffers of variable length, a variant's parts and a struct's
fields among them. A read of a shredded key by its granules finds its text's starts there, in the
buffers of its range of the chunk. A read of a few granules of a chunk
needs that before it reads their bytes alone: the buffers of fixed width give a granule's range by
arithmetic, and the others by these starts ([reading a granule, not a
chunk](23-query-architecture.md#53-reading-a-granule-not-a-chunk)). The table of contents names each
column's region, which a reader fetches with the object's open when it lies in the tail the open reads,
and beside the open otherwise.

A column of more chunks than a page lays its region out in pages instead (version 2,
`Vortex/Indexes/SliceChunks.cs`): a page table, then pages of 128 entries, each 24 bytes, a chunk's
first row, offset, length and rows, little-endian. The table holds, behind the version byte, the
chunks' alignment, the entries a page and the chunks, then the XXH3-64 of each page. The columns paged
are those whose chunks start at the rows of the first one's and share one alignment, so the first row
of each page is the same for all of them, and the object's table of contents holds it once ([what a
node carries](13-dataset.md#42-what-a-node-carries)). A column cut otherwise, a variant column's
shapes, keeps version 1, as does a column of a page or fewer. A day's column held 43 946 chunks in a
region of about half a megabyte, which every read of a span and every lookup read and parsed whole:
5.9 MB of directories an object. Paged, a read of a span reads the column's page table and the pages
that hold its rows, in the round trips the whole region took, checks each page against its checksum,
and reads the entries where they lie. A lookup learns its rows from the postings, so it reads the
tables first and the pages then, one round trip more for far fewer bytes. A reader of the file alone
reads the region whole, table and pages, which its run's payload names.

### 4.5 `vorticity.variant.paths.v1`: where each shredded key of a variant lies

A writer that shreds a variant column ([90-registry.md](90-registry.md#1-array-encodings))
notes, for each key of the column's tree and in each chunk, the range of the key's buffers in the
chunk's segment, the dtype the key wears there (its typed column's, or a variant's where the key kept
values of other classes) and the key's encoding tree over those buffers alone. The writer lays a key's
buffers out together, in its tree's depth-first order, so the range is one read. The entry is on the
variant column. Its options hold the file's table of array encodings and the keys, and its one run has a
payload region per key, behind a version byte and the body's length, the body one zstd frame: the
trees of one key differ little from chunk to chunk, so a key costs 32 to 82 bytes a chunk where its
trees take 219 to 929. A reader of one key reads its region, then each chunk's range, and decodes it as
a flat layout decodes a segment whose tree is inlined, never fetching another key's bytes. A key whose
buffers do not lie together in a chunk is left out of that chunk, which is then read whole. An append
drops the entry.

### 4.6 `vorticity.variant.directory.v1`: every path a variant holds

A job that writes an object with a sparse index counts the paths of each variant column as the object's rows
are written ([shredded variants](11-write-strategy.md#10-shredded-variants)), and an append counts them too,
on another lane while its writer encodes the rows (`DatasetOptions.PathDirectoryOnAppend`, on by default:
about 0.25 µs of a processor a row of log records, a directory of about 12 KB an append of 65 536). The
object carries what it counted: for every path and class of value the rows hold there (a boolean, an
integer, a number, a text, a timestamp, an object, a list, a null, anything else), how many values, where
they lie (the typed column a shredded path keeps, the values of other classes beside it, or the
residual), and their bounds. An integer or a timestamp keeps its least and greatest, a number its least
and greatest and whether one was NaN, a boolean which of the two it saw, and a text its least and
greatest cut to the bytes a text column's zones keep, the greatest one past its cut when a longer text
shares it. Each path and class also names, a bit each, the granules of the object that hold a value of that
class there, from the spans of rows those values lie in as the rows are written: two values closer than a
granule is long share a span, so a path keeps about a span per granule at most, and no span reaches over a
granule that holds none. A directory written before 0.10.0 named the granules of the path, whatever the
class: a key some sources send as text and others as a number named every source's granules as holding
text. The entry
is on the variant column. Its one run holds one region, behind a version byte (3; version 2 kept no
value bytes, version 1 named the slices of the key) and the body's length, the body one zstd frame. The
body's head holds the object's rows, the rows of a group its entries name, whether it is partial, and,
from version 3, the bytes of the rows' values as the residual would hold them unshredded, which a job's
first pass sizes a shredded column's chunks by without reading the rows. A version 2 region still reads,
its value bytes unknown; a reader of an earlier library finds the new version unknown and, the directory
a hint, refutes nothing by it.

The directory fits the file's index budget. Over it, the paths of the residual held least are left
out first, and the directory says it is partial, after which a path's absence proves nothing.

A scan whose filter asks a path for a value reads the directories of the columns it names, one region
each, before the Bloom filters, and makes of each the entries of the filter's paths alone: the region is
decompressed into a rented buffer and its entries walked as they lie, their keys compared as bytes, where
parsing every entry made 4 MB of an hour of log records at every question. It refutes the file when a
fenced predicate asks for a path the file never holds, for a class the path never holds there, or for
values outside its bounds, under the filter's conjunctions and disjunctions. A presence asked absent, a
conversion of any class, and a negation refute nothing. A refuted file reads no block (`ScanPlan.MayMatch` is false, and `Explain`
names the step `path directory`). Otherwise it asks the same of each granule, and kills the blocks of
the granules refuted.

A question for the paths of a variant column among the rows a scan keeps (`PathsAsync`) walks the objects a count
of the same rows walks, and reads each one's directory whole, walked as it lies into a table of paths keyed by their
bytes, a string made once a path: an object the scan keeps whole answers without being opened, its counts exact.
Of one it keeps in part, the count's plan says which granules it keeps none of and which every row of; the others are
counted as a count counts them, the filter's columns alone read, a count a granule, which says which of them it keeps
whole after all, where the zone maps could not prove it. The granules then kept in part, the edges of a window, are
read again, the variant column as its shredding holds it (no row put back together: a typed column is counted a word
of 64 rows at a time by its validity, the residual walked as it lies), and the paths of their kept rows and of their
other rows counted. A path is then listed when a granule kept whole holds it or a kept row of an edge does, and its
count is the edge's kept rows plus its values outside the edges spread over the granules it lies in, exact when none
of those is outside the window. Where the granules kept in part are many, more than four and more than a quarter of
the rows kept whole, as under a filter on a column the rows are not sorted by, they are not read again: a path's
values there are taken in the share of their rows kept, and a path their rows outside the window hold can be listed.
An object without a directory, or one a question asking exact counts would estimate, has its kept rows counted
instead. `VariantPaths.Reading` says what was read.

### 4.7 `vorticity.variant.blocks.v1`: a shredded key's zone map

A writer that shreds a variant column counts, as it routes each value, the values of the top-level keys
shredded as an integer, a text or a boolean, block by block: for each block that holds a value of the
key's class, how many, and their bounds, as the path directory keeps them for the object. Those keys'
typed columns hold every value of their class, so a block with no entry holds none, and a question of
that class matches nothing there. A key shredded as a double is not counted, since a float lies beside
its typed column and `AsDouble` reads both.

The writer keeps a key's statistics where they can prune, measured on the file's own values: how much
the blocks narrow the key's range, a block without the key counting whole. A key whose every block
holds it over its whole range, as a scattered duration does, scores nothing and is dropped. Under the
index budget, which the path directories share, the keys that narrow least go first. The entry is on
the variant column, the keys and classes in its options, its run a region per key and class, behind a
version byte and the body's length, the body one zstd frame.

A scan whose filter reads one of those keys in its class (`AsInt64`, `AsString`, `AsBool`, a presence of
the class, a membership) reads its region after the zone maps and kills each live block the
statistics refute, under the filter's conjunctions and disjunctions, as a zone map kills a declared
column's (`Explain` names the step `path statistics`). An append drops the entry.

An index of the policy may also name a path. An entry then carries, beside the variant column's field,
the keys of the path and the class of its values (two fields of the entry's message that an older
reader skips, which then sees an entry on a variant column, a dtype no kind supports, and uses none).
The writer reads the path in its class at ingest, as a question reads it, and hands those values to
the entry's builder as a column of that class's dtype: `IndexPolicy.Auto` or an explicit Bloom policy
on the variant column gives each top-level key it shreds, in the class its typed column holds, a Bloom
filter judged against the bytes of that key's ranges. A filter's question of the same class probes it,
and a question of another class never does. A policy may also name one key in one class as a column
of its own, `Attributes['user'].AsString()`, which a dataset does for an identifier among the
attributes: that key's entry is then built under that policy, a Bloom filter or [hashed
postings](#57-vorticitypostingshashedv1-value-to-blocks-through-the-hash). Besides, each shredded key
read as a text or an integer says where each of its values lies, granule by granule
([4.13](#413-vorticitylocatev1-where-each-value-lies-granule-by-granule)). An object that does not
shred the key has no slot for it, and no entry.

### 4.8 `vorticity.column.sheet.v1`: what a column holds

A dataset's object with a table of contents, of a mebibyte or more, keeps a sheet of each top-level column an index
keys, an integer, a float, a string or a binary through any extension: its rows and nulls, its distinct
values, a sketch of them, its most frequent values, and a filter of its values when they repeat
([22-on-the-fly-and-synopses.md](22-on-the-fly-and-synopses.md#51-the-column-sheet)); a smaller object,
which a question reads in the request its sheets would take, keeps none. Each value is hashed
as a Bloom filter hashes it, XXH3 of its bytes as the column stores them. The distinct values are counted
exactly while there are at most 2^20 of them and estimated past that by a HyperLogLog of 2^11 registers
of six bits, 1 536 bytes, about 2.3 % of relative error, by Ertl's estimator. A column whose valid rows
hold at least four times its distinct values keeps its 128 most frequent values with their exact rows,
the most first, and a binary fuse filter of 8-bit fingerprints over the distinct hashes: about 1.125
bytes a value and a false positive in 256. A column whose values hardly repeat keeps neither, and one
that meets a new value nine rows in ten drops its counts early, its registers going on alone.

The entry is on the column, its one run a region: a version byte, the flags, the rows, the nulls and the
distinct values as varints, the registers four in three bytes, the frequent values, each its rows, its
error and its bytes, then the filter, its seed, its segments and its fingerprints. The object's table of
contents names each column's region, so that a reader fetches the sheets of the columns it asks with no
open of the object, in one request. A dataset's scan whose filter asks a column for values with an
equality or a set reads the sheets of each object of a megabyte or more before it, sixteen objects side by
side, and passes over an object whose filter lacks every value asked, under the filter's conjunctions and
disjunctions (`DatasetScanCounters.ObjectsRefutedBySheets`). Writing the sheets costs 5.6 to 5.9 ns a
column a row on the design's requests, eleven columns, one thread (`vortex-queries --micro sheets`).

### 4.9 `vorticity.column.counts.v1`: a column's counts

The same objects keep, for each top-level column whose sheet counts its values and whose values repeat,
its counts: for each value, for its nulls, and for the values its budget left out together, an entry over
the whole object that holds the rows of that value and, for each measure column, their values, their
exact sum, their least and their greatest, in the words the engine's states take
([22-on-the-fly-and-synopses.md](22-on-the-fly-and-synopses.md#52-the-counts-of-a-column-and-their-rollups)).
The measures are the top-level integer and float columns of more than 64 values; a number column of 64
values or fewer, a status or a code, is counted as a column and carried by no other. A column whose
distinct values pass a quarter of its valid rows keeps no counts, nor one whose sheet gave its counts up.

The budget is absolute: 2^20 entries a column, fewer for a table of many number columns, whose states
take at most 128 MiB a column while the object is written. Past it, the values whose rows are fewest so
far are left out, their entries merged into the entry of the values left out, exact, and a value
left out stays out, so that a value kept is counted from its first row.

The entry is on the column, its one run a region the object's table of contents names: a header, the
measures, whether the entries have sketches and the wide columns whose registers they keep (section
4.10), a directory of chunks of about 16 KB, each naming its first value and its first entry, with the
XXH3 of its bytes, then the header's own XXH3, then the chunks (version 2). The nulls come first, then
the values left out, then the values in the order of their bytes, each one's entry after it, or, in a
rollup's counts kept by bucket, its entry for each bucket its rows lie in: an entry's rows and each
measure's states as varints, a float sum as its three bins, the values it skipped, its top and its high
part, and a float's extremes as their eight bytes. A reader refuses groups out of that order, which it
searches a value in, and one that wants a few values reads the header, then their chunks, each checked
against its sum. Entries of two objects of the same value merge word for word, which is how a rollup's
are summed ([rollups](15-compaction.md#rollups)). The sheets and the counts of
an object lie right after its data, where no read of the structures a scan reads together bridges them.
On the design's requests, two measures one of them a float, an entry takes 52 to 61 bytes, and the counts
cost the writer 9.4 to 12.0 ns a counted column a row, one thread (`vortex-queries --micro counts`).

### 4.10 `vorticity.column.sketches.v1`: the sketches of a column's counts

The sketches of a column's counts lie in a region of their own, right after the counts, which the table
of contents names beside them: a question of counts, sums and extremes reads the counts alone, and one of
quantiles both, side by side in one request. The region holds, for each entry of the counts in their
order, a quantile sketch of each measure, then the registers of each wide column, each its length first,
0 for none: a version byte, the entries and what each keeps, a directory of chunks of about 16 KB, each
naming its first entry, then the chunks. On the design's requests, Service's counts take 136 KB and their
sketches 2.4 MB, which a count by service no longer reads.

A column whose values hold 256 rows each on average keeps, for each entry, a quantile sketch of each measure: the engine's log-linear grid at 1 % of relative error, which a quantile asked with no error takes, its buckets as the engine merges them. A sketch of about a kibibyte then costs some four bytes a row at most, whatever the object's size. Sketches of two objects merge bucket by bucket into the sketch of their rows together. A sketch of a measure spanning 3.7 decades fills some 790 buckets: an entry's two sketched measures take 1 to 3.4 KB on the design's requests, and the sketches cost the writer some 12 to 18 ns more a sketched column a row.

A column whose values hold 2 048 rows each on average, of 8 192 values at most, keeps, for each entry, the distinct values of every wide column as well: a text column of more than 1 000 values that repeat. They are a HyperLogLog of 2^11 registers of six bits over the hashes of the wide column's values in the entry's rows, the sheet's, written as the set registers while few are, packed past them, after the entry's quantile sketches. An identifier, whose values hardly repeat, is no wide column: its distinct values in an entry are the entry's rows. Registers of two objects merge register by register. The sheet of a wide column hashes each row of a batch for them, and the columns of few values raise their entries' registers once the whole batch is in.

Both are decided once the object is written, from its rows and its values, but the writer of an object whose rows it knows settles them as soon as they are certain: a compaction knows the rows of its inputs, and an append that sorts its rows by a key or a partition knows them too. Values only grow and the rows are bounded, so a column past the bound's rows over 256 values builds no more sketches, and one past them over 2 048 builds no more registers, the end of the object keeping neither. Without that bound a column built registers for up to 8 192 values, 16 MiB a wide column, in blocks that double. A consolidation of 3 305 small objects into one of 13 234 rows held 1.3 GB of registers for its 39 pairs of a column and a wide column, all dropped at its end, and peaked at 1.9 GB. Its writer now builds none, and the job peaks at 590 MB.

Every column of few values has a sketch of every number for each of its values, so what they weigh grows as the columns times the numbers, whatever the rows. Three limits hold them. The counts of a column carry the first 64 number columns of the schema. The counts of an object take a quarter of its data at most, and the sketches with the registers as much, a mebibyte whatever its data: the lightest columns keep theirs first, and a question of another reads the rows. And they are counted in the writer's memory: a column the memory has no room for builds no more sketches, and past 128 columns no more counts. A table of 60 columns, 77 MB of data in 800 000 rows, was written with 437 MB of them, by a job that held 4 GB.

### 4.10.1 `vorticity.path.counts.v1`: the paths of a list, by emitter

An object a dataset's job writes keeps, for each list column its handle declares (`DatasetOptions.ListPaths`), the
tree of its rows' paths by emitter: for each value of the columns that name an emitter, a service and a type of
profile say, the tree of the prefixes of its rows' lists from one end, each node with the rows that end at it,
the rows of its descendants left out, its others, and the exact sums of each declared measure over both. A
node's total is not kept: it is its own rows, its others and its kept children's totals, which a reader adds up
from the leaves. It is the one synopsis that crosses columns: the emitter's columns are declared with the list,
because a stack is a path only within one program.

The writer folds every row into the tree of its emitter as the object's rows are taken, a prefix table under its
account, an emitter's own node at depth one. A row takes up the previous row's path as far as their elements agree,
two views equal before any byte is compared, and each level's rows are written to its node once the path leaves it,
so a stack met again costs its comparisons alone. An emitter whose tree would pass `MostNodes`, 16 384 by default,
gives it up for the object: its rows are no longer folded, and the region names it as an emitter of no tree. The
stacks of a source that samples events hardly repeat, its tree is about as large as its rows, and its objects are
read as rows; a source whose stacks repeat keeps its trees whole. A table refused by the writer's account gives the
region up. The region's format keeps a node's others and an emitter's completeness for trees that leave nodes out,
which a bounded answer will write; this writer leaves none out.

The entry is on the first list, its one run the region: a version byte, the emitter's, the lists' and the measures'
columns, the end, a share kept for pruned trees, 0, the distinct elements of every node once, each element the validity, length and bytes
of each list's element of one rank; then the emitters sorted by their keys, each its key, whether it is complete,
its nodes and the bytes of its block; then the blocks, a node each its parent's rank and its element's number, its
ending rows and sums, its others' rows and sums, rows as varints and sums as zigzag varints of 128 bits. The
directory's checksum covers it.

A group by prefixes reads it in place of an object's rows when the filter fixes the emitter by an equality on each
of its columns, the object's summaries prove the rest of the filter true over its every row, no delete marked it,
and its tree of the emitter is complete; an object whose region does not name the emitter holds none of its rows,
and answers with nothing. Every other object is read as rows, so the answer is exact. The reader reads the object's
index directory, its entries on the list alone, then the region, two requests, kept by the handle's memo.

A rollup sums its children's trees as it sums their counts, with no row read ([rollups](15-compaction.md#rollups)): the
paths of each list the handle that rolls up declares, kept when every child keeps them, each emitter's trees folded into
one by their paths, an emitter whose tree a child gave up, or whose summed tree passes 16 384 nodes, named with no
tree. Its entry names the region by the list's first column (`RollupEntry.Paths`, a field an earlier reader skips). A
question takes the rollups first, the highest rank first, none covering another's objects, under the rules an object
answers by, the rollup's summaries in place of the object's; the walk of the objects then passes over those a rollup
covers. A commit that changes an object takes away the rollups that cover it, so a rollup's trees are always its
objects'. The trees'
bytes follow the distinct paths of an object, not its rows: stacks that repeat, an allocation profile's, make a tree
a small fraction of the rows it answers for.

### 4.11 `vorticity.granule.stats.v1`: a column over the granules

An object a dataset's job writes with a table of contents keeps, for each top-level column with a sheet,
the column's statistics over its granules: the writer's blocks, 8 192 rows by default, which are also the
zones of its zone maps and the places of its sparse index, so that one granule serves every structure.
A granule is a range of rows, never cut where the key changes. The statistics are built as the column is
written, right after its sheet and counts, from the values the sheet numbers; the object's table of
contents names their region, so a reader fetches them with no open of the object. They replace the
statistics over blocks cut on the key's prefix, `vorticity.block.stats.v1`, retired with its name.

The region holds a version, the count of granules and the parts it holds, then a section a part, so that a
part given up midway is dropped whole:

- **rows:** each granule's rows and nulls;
- **values:** each granule's count of distinct values, then, for a granule of at most 256 of them, their
  numbers ascending, as the gaps between them, and past one value each one's rows. A number names a value
  in the region's own dictionary, which follows the sections, each value its length then its bytes. The
  part holds while the column's sheet numbers every row and keeps every value's bytes;
- **a measure:** for a number column the counts carry as a measure, each granule's count of values, the
  words of its exact sum, an `Int128` or a float's wide sum, its least and its greatest, as the counts
  keep a measure's states. An integer under an extension, an instant or a date, which the counts do not
  carry, is a measure of its own granules too: its extremes say which group of a function of it, a
  truncation, a granule falls in whole.

A column that keeps neither part keeps no region: an identifier, whose values hardly repeat. A granule
whose columns of a question hold one value each answers that question for its rows from these alone,
and a granule where one column varies gives the count of each of its values under a question of counts
([22-on-the-fly-and-synopses.md](22-on-the-fly-and-synopses.md)). On three million requests of the
design over four hours, 367 granules, the statistics and the locates of every column cost 19.1 ns a row
on one thread, and the statistics took 1 307.7 bytes a granule, most of them the values listed by the
columns of many values, the endpoints 677 and the hosts 423 *(measured, `--micro granules`)*.

Each key of a variant that a job shreds, top-level or nested in its objects (`Attributes['http']['status']`),
read as an integer or a text, keeps a region of the same kind, built from the sheet its locate numbers its values by ([4.13](#413-vorticitylocatev1-where-each-value-lies-granule-by-granule)),
the rows that hold no value of that class counted as its nulls; the table of contents names it by the
variant column, the key and the class, beside the rows of its granules of one value, a nested key by the
keys it steps through joined by U+001F, as its locate and its Bloom filter are. A key whose granules
list no values keeps its rows and nulls alone, where a column would keep nothing: no summary of the
object says which rows hold no value of a key, and a filter that leaves a value of the key out needs
them. A double and a boolean keep none, nor a path through a list. A nested key keeps no zone map by block
([4.7](#47-vorticityvariantblocksv1-a-shredded-keys-zone-map)): its statistics over the granules judge it.

### 4.12 `vorticity.granule.histograms.v1`: a measure's histograms over the granules

For each measure a question's plan reads, the object keeps, apart from its statistics so that a sum never
reads them, each granule's values in a log-linear sketch of six mantissa bits: within 1/129, about
0.77 %, of any value of a bucket, the grid a quantile asks by default. A quantile or a distribution over
the granules a question answers merges their sketches. The durations of the design's requests keep
575 bytes a granule, 0.35 % of the table, where three bits kept 112 *(calculated, `--micro
histograms`)*; an object written at three bits answers the coarser quantiles alone. The region holds a version, the count of granules and the bits of the grid, then each
granule's sketch, its length then its bytes, as the engine's quantile sketch encodes it; a reader takes
them back into one array, each granule's sketch a slice of it.

### 4.13 `vorticity.locate.v1`: where each value lies, granule by granule

For each column whose sheet numbers its values, the column's values in the order of their bytes, each
with the granules it lies in. A filter on a value, a set of them or a prefix reads the granules of its
values alone, whatever column it is on and wherever the key puts them: the key's first, or one that
depends on it, an endpoint under its service. A value that lies in more than three granules in four lies
*everywhere* and lists none, since its granules would spare a reader nothing. While the column is
written, a value met in a granule is a pair of eight bytes; a column whose values make more than 256
pairs a granule on average is no column a filter skips granules by, and gives its index up. Each
shredded key of a variant column read as a text or an integer keeps its own, its values numbered in a
sheet of its own, under the same rules; the table of contents names it by variant column, key and
class. It replaces the ranges of `vorticity.column.where.v1`, retired with its name.

The region holds a version, the file's rows, the rows of a granule and the count of values, then each
value: the bytes it shares with the value before it, a count, and the rest, its length first; then its
granules, their count shifted past two bits that say how they are given: everywhere, a list of the gaps
from the one before, or a map of a bit a granule, the shorter of the two. On the requests of section
4.11, the locates took 209.4 KB, 570.6 bytes a granule. A consolidated partition's index carries the
locates of its objects' columns, so that a question on a value over a window of days reads one page of
it a day ([13-dataset.md](13-dataset.md#44-the-index-of-a-consolidated-partition)).

### 4.14 The file-level filter

The root of each run's tree filters the whole run. A scan's plan reads the roots along with the file
statistics and the path directories, and `ScanPlan.MayMatch` is false when any of them proves the scan empty. `VortexFile.MayMatch`
answers from the statistics alone, without a read, for an engine that prunes many files before
opening any. An append does not extend a tree, since filters of different sizes do not merge.
Instead it adds a tree for its own blocks.

## 5. Locating indexes

### 5.1 `vorticity.postings.blocks.v1`: value to blocks

A run holds the distinct values of its range, sorted, and for each one the blocks it occurs in, as
three arrays (`keys`, `offsets` and `blocks`) compressed like data. A lookup locates `v` in the keys,
where the run's segment table skips straight to the one segment that can hold it, and keeps exactly
the blocks listed. It is `Exact` at block granularity: a kept block holds the value, though not in
every row. The keys alone serve a walk of distinct values (see [sources of
order](12-index-reads.md#2-sources-of-order)).

### 5.2 `vorticity.sorted.runs.v1`: value to rows, exact

A run holds its range's keys sorted, with a row position per entry (a `u32` relative to the run's
first row, or a `u64` when a run spans 2³² rows or more). It answers `x = v`, `x IN (…)` and ranges
exactly, so a scan takes its rows as a selection and does not evaluate the predicate again. It is
also the key source of a cursor and of key-ordered delivery ([12-index-reads.md](12-index-reads.md)).
Keys follow the total order described in [key order per
dtype](12-index-reads.md#34-key-order-per-dtype). The run is built by sorting each chunk's distinct
keys, counting-sorting its rows by rank, and k-way merging the chunk runs, so memory is one chunk plus
the merge's buffers, never the whole column. The entries of one key hold their rows ascending, which
the counting sort and the merge in chunk order give, and which a reader may rely on: the blocks a key
lies in are marked by a search for each next block's first row, not a division a row, and a run whose
rows are seen to go back from one block to the next is refused as malformed.

An `IN` is answered by walking the run and the filter's sorted values together, as two sorted lists
are merged, in this run and in a postings run alike. A value past the segment at hand is reached by
steps to the next segments while they cost less than a descent of the segment table, which compares
about log₂ of the segments, and by a descent past that, so values thick in the run cost a step each
and values far apart a descent each. A table in pages is only descended, since a step could read a
page no value needs. Each segment read is then matched against the values of its own range, by a
search per value or a walk of its entries, whichever compares less. What the filter asks of the
column, its values encoded in the column's layout and sorted in the run's order, is prepared once per
filter and kept with it, so the objects of a dataset share it. Over a run of 4.2 million entries,
4 096 values take 3.3 ms instead of 17.1 ms, and 65 536 values 12.4 ms instead of 36.5 ms, with
128 KiB allocated instead of 17 MiB.

### 5.3 `vorticity.postings.ngram3.v1`: trigrams to blocks

This is the [postings index](#51-vorticitypostingsblocksv1-value-to-blocks) with the trigrams of a
text column as keys, typed `binary` since a trigram may cut a UTF-8 character. It is the locating
form of the [trigram filter](#42-vorticitybloomngram3v1-trigrams-for-text-predicates), larger than
the filter and exact at block granularity for the conjunction of a pattern's trigrams.

### 5.4 Composite keys, through the row encoding

A sorted run over `(a, b, …)` keys each row by the row encoding of the tuple
([06-row-encoding.md](06-row-encoding.md)): bytes whose `memcmp` order is the tuple order, so a
prefix on the leading columns is a range. The entry keeps the kind, leaves its column path empty, and
lists its key columns in its options together with the name of the encoding its bytes follow
(`vortex-row 0.86.1 …`), since that format is experimental upstream. The core ships no encoder.
`IndexPolicy.ForKey(columns, kind, encoder)` takes an `IKeyEncoder`, and the row-encoding package's
`RowKeyEncoder` is one. A tuple holding a null produces no entry.

### 5.5 Considered and not built

- Hash to rows: sorted runs whose keys are 64-bit hashes. They are smaller than sorted keys only on
  incompressible keys, where a Bloom filter is three times smaller again for the equality they would
  answer. Where keys have structure, the sorted keys compress below the hashes and stay exact.
  Measured on four key shapes, it was never the best answer. Lookups on long incompressible keys
  reopened the question, and [hashed postings](#57-vorticitypostingshashedv1-value-to-blocks-through-the-hash)
  answer it with hashes cut to what the pairs need, kept as gaps, and blocks rather than rows.
- A Bloom filter over column pairs. A tuple's cardinality is the product of its columns', which is
  exactly the regime where filters cost more than they save, and a composite sorted run answers the
  same question exactly.

### 5.6 The kinds of persisted states

The aggregates a dataset keeps past a scan, for runs and for its tables, are kinds of their
own, each a version in its name ([states](16-queries.md#57-states-kept-past-a-scan)). A state is
integers on every machine, stored as columns of 64-bit integers that hold its words as the engine
keeps them, so a state read back is the same bits and merges as the engine merges, in any order:

| kind | the state | its columns |
|---|---|---|
| `vorticity.state.count.v1` | a count | `count` |
| `vorticity.state.sum.int128.v1` | an exact sum of integers | `low`, `high` |
| `vorticity.state.sum.int320.v1` | an exact sum of unscaled decimals | `l0` to `l4`, least significant first |
| `vorticity.state.sum.indexed.v1` | an exact float sum and its count | `m0`, `m1`, `m2` (the three bins), `meta` (count, top bin, infinities met), `high` (the bins' high parts, the epochs settled) |
| `vorticity.state.min.v1`, `vorticity.state.max.v1` | an extreme | a column of the value's own type, null where there is none |

A kind's layout never changes under its name. A reader meeting a version it does not know ignores the
state and works from the rows, as with any index. Fixed vectors pin the words of three float sums, so
that the CI's x64 runs hold the bits arm64 computed.

### 5.7 `vorticity.postings.hashed.v1`: value to blocks, through the hash

This kind answers `x = v` and `x IN (…)` on a column of long, rare values, an identifier above all, at
a fraction of a sorted run's bytes. A sorted run of request ids of 32 hexadecimal digits takes about
19.5 bytes a row: the key, which no encoding shrinks much, and the row. Hashed postings take about 2.8.

Each value is hashed with XXH3-64 over its bytes in the column's key layout, the same bytes a Bloom
filter hashes, and the run holds every distinct (hash, block) pair once, sorted by hash. A run keeps of
each hash only its top bits, as many as number its pairs plus ten: 32 bits for 4 million pairs, 43
for 2³³. The run's entry count, in the directory, says how many, so no option carries it. A segment
holds about 16 384 pairs, cut at the end of a hash, as two arrays compressed like data. The first
holds the gaps between consecutive cut hashes, the first gap 0 since the segment's first hash is its
lower bound. The gaps average about 2¹⁰ whatever the run's size, so they pack into about 13 bits. The
second array holds each pair's block, counted from the run's first. The segments' bounds are full
hashes, so the run's table, inline or in fence pages, finds a probe's segment as it finds a key's in
any locating run.

A probe hashes its literal, reads the one segment whose bounds hold the hash, sums the gaps from the
lower bound until it reaches the literal's cut hash, and keeps the blocks of the pairs found there. A
value the run lacks meets another value's cut hash about once in a thousand probes, which keeps a block
live for nothing. The kind is therefore a superset at block granularity, as a Bloom filter is, and
never exact.

Measured on four million identifiers in blocks of 8 192 rows (`--micro needles`), each index's bytes
from the write report and a probe's from one segment decoded and searched:

| identifier | sorted run | hashed postings | read by a probe | a probe |
|---|---|---|---|---|
| 32 hex digits, one a row | 19.46 B/row | 2.78 B/row | 44 KiB instead of 1 246 KiB | 4.7 µs instead of 1 246 µs |
| 16 hex digits, one a row | 11.50 B/row | 2.78 B/row | 44 KiB instead of 736 KiB | 4.9 µs instead of 717 µs |
| 32 hex digits, ten rows each | 4.96 B/row | 2.00 B/row | 34 KiB instead of 317 KiB | 7.4 µs instead of 63 µs |

At the design's scale an identifier costs more, its block numbers wider: a day of 4.32 × 10⁹ requests
writes 4.17 bytes a row of hashed postings for its request id, 18.0 GB, whether the ids follow the
rows' order or not, a segment of about 16 384 pairs taking 68.5 KB ([what an identifier
costs](../guide/indexes.md)).

The block numbers take what the run's blocks need, 9 bits here and 19 in an object of 2³² rows, where
a pair weighs about 4 bytes. Two probes in a thousand for values the column lacks answered a block.

A dataset's identifiers place their values at units of granules rather than at blocks: by default a unit
that holds about a mebibyte of the identifier's values, from the width of its type, or the granule
itself for a dataset whose questions are mostly lookups (`DatasetOptions.IdentifierLocation`); the
entry's block length says the unit. A lookup reads the identifier's units, then the other columns at the
rows it kept. Once a partition is consolidated, its objects' postings go to the partition's index instead
([13-dataset.md](13-dataset.md#44-the-index-of-a-consolidated-partition)), where a unique identifier
takes 2.25 bytes a row, its hashes cut as an object's are and packed at their bits.

### 5.8 `vorticity.postings.tokens.v1`: words to blocks

A text column searched by its words, a log's message, keeps postings of its tokens: each a maximal run of
ASCII letters and digits and of non-ASCII bytes, so that a word of UTF-8 stays whole, cut to its first 64
bytes and folded to ASCII lower case when its options say so, in the format of the postings of section
5.1. `HasToken(word)`, and a filter whose every match must hold a word, read the blocks of the word alone;
the same words are what the predicate requires of a value before the index may rule its block out. A
rare word, one line in 40 000 of 120 000 log lines, read 1 block of 18 with the postings, where a search
of the column decoded all 18 *(measured, `DatasetTokenPostingsTests`)*.

A filter also asks for pieces of words: `Contains("adlock")`, or `Contains("cache dead")`, whose first word ends
there and whose second begins there. The index lists its words in order, so a piece is looked for among them, and the
blocks left are those of the words that hold it. A piece that begins its word is a range of the list; any other is
looked for in all of it, a megabyte of words at a time on the scan's lanes, and the lists of blocks are read for the
segments that hold one alone. Three rules keep that from costing more than it saves:

- a piece of fewer than three bytes is not looked for: some word of nearly every block holds it;
- a run whose blocks others left fewer than one in eight of is not gone over;
- the search ends as soon as each piece may be in every block left.

A word cut to its first 64 bytes may hold any piece, but where it begins. On two million log lines, each with an
identifier of its own, the case that makes the longest list, a piece found in five lines took 48 ms on one core, and 121
without the index; on sixteen, 10 and 11. A piece of a frequent word costs the search besides the scan: 19 ms on
sixteen cores, and 12 without the index.

An append adds the kind's runs and never reads old ones back to merge them. A run keeps only the bits
of its hashes its own pairs need, which a larger run cannot extend, so the runs are listed as they
are, as a Bloom filter's are, and a probe reads one segment per run.

## 6. The policy

`VortexWriteOptions.Indexes` is an `IndexPolicy`, `None` by default, so a file written with the
defaults carries no index. A caller names indexes by column path, nested paths included
(`IndexPolicy.None.Bloom("id").SortedRuns("ts")`), or starts from `IndexPolicy.Auto`
(`Vortex/Indexes/IndexPolicy.cs`, [indexes.md](../guide/indexes.md)).

`Auto` records the dictionary probe wherever it applies, since it is free, and starts a Bloom filter
on every top-level column. It gives a filter up, whole and with its reason, at the earliest fact that
condemns it, and always before its payload is written, so an abandoned index leaves no byte behind:

- the column's first block climbs, so the zone map already prunes it
- its filters would pass 2 % of the column's raw bytes, checked at every block, or 2 % of its written
  bytes, checked at every chunk
- a full first node holds fewer distinct values than the floor, or its first four blocks hold one and
  the same set, so every filter would say "maybe" for every value
- its first node holds more values than a filter of `max_blocks` can, which is where a sorted run is
  the right structure

The hash per row is the whole cost of a live filter, which is why the verdicts come early. With them,
`Auto` adds 0.6 % to the write of a million-row table of six columns. Postings and sorted runs cost a
key table per row and are never chosen by `Auto`.

The file budget, `IndexPolicy.WithBudgetPerMille`, is 100 by default, meaning indexes may add a tenth
of the data's bytes. It is judged before payloads are written, once the data passes 1 MiB, and drops
optional indexes first. An index whose payloads are already written is kept rather than left as dead
bytes.

A required index (`required: true`) is never dropped by the budget to make room. If it cannot be
built, because its builder gave it up or the required indexes alone exceed the budget,
`CompleteAsync` throws a `VortexException` naming it and the reason before the file's tail is
written. The flag is stored in the directory, so an append that reuses the policy keeps it. A
dataset's declared identifiers (`DatasetOptions.Identifiers`) are such indexes: required [hashed
postings](#57-vorticitypostingshashedv1-value-to-blocks-through-the-hash) on each, in every object it
writes, appends and jobs alike, exempt from the budget, kept even when they alone pass it and reported
with what they cost, since a lookup reads them in place of the object's rows. A Bloom filter is never tried
on one, since a tree of filters loses its upper nodes past what one filter holds, which the values of
an identifier always pass. An identifier may be a key of a variant column read as a string or an
integer, `Attributes['user'].AsString()`: a job then shreds that key wherever a row holds one of that
class, whatever its bytes say, and indexes it as a column. An append shreds nothing, so its objects
carry no index on such a key.

The `WriteReport` names every index built, with its bytes, and every index abandoned, with its
reason.

## 7. Building, appending, and indexing after the fact

The builders are fed by the writer's pass over each block. A Bloom builder hashes its rows into an
exact set per block and per open node, and a key builder keeps its own table of the chunk's keys and
their positions. Filter runs are written between chunks as their nodes close, then the merged key
runs, fence pages and upper tree levels after the last chunk, before the zone maps, and the directory
last. Nothing is buffered across chunks except the open nodes and the spilled chunk runs, which go to
pooled memory and then to a scratch file.

Hashed postings keep no run a chunk. Each value's hash is noted once a block, told apart by a table of
the block's hashes, and appended to the bucket of its top bits, a bucket for about four million pairs
of the file's row bound, up to 1 024; a bucket's full pages go to the scratch at each chunk's close.
After the last chunk the buckets are sorted one at a time, in the hashes' order, stably on the bits
under the bucket's, so a hash's blocks keep their order, and fed to the runs the merge of chunk runs
would have made: the same pairs, the same segments. An identifier of a day of the design's requests,
4.3 × 10⁹ pairs, then takes two passes over its pairs, where its runs of 33 000 pairs a chunk, 130 000
of them, took a k-way merge in passes of 64. A bucket past twice its aim, as every bucket of a file
written with no bound on its rows is, is first cut again by the next bits of its hashes, up to ten, its
pages read back in their order, and each part sorted alone: a file of 10⁷ random integers and no
bound ends allocating 225 MB where sorting its one bucket whole took 404, and holding 199 MB of
working set more where it held 370, measured by a probe; `HashedBucketsTests` holds the parts to a
stable sort of every pair.

When appending (see [appending to a file](11-write-strategy.md#38-appending-to-a-file)), runs that end
before the append's first block are kept and listed again next to the new ones, a run reaching into a
reopened chunk is dropped and rebuilt, and once an entry has more than four runs they are merged.

A file that already exists can be indexed without touching a data byte:

- In place, on a file system: `VortexFileIndexer.AppendIndexesAsync(path, policy)` reads the file,
  builds the runs, and appends them with a new directory, footer and postscript over the same data.
  The old file is a byte prefix of the new one.
- Outside the file, on a store that cannot append: `VortexFileIndexer.BuildFragmentAsync(file,
  policy, rows?)` returns an `IndexFragment`, a container of runs and a directory over a range of
  blocks, which a caller keeps where it likes and passes back at open through
  `VortexOpenOptions.IndexFragments`. A fragment is bound to the file's identity, or to the store's
  token for a file written without one, using bytes the open reads anyway. A content hash is also
  recorded, and only checked offline by `VortexFile.VerifyIndexesAsync` (`vxdump --fragment P
  --verify`). Fragments add entries next to the file's own, and an entry with the same identity joins
  its runs when their blocks are disjoint. In a dataset, fragments live in commit objects (see
  [fragments](13-dataset.md#64-fragments-in-commit-objects-transient)).

A dataset is indexed after the fact by `VortexDataset.IndexAsync(policy)`, which gives the indexes to
the dataset before it gives them to the objects. Its first commit adds them to the policy the
dataset's commits carry, in the bytes a directory stores a policy in, and from that version on every
write and every compaction builds them into the objects it writes, whatever its own options say. Its
budget spares them as it spares a dataset's identifiers, since they were asked for by name, but
they are not required: a block of too few distinct values still leaves its filter out. The order
matters: a compaction rewrites the objects it merges, and one that did not know the indexes
would write its output without them and drop the fragments of its inputs, so an indexing that ran
before the dataset knew the indexes could be undone by any compaction. The indexing then gives each
object that lacks one of the indexes a fragment, a batch of objects per commit, and walks the objects
again until a walk finds nothing to index, which is how it finds an object written by a compaction
planned before its first commit.

`IndexAsync(IndexPolicy.Auto)` commits `Auto` as the default of the dataset's policy, which takes the
place of none when two policies join. Every column a writer meets that no override names then takes
`Auto`'s indexes, those schema evolution adds after the policy included, and every key a job shreds
from a variant column takes `Auto`'s Bloom filter in its class. The budget weighs them, since no
column asked for them by name. The objects already written take them as compaction rewrites them:
the walk gives fragments only to the columns a policy names.

A key source needs complete coverage. A pruner uses whatever blocks the runs cover and leaves the
others live, but a cursor over partial runs would miss keys, so a key source refuses an entry whose
runs do not cover every block, and names the blocks it has.

## 8. Compatibility, and the road upstream

| reader | a file with an index directory |
|---|---|
| Rust 0.86.1, strict or permissive session | opens, scans and prunes with the zone maps, and never fetches the entry |
| an earlier Vorticity | the same: the key is listed but never fetched |
| this Vorticity | uses the index, and ignores an entry that fails a check ([the directory and the runs](#3-the-directory-and-the-runs)) |

The file stays a pure core-edition file. Every array in it, index runs included, carries an id of the
target edition, and the kinds are versioned strings inside the directory, which no edition needs to
know. When upstream freezes a Bloom aggregate in an edition, a file targeting it may also carry
filters in the zone map, under upstream's id and bytes. When `vortex.indexed` freezes, a locating
index becomes its auxiliary child, with the runs as the same arrays and the directory entry as its
metadata. Neither migration changes a payload byte.

## 9. How it is tested

- Rust reads it. The cross-check writes the whole corpus under rotating policies (every kind, filters
  at three resolutions, runs cut into small segments, appends, indexing after the fact, a dataset's
  compacted objects), and a strict Rust reader compares every value.
- Equivalence: every supported predicate, with indexes on and off, on a file written once and on the
  same rows appended in two, three and eleven pieces, returns the same rows.
- Lying indexes: a zeroed filter with its framing kept is caught by its checksum and drops no row,
  and torn fence pages, tree nodes and regions claim nothing (`LyingIndexTests`, `BloomTreeTests`,
  `FenceTreeTests`).
- Bit-exactness: 66 filters against Rust's `BloomPartial`, and 26 against Parquet's `Sbbf`.
- Allocation: a ceiling per kind on the write (`IndexAllocationTests`).

The upstream designs this follows are the Bloom aggregate (vortex PR #9398, marked unstable in
#9753), the skip-index interface (#9413), the skipping and locating index epics (#8900, #8948,
#9024), and multi-resolution zone maps (#7939). Parquet's `BloomFilter.md` describes the filter, and
O'Neil et al., *The log-structured merge-tree*, 1996, the runs.
