# Component registry

Every component of the format (array encodings, layouts, extension dtypes, zone-map aggregates), with
the edition that introduced it, whether this library reads and writes it, and how a take is served.
The newest frozen edition is `core2026.08.3`, read by Vortex Rust 0.85.0 and later, and the
read-forever floor is `core2025.05.0`, Vortex 0.36.0. The edition records are vendored in
[spec/editions](../../spec/editions).

## 1. Array encodings

37 ids have a decoder (`src/Vorticity/Vortex/Arrays/Decoders`). The take column says how a take of a few
rows is served. Selective decoders implement `DecodeSelected` and decode only the rows asked for, or
only the frames or chunks that hold them, while the others decode the chunk once per scan and gather.

| id | role | edition | written | take |
|---|---|---|---|---|
| `vortex.null` | all-null | `core2025.05.0` | yes | gather |
| `vortex.bool` | bit-packed booleans, with a bit offset under 8 | `core2025.05.0` | yes | gather |
| `vortex.primitive` | a fixed-width buffer, the plain form of numbers | `core2025.05.0` | yes | gather |
| `vortex.decimal` | the plain form of decimals | `core2025.05.0` | yes | selective |
| `vortex.varbinview` | 16-byte views, Arrow's string view, the plain form of text | `core2025.05.0` | yes | gather |
| `vortex.varbin` | offsets and bytes, Arrow's string | `core2025.05.0` | yes, when smaller than views | selective |
| `vortex.struct` | a child per field | `core2025.05.0` | yes | per field |
| `vortex.list` | Arrow's list, with offsets | `core2025.05.0` | yes, for lists whose rows abut, one offset per row | selective: the elements the rows name, when the elements select; the offsets decoded whole once per chunk when they do not |
| `vortex.listview` | offsets and sizes, the plain form of lists | `core2025.10.0` | yes, for lists whose rows do not abut, and for a map's entries | selective: the elements the rows name, their ranges sorted and joined, when the elements select; the offsets and sizes decoded whole once per chunk when they do not |
| `vortex.fixed_size_list` | a fixed-size list | `core2025.10.0` | yes | selective: the elements the rows name, as many a row as the size, when the elements select |
| `vortex.map` | a list view of key-value structs under the map dtype | `core2026.08.2` | yes | gather |
| `vortex.ext` | an extension's storage | `core2025.05.0` | yes | its storage's |
| `vortex.chunked` | a concatenation | `core2025.05.0` | no, since chunks are a layout here | per chunk |
| `vortex.constant` | one value repeated | `core2025.05.0` | yes, for a chunk of one value or of nulls only, whatever its dtype | selective |
| `vortex.masked` | a validity applied to a child | `core2025.10.0` | no | gather |
| `fastlanes.bitpacked` | bit-packing in 1 024-value transposed blocks, with patches | `core2025.05.0` | yes | selective, through the inverse transposition |
| `fastlanes.for` | frame of reference over bit-packing | `core2025.05.0` | yes | selective |
| `fastlanes.rle` | run-length in FastLanes blocks | `core2025.10.0` | no. Without `fastlanes.delta`, which no core edition carries, its per-row indices cost more than run-end's ends at every run length | gather |
| `fastlanes.delta` | per-lane deltas | no core edition: a `preview` one since Vortex 0.95.0, before it only written with edition enforcement off | no | gather |
| `vortex.zigzag` | signed integers made non-negative | `core2025.05.0` | yes | selective |
| `vortex.sequence` | `base + i × step` | `core2025.06.0` | yes | selective |
| `vortex.runend` | run ends and values | `core2025.05.0` | yes | selective, by a binary search in the ends |
| `vortex.dict` | codes and values | `core2025.05.0` | yes | selective, on the codes |
| `vortex.sparse` | a fill value and patches | `core2025.05.0` | yes, with a null fill, for a chunk dominated by nulls when their runs would cost more | selective |
| `vortex.bytebool` | a byte per boolean | `core2025.05.0` | no | gather |
| `vortex.alp` | adaptive lossless floating point: decimals scaled to integers, with patches | `core2025.05.0` | yes | selective |
| `vortex.alprd` | ALP for real doubles: high bits into a small dictionary | `core2025.05.0` | yes | selective |
| `vortex.fsst` | a static symbol table, 255 codes and an escape | `core2025.05.0` | yes | selective, through each row's code offsets |
| `vortex.onpair` | a pair-merging dictionary of tokens | `core2026.08.1` | yes, for text a trained dictionary spells in a tenth fewer bytes than FSST | selective |
| `vortex.datetimeparts` | days, seconds and subseconds stored apart | `core2025.05.0` | yes, for a timestamp coarser than its unit, priced against its instants' own plan | selective |
| `vortex.decimal_byte_parts` | decimals split by bytes, the lower part empty | `core2025.05.0` | yes, for every decimal chunk whose values fit in 64 bits | selective |
| `vortex.zstd` | zstd frames | `core2025.06.0` | yes, one frame per block | selective, by frame |
| `vortex.pco` | Pcodec: entropy-coded bins after a delta or a divisor | `core2025.06.0` | yes, under the size-first profile and a hint, for numbers of 16 bits and more | gather |
| `vortex.zstd_buffers` | each buffer of another array compressed separately | draft `zstd2026.02.0` | no | gather |
| `vortex.variant` | a variant over its storage | `core2026.08.3` | a shredded variant only, an unshredded one written as `vortex.parquet.variant` | selective |
| `vortex.parquet.variant` | the Parquet variant binary format | `core2026.08.3` | yes | gather |
| `vortex.patched` | patches over a patch-free child | none: written with edition enforcement off up to Vortex 0.95.0, and by no release since, which write `vortex.patched.integer`, `vortex.patched.float` and `vortex.patched.bool` in the `unstable` edition | no | gather |

A patched ALP or bit-packed array written normally carries its patches in its own metadata and needs
no `vortex.patched` node. In-memory arrays with no wire id (slices, filters, shared arrays) have
nothing to read.

One form is refused by name: the legacy two-buffer `vortex.fsst`, which keeps its codes as a nested
`vortex.varbin` array. The arena canonicalizes that array on the way in, inlining short codes into
views, so the contiguous code stream the decode needs no longer exists. Every writer since the
encoding stabilized emits the three-buffer form, and the corpus generator can produce the other one if
a file in the read-forever range ever needs it.

A shredded variant is read in both spellings. Rust writes the canonical one: a `vortex.variant` whose
core storage is a `vortex.parquet.variant` of the metadata and the residual values, and whose second
child is the shredded tree. In that tree an object is a struct by field name, an array a list, a
primitive its typed column, and a field that kept values of its own beside its typed column a nested
`vortex.variant`. The other spelling is a `vortex.parquet.variant` with a `typed_value` child shaped
as the Parquet standard shreds. The decoder maps either onto the standard's groups of a value and a
typed value and rebuilds each row as the standard's `construct_variant` does, with the plan the Parquet
reader uses, so a row reads the same shredded or not. A key both shredded and in a row's values is
refused, as the Arrow reader the reference relies on refuses it.

A writer given a shredding for a variant column writes the canonical spelling too, the one Rust
writes. Each chunk's rows are read once: the values the shredding names go to typed columns,
integers of every width to one 64-bit column, a key's value of another class to that key's own
values beside its typed column, and every other key, or a row of another shape, to the residual. A
list is shredded only when every element fits its typed column. No shredded key is ever left in the
residual.

A selection is pushed down, not gathered up. A decoder that has nothing to say about a take decodes
the node once and gathers. One with `DecodeSelected` receives the selection through the layout tree,
in the coordinates of the row range next to it. `vortex.chunked` is the one layout that repartitions
rows, so it is the one that rebases the selection, and a dictionary layout keeps the selection for its
codes and drops it for its shared values. Patches merge against the selection once, for every
encoding that carries them. A decoder that falls back decodes its chunk once per scan, never once per
row taken. Correctness is checked by a corpus-wide differential test: a scattered set of indices from
every file, covering both ends and both sides of a 1 024-value block, must equal what a full scan put
there.

## 2. Layouts

| id | role | edition | written |
|---|---|---|---|
| `vortex.flat` | one serialized array | `core2025.05.0` | yes |
| `vortex.chunked` | a row-wise partition | `core2025.05.0` | yes |
| `vortex.struct` | a child per field | `core2025.05.0` | yes |
| `vortex.zoned` | a zone map for pruning | `core2026.08.0` | yes, one zone per block |
| `vortex.stats` | the zone map's predecessor | `core2025.05.0` | no: Vortex writes one from 0.93.0 under the editions before `vortex.zoned`, and this writer omits the zone map there instead (see below) |
| `vortex.dict` | a dictionary shared across a child layout | `core2025.05.0` | an [object dictionary](23-query-architecture.md#54-ordered-object-dictionaries) a dataset's writer declares, its values before the column's first chunk; no other (see [determinism and its limit](11-write-strategy.md#7-determinism-and-its-limit)) |
| `vortex.list` | elements, offsets and validity stored apart | none, experimental upstream | no |

## 3. Extension dtypes and aggregates

`vortex.date`, `vortex.time` and `vortex.timestamp` arrived in `core2025.05.0`, and `vortex.uuid` in
`core2026.08.3`. Each is a storage dtype plus metadata, which carries the unit and the time zone
([07-dotnet-mapping.md](07-dotnet-mapping.md)).

The zone-map aggregates (`vortex.min`, `vortex.max`, `vortex.bounded_min`, `vortex.bounded_max`,
`vortex.nan_count`, `vortex.null_count`) arrived with `vortex.zoned` in `core2026.08.0`. An unknown
aggregate disables the pruning it would have given and never fails the read. A file-level sum lives in
a fixed field of `ArrayStats`, not in an aggregate.

## 4. What an unknown id gets told

An id this library does not decode raises a `VortexUnsupportedException` naming the id and its kind,
when a read needs it (see [unknown
components](08-semantics.md#4-unknown-components-resolve-lazily-fail-on-use)). Every id any Rust
release writes under a core edition has a reader, so an id that reaches that exception comes from a future edition, or from a preview or unstable one: `vortex.widen`, `vortex.decimal_byte_parts.v2` and `vortex.fixed_size_binary`, which Vortex 0.99.0 declares in `preview`, have none, nor have the encodings and layouts of its `unstable` edition, such as `vortex.piecewise-sequence` and `vortex.zoned.v2`, whose bytes may change under the same id.

## 5. The writer's schemes and their ids

The writer's schemes are named after algorithms, and editions constrain the ids:

| scheme | writes |
|---|---|
| one value, or nulls only | `vortex.constant` |
| progression | `vortex.sequence` |
| runs | `vortex.runend` |
| nulls on nine rows in ten or more | `vortex.sparse`, with a null fill |
| a decimal whose values fit in 64 bits | `vortex.decimal_byte_parts`, over the integers' own scheme |
| a timestamp coarser than its unit | `vortex.datetimeparts`, each part under its own scheme |
| bit-packing, in the raw, zigzag or frame-of-reference domain | `fastlanes.bitpacked`, under `vortex.zigzag` or `fastlanes.for` |
| dictionary | `vortex.dict` |
| ALP, ALP-RD | `vortex.alp`, `vortex.alprd` |
| FSST | `vortex.fsst`, its row tables under the integer schemes |
| OnPair | `vortex.onpair`, its codes, offsets and lengths under the integer schemes |
| zstd | `vortex.zstd` |
| pco, under the size-first profile or a hint | `vortex.pco` |
| the plain form | `vortex.primitive`, `vortex.bool`, `vortex.decimal`, and for text `vortex.varbin` or `vortex.varbinview`, whichever is smaller |

A compression reaches every child: a list's elements, offsets and sizes, a struct's fields, an extension's storage, a dictionary's or a run's values, a sparse chunk's positions and values, a decimal's integers and a timestamp's parts. Validity bitmaps are one bit per row and stay plain, except in a shredded variant's tree, where a path's rows often hold it in stretches: there a validity is compressed as any column, runs where it has few. How the chooser prices each scheme is described in [choosing encodings](11-write-strategy.md#34-choose-exact-verdicts-then-bounded-trials). Over the 892 files of the conformance corpus, the writer's files are smaller than the reference's, held under a ceiling by `WrittenSizeTests`, which prints the ratio and the files that lose the most bytes.

## 6. Edition targeting

`VortexWriteOptions.TargetEdition` names the frozen edition every component of a file must belong to.
The edition records are transcribed into `EditionRegistry`, which stores which edition introduced
each id, so membership is a single comparison.

The candidate schemes are derived from the target before anything is priced, as upstream's writer
does, because otherwise the chooser would pick a scheme on suitable data and the write would fail at
serialization. The allowlist at serialization then only fires on a bug, and it fails the write rather
than produce a file its target's readers cannot open. Array and layout ids are checked where every id
of the file is interned, extension dtypes against the schema when the writer is created, and
aggregates where the zone map is written. Every failure names the id and the edition that introduced
it.

The default is `core2026.08.3`, the newest frozen edition, which the reference writer also defaults
to, and the first one with `vortex.uuid`. Lower targets are honoured, not approximated:

| target | what changes |
|---|---|
| `core2026.08.0` and later | nothing, this is what the writer emits |
| below `core2026.08.0` | the zone map is omitted, since `vortex.zoned` and its aggregates arrived then. `vortex.stats` is not written instead: no release emitted it before 0.93.0, which falls back to it there, this library's reader takes it as structure only and never prunes with it, and the absence of pruning costs no correctness |
| below `core2025.10.0` | a fixed-size list column fails the write, and so does a list whose rows do not abut, since their forms, `vortex.fixed_size_list` and `vortex.listview`, arrived then. A list whose rows abut, which is every list a builder fills, goes out as `vortex.list` |
| below `core2026.08.2`, `core2026.08.3` | a map, a variant or a uuid column fails the write |
| below `core2025.06.0` | progressions, zstd and pco are not candidates |

`EditionTargetTests` asserts this on the written file, reading its encoding tables back, rather than at
the call sites, since a writer that checked itself and then emitted something else would pass a test
written the other way round.

## 7. Vorticity's own formats

Beside Vortex's components the library writes formats of its own: the dataset's commit objects, and
the index directory with its regions, which a Vortex reader that does not know them skips. Each
carries its version, and a reader takes the versions below and no other. An index or a region of
another version is not read, and the file reads without it, since an index is only a hint; a commit of
another format is refused, since a dataset read in part would be read wrong. During the beta no
earlier version is read: a dataset is rebuilt from its rows rather than migrated. A name, a tag or a
field once retired is never reused.

### 7.1 Commits

| format | where | version | retired |
|---|---|---|---|
| commit object, from `VXCOMMIT` to `VXCT` | each version of a dataset ([commits](13-dataset.md#43-commits-are-paths-written-as-one-object)) | 5, and no other: a commit of another format is refused with a message that says whether an earlier or a later release wrote it | formats 1 to 4; header fields 17 (the features of format 4), 19, 21 and 22 (the lateness horizon, length and changes of a dataset written by periods) and 23 (partition columns) |
| object entry | a leaf of a level's tree | tagged fields 1 to 8: the footer's bytes, when the oldest mark was made, the table of contents, the last key, the counts of the deleted rows, when its rows arrived, what a reader holds of the object open, what its rows weigh decoded | none |
| table of contents | the entry's tagged field 3, or, for an object of 64 KiB at most, the postscript metadata key `vorticity.contents` of its file, the entry then keeping its tags 1, 25, 40 and 41 alone | 2 | version 1, which held the synopsis tables (tags 5 to 8); tag 17, the region of the blocks' keys |
| counts of the deleted rows | out of line in the commit object that made them, which the entry's field 5 names | 1 | none |
| fragment bundle, `VXFB` | an object's index fragments, side by side | 1 | none |
| partition index entry | a leaf of the tree of partition indexes, which the header's field 28 names ([the index of a consolidated partition](13-dataset.md#44-the-index-of-a-consolidated-partition)) | 1 | none |
| partition index, `vorticity.partition.index.v1`, its pages to `VXPI` | the index of a consolidated partition, an object of the store beside its objects | 4: each entry keeps the bits of its hashes its postings need and ten more, its pages pack gaps and places at their bits | versions 1 to 3, which kept whole hashes coded as varints |

### 7.2 Files

The directory sits under the postscript's metadata key `vorticity.index`, at version 2, checksummed;
an index fragment kept outside its file is a container (`VXIX`, version 1) of a directory and its
regions. The file's identity, `vorticity.identity`, is sixteen bytes beside it, and a sealed object
(`VXSEALED` to `VXSE`, version 1) is described in [the sealed object](18-encryption.md#3-the-sealed-object).
The kinds of the directory ([10-indexes.md](10-indexes.md)) carry their own versions:

| kind | version of its options or region | retired |
|---|---|---|
| `vorticity.bloom.sbbf.v1`, `vorticity.bloom.ngram3.v1` | 2, a filter tree a run | version 1 |
| `vorticity.dict.probe.v1` | no options of its own | none |
| `vorticity.postings.blocks.v1`, `vorticity.sorted.runs.v1`, `vorticity.postings.ngram3.v1`, `vorticity.postings.hashed.v1`, `vorticity.postings.tokens.v1` | 1, and 2 for a run laid out in pages | none |
| `vorticity.key.index.v1` | 1, the first key of each granule, in pages; 2, the same with their texts unpadded where that takes fewer bytes | none |
| `vorticity.slices.v1` | none | every version: 6, bounded by keys; 4 and 5, bounded by a time; the three before them |
| `vorticity.slices.chunks.v1` | 1, and 2 for a column laid out in pages | none |
| `vorticity.marks.v1` | 1, a region a column: each chunk's encoding tree and where each granule starts in its buffers of variable length | none |
| `vorticity.variant.paths.v1` | 1 | none |
| `vorticity.variant.directory.v1` | 2, groups of fixed rows, a dataset's granules | version 1, the slices of the key |
| `vorticity.variant.blocks.v1` | 1 | none |
| `vorticity.column.sheet.v1` | 1 | none |
| `vorticity.column.counts.v1` | 2 | version 1, counted by the hours of an instant |
| `vorticity.column.sketches.v1` | 1 | none |
| `vorticity.granule.stats.v1` | 2 | none |
| `vorticity.granule.histograms.v1` | 1 | none |
| `vorticity.locate.v1` | 1 | none |
| `vorticity.block.stats.v1` | retired, never read | the whole kind: a column's statistics over runs of the key's prefix, which the granule statistics replace |
| `vorticity.column.where.v1` | retired, never read | the whole kind: the runs of the key's prefix each value lived in, which `vorticity.locate.v1` replaces |
| `vorticity.block.table.v1` | retired, never read | the whole kind: each block's rows and keys, which no question read |
