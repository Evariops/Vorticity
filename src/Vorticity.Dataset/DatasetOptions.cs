using System;
using System.Collections.Generic;
using Vorticity.IO;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>What a dataset handle needs beyond its store: how it writes, reads and commits.</summary>
/// <remarks>
/// The layout and the retention are fixed when the dataset is created and carried by every
/// commit; at an open they come from the dataset and these values are ignored.
/// </remarks>
public sealed record DatasetOptions
{
    private readonly int _maxPartitionsPerAppend = 100;
    private readonly long _appendBufferBytes = 256L << 20;

    /// <summary>
    /// The session whose pool, cache, bound on reads in flight and parallelism the dataset's scans
    /// use; <see cref="VortexSession.Default"/> unless given.
    /// </summary>
    public VortexSession Session { get; init; } = VortexSession.Default;

    /// <summary>How the data objects this handle writes are encoded.</summary>
    public VortexWriteOptions Write { get; init; } = VortexWriteOptions.Default;

    /// <summary>
    /// How the dataset lays out its rows: the partition no object holds two values of, the key every object is sorted by,
    /// the prefix of it each object indexes, the size its objects aim at and how its jobs organize them. Null, the
    /// default, keeps one partition and the order the rows arrive in. Fixed when the dataset is created and carried by
    /// every commit; a handle opened on an existing dataset follows the dataset's, whatever this says.
    /// </summary>
    public DatasetLayout? Layout { get; init; }

    /// <summary>
    /// The most partitions one append may touch, past which it is refused before anything is written: each partition it
    /// touches costs an object at least, and merges after. 100 by default; a load of history raises it.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The bound is under 1.</exception>
    public int MaxPartitionsPerAppend
    {
        get => _maxPartitionsPerAppend;
        init => _maxPartitionsPerAppend = value >= 1
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "An append touches one partition at least.");
    }

    /// <summary>
    /// The bytes an append holds in memory before it sorts the rows of its largest partition and writes them as an
    /// object, taken from the session's memory budget: 256 MiB by default.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The bytes are not positive.</exception>
    public long AppendBufferBytes
    {
        get => _appendBufferBytes;
        init => _appendBufferBytes = value > 0
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "An append holds a positive number of bytes.");
    }

    /// <summary>
    /// How many times a commit re-applies its changes to a newer version before giving up; 8 by default. A compaction's
    /// commit, whose loss throws away what its job wrote, goes on past them for as long as its job took, half the
    /// retention window at most, and then reports its job abandoned rather than throwing.
    /// </summary>
    public int MaxAttempts { get; init; } = 8;

    /// <summary>
    /// How long a superseded version stays readable before vacuum may delete what only it
    /// references; zero, the default, means seven days.
    /// </summary>
    /// <remarks>
    /// Vacuum also deletes an object no version names once it is a window old, so a commit refuses to
    /// name objects whose first put began half the window ago or more, and throws
    /// <see cref="DatasetIntegrityException"/>: the window must be longer than twice the longest append,
    /// rewrite or compaction job. The other half is what the clocks and the store's listing may cost
    /// together: the vacuum's clock running ahead of the store's, a writer's clock falling behind its
    /// own earlier reading, and the listing's lag.
    /// </remarks>
    public TimeSpan RetentionWindow { get; init; }

    /// <summary>How many superseded versions vacuum keeps whatever their age; none by default.</summary>
    public int RetainedVersions { get; init; }

    /// <summary>
    /// The most bytes one data object may take, refused past them as it is written; no bound by default,
    /// where the store refuses what its parts cannot reach. An object is held in memory up to 32 MiB and
    /// sent to the store as it is written past them, so this bounds what the store keeps, not what the
    /// writer holds.
    /// </summary>
    public long MaxObjectBytes { get; init; } = ObjectSegmentSink.DefaultMaxBytes;

    /// <summary>
    /// The bytes past which an object is sent to the store as it is written rather than held whole:
    /// <see cref="ObjectSegmentSink.DefaultStreamedFromBytes"/>, the part threshold, unless a test asks for less.
    /// </summary>
    internal long StreamedObjectBytes { get; init; } = ObjectSegmentSink.DefaultStreamedFromBytes;


    /// <summary>
    /// The bytes a rewrite announces to the store for each byte it reads, as the bound of an object it
    /// streams: <see cref="ObjectBound.OutPerIn"/>, unless a test asks for less to run past it.
    /// </summary>
    internal double BoundOutPerIn { get; init; } = ObjectBound.OutPerIn;

    /// <summary>
    /// The share of an object's size it may hold less or more, read at the end of a group of rows its job asked for
    /// (<see cref="VortexFileWriter.EndGroupAsync"/>): an object that holds the size less this share is sealed at its next
    /// key, and one that holds less asks for another end.
    /// </summary>
    /// <remarks>
    /// Measured on consolidations aimed at 64 MiB at degree 14 (2026-11-21): the readings that sealed an object found 97.4
    /// to 102.1 % of its size on log records, 99.9 to 100 % on metric records, and none fell between 90 % and the slack's
    /// edge. A sixty-fourth would have asked two more ends on the logs, each a short chunk of every column, and a wider
    /// slack would have sealed no object sooner.
    /// </remarks>
    internal double ObjectEndSlack { get; init; } = DefaultObjectEndSlack;

    /// <summary>The default of <see cref="ObjectEndSlack"/>.</summary>
    internal const double DefaultObjectEndSlack = 1.0 / 32;

    /// <summary>
    /// The share by which what a row weighs may grow over the rows a job's object can still take, the job's left and those
    /// of its partition value: a job asks for no end of a group by the weight of the rows while those rows, at what a row
    /// weighed and this share more, leave the object short of its size, which it then closes before it fills. And a reading
    /// a job places every quarter of an object's rows waits for the writer's next end of a group when that end falls
    /// within this share past it.
    /// </summary>
    internal double RowWeightDrift { get; init; } = DefaultRowWeightDrift;

    /// <summary>The default of <see cref="RowWeightDrift"/>.</summary>
    internal const double DefaultRowWeightDrift = 1.0 / 4;

    /// <summary>The columns an object's entry summarises, or null for the first <see cref="SummaryColumnLimit"/>.</summary>
    /// <remarks>The summaries are what a scan prunes whole objects by without opening them; the sort key's columns are always among them.</remarks>
    public IReadOnlyList<string>? SummaryColumns { get; init; }

    /// <summary>How many columns an entry summarises when none are declared; 32 by default.</summary>
    public int SummaryColumnLimit { get; init; } = ColumnSummary.DefaultLimit;

    /// <summary>
    /// How many data objects stay open between scans at most; 4 096 by default. A data object is immutable, so an open
    /// handle never goes stale: this only bounds the parsed footers held, an open holding no descriptor of its own, and
    /// the process takes back what they weigh above <see cref="OpenObjectFloorBytes"/> when its work needs the room.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A scan in key order holds open at once every object whose keys interleave with another's,
    /// whatever this bound, and the next such scan opens again those the bound did not keep: a
    /// bound at the number of objects spares it every open.
    /// </para>
    /// <para>
    /// What the bound holds is the objects the dataset's versions name: an object a commit of this handle replaced, a
    /// compaction's input or a rewritten object, closes as soon as no read of an earlier version is under way. In bytes, an
    /// open object holds the tail its open read and about six bytes per byte of its footer: some 41 KB for an object of a few
    /// thousand rows of five columns, so 4 096 of them are some 165 MiB, with their segments in the session's cache beside.
    /// A handle that only reads sees no commit of its own, and lets an object another writer replaced go at the turns of
    /// the registry of kept memory, when it is idle.
    /// </para>
    /// </remarks>
    public int MaxOpenObjects { get; init; } = 4_096;

    /// <summary>
    /// What the data objects open between scans weigh that the handle keeps whatever the process asks; 8 MiB by default.
    /// The objects kept open have no budget of their own: the handle keeps those its questions opened, and gives back the
    /// least recently used past this floor when the process's work needs the room, or once no question used them of late.
    /// An open object keeps the tail its open read and its footer parsed, some 30 KB for an object of a thousand rows and
    /// 90 KB for one of a few thousand, which a question that opens it again parses again: two to three times what the
    /// same question costs on the objects kept open.
    /// </summary>
    /// <remarks>
    /// Forty handles over sets of five datasets each kept 41 MiB in all after two turns of the slow timer, about a mebibyte a
    /// handle, under their floors: the questions asked then made no request to the store, where the first round made 160
    /// (<c>vortex-queries --micro reader</c>, 2026-11-16).
    /// </remarks>
    public long OpenObjectFloorBytes { get; init; } = 8L << 20;

    /// <summary>
    /// The bytes of tree pages read from the store that the handle keeps from one version it reads to the next whatever
    /// the process asks; 4 MiB by default. The pages have no budget of their own: the handle keeps those its walks read,
    /// and gives back the least recently used past this floor when the process's work needs the room, or once no walk
    /// read them of late. A version names every page its commit did not rewrite by the reference an earlier version gave
    /// it, so a refresh or a commit asks the store again only for the pages that changed, as long as the handle still
    /// keeps the pages it walks.
    /// </summary>
    /// <remarks>
    /// Beside them the handle keeps, whatever this says, what the reads opening the last sixteen versions it read or
    /// wrote brought back of their pages: the pages those versions wrote, which a later version names until a commit
    /// rewrites them. The floors of forty handles kept what their questions read, as <see cref="OpenObjectFloorBytes"/> says.
    /// </remarks>
    public long PageFloorBytes { get; init; } = 4L << 20;

    /// <summary>
    /// The most bytes a commit that takes level 0 past its ceiling compacts before it returns; 0, the
    /// default, compacts nothing inline. Past the ceiling, level 0 is merged into the level above when
    /// the job reads no more than this, so a writer with no process to spare holds the read bound
    /// itself, at the price of the merge's latency in the commit that crosses it; a larger job is left
    /// to another driver, and the commit returns at once. Under tiers, a merge of a class that holds
    /// more than this is cut to it, the class's fan-out of objects at least, rather than left whole.
    /// </summary>
    /// <remarks>
    /// The commit stands whatever befalls the compaction after it, and its outcome is what the caller
    /// is told: a compaction that fails, or that the caller cancels, leaves level 0 as it was for the
    /// next commit or another driver, and <see cref="VortexDataset.LastInlineCompactionFailure"/>
    /// says what a failed one raised. The compaction commits a version of its own, after the
    /// caller's. Commits running at once on one handle run one such compaction between them.
    /// </remarks>
    public long InlineCompactionBytes { get; init; }

    /// <summary>
    /// The clock a commit's creation time is read from, and that dates when the handle last knew its
    /// version to be the latest; the system's by default.
    /// </summary>
    /// <remarks>
    /// It must agree with the store's to within half the retention window, as a vacuum's clock must:
    /// for that half window after it learned its version was the latest, a handle takes every version
    /// after it for still being in the store, and past it lists the commits instead.
    /// </remarks>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>
    /// Whether the dataset lives on a store that keeps every object under a retention lock, S3 Object
    /// Lock, Azure immutable blob storage, a GCS bucket lock, so that nothing it writes can be deleted
    /// before the lock's date; fixed when the dataset is created and carried by every commit.
    /// </summary>
    /// <remarks>
    /// Such a store keeps every byte written for the lock's term, so the dataset writes as few as it
    /// can: a delete marks rows whatever the object's size or the share they take, its vectors up to a
    /// page's bound, since a rewrite would add bytes and free none; compaction holds the read bounds
    /// only, purging no marks and merging the levels at a fan-out of 100 unless the dataset states one;
    /// and vacuum deletes nothing a lock or a legal hold still keeps, reporting it instead.
    /// </remarks>
    public bool LockedStore { get; init; }

    /// <summary>
    /// Whether the dataset is encrypted. Set at creation, every object it writes is sealed, data
    /// objects and commit objects, under a data key drawn for it and a dataset id minted with it, both
    /// from <see cref="Session"/>'s keyring. Given to a handle of an existing dataset, it refuses one
    /// that is plain.
    /// </summary>
    /// <remarks>
    /// A dataset is also created encrypted when its session seals its files
    /// (<see cref="VortexSessionOptions.EncryptFiles"/>) or refuses plaintext. It is encrypted when its
    /// commit objects are sealed, and nothing in a commit header says so: a handle of a session with
    /// the keyring opens it whatever this says, and refuses a dataset that mixes sealed and plain
    /// objects. A plain dataset becomes encrypted only by being copied into a new one.
    /// </remarks>
    public bool Encrypted { get; init; }

    /// <summary>
    /// The smallest object whose deleted rows are marked in its entry rather than rewritten out of
    /// it; 64 KiB by default, below which a rewrite costs a few milliseconds and keeps reads plain.
    /// </summary>
    internal long MarkedObjectBytes { get; init; } = 64L << 10;

    /// <summary>
    /// The rows a lane's range of an object takes at least, when a pass on several lanes cuts the object: 2^20 by
    /// default. Each range's scan reads the structures its filter asks of the object, its path directories and its
    /// keys' statistics among them, whatever its rows: an hour of 36 000 log records cut into four ranges of about
    /// 9 000, at 16 lanes, read 3.18 MB where the whole object read 1.06 MB, and allocated 17.9 MB where it
    /// allocated 4.7 MB, no faster. A test cuts its small objects with less.
    /// </summary>
    internal long LeastPieceRows { get; init; } = 1L << 20;

    /// <summary>
    /// The rows of a slice a compaction's merge is cut in, merged side by side and taken in order (<see cref="SlicedMerge"/>):
    /// 2^18 by default, enough that the searches a slice makes in its inputs' indexes and the batches it starts are little
    /// beside the rows it merges. A test cuts its small merges with less.
    /// </summary>
    internal long SliceRows { get; init; } = 1L << 18;

    /// <summary>
    /// The rows of a part of a large input a compaction's first pass counts on a lane of its own, about: 2^20 by default. The
    /// first pass of a consolidation of 74 appends of metric records, written before their directories counted doubles, took
    /// 1.3 s of its job's 6.3 s on one core: 72 of its inputs counted in 2 to 8 ms each, side by side, and the largest,
    /// 21.4 M rows, in 1 336 ms alone, its variant rows rebuilt from their shredding (2026-11-18). A part of a million rows is
    /// some 60 ms of counting, against a scan opened and a census merged a part, which are microseconds. A test cuts its
    /// small inputs with less.
    /// </summary>
    internal long CensusPartRows { get; init; } = 1L << 20;

    /// <summary>
    /// Whether a job's inputs hand its writers what they took of a variant column's rows as their own shredding holds them,
    /// which a block takes its runs from in place of reading its rows put back together; false by default. An input
    /// that hands a chunk over so does not put its rows back together: it sizes them, and a reader that asks for their
    /// bytes has them put back then (<see cref="Arrays.CanonicalKind.Shredded"/>). The objects written are the same either
    /// way. It stays off: on the consolidation of log records it was made for, at degree 14 under 16 GiB, a job spent 13 %
    /// less processor time and ran 1.4 to 4.8 % shorter, its inputs holding 11 % more, a window taken keeping more for
    /// each of 400 sparse keys than its rows' binary held (2026-11-20).
    /// </summary>
    internal bool TakesVariants { get; init; }

    /// <summary>
    /// The objects' size a piece of a consolidation reads at most, and the ranges below its cut it merges: 8 by default,
    /// whatever the session's degree, so that a consolidation commits the same pieces at any degree. A piece of eight
    /// objects is what a degree of eight or more cut before; a test consolidates in pieces of one.
    /// </summary>
    internal int PieceObjects { get; init; } = 8;

    /// <summary>
    /// What reading the dataset costs, which its planners price their paths by before reading anything: the store's own
    /// profile when null, the default (<see cref="IObjectStore.CostProfile"/>). An application that knows its store says so here,
    /// a store behind a cache or on another link than its kind says. The reads of its objects join their ranges by the store's
    /// own profile.
    /// </summary>
    public CostProfile? CostProfile { get; init; }

    /// <summary>
    /// The encoded bytes each column's chunks of an object aim at: 2^20 by default, about what a request to an object
    /// store carries before its bytes cost more than its round trip, so that a question reading a few columns fetches
    /// segments of that size rather than every column's bytes between them. 0 writes every column chunked with the
    /// object.
    /// </summary>
    internal int ChunkBytes { get; init; } = 1 << 20;

    /// <summary>
    /// Whether a handle keeps the granules its filters kept rows in (<see cref="PredicatePages"/>), what it holds above a
    /// floor given back when the process asks: true by default; false keeps none, the session's synopsis cache, when it
    /// has one, then holding them alone.
    /// </summary>
    internal bool KeepsPredicatePages { get; init; } = true;

    /// <summary>
    /// The rows after which the chunks of every column of an object end together, at least: 2^22 by default. A lane's
    /// range of the object is cut where they do, so that no chunk is read by two lanes.
    /// </summary>
    internal long GroupRows { get; init; } = 1L << 22;

    /// <summary>
    /// The bytes from which a job's object keeps its column sheets: 2^20 by default, under which an open reads the object's
    /// footer, and often all of it, in the request the sheets would take. Whether a scan reads them, its rule of
    /// consultation says, by what they cost against the rows they may spare.
    /// </summary>
    internal long SheetObjectBytes { get; init; } = 1L << 20;

    /// <summary>
    /// The target from which the objects a job of a dataset with a key writes keep a table of contents and the sparse index
    /// of their keys: 2^20 by default, the bytes under which an open reads an object's footer, and often all of it, in the
    /// request a read without it would take. A test sets less to index its small objects.
    /// </summary>
    internal long ContentsObjectBytes { get; init; } = 1L << 20;

    /// <summary>
    /// The bytes up to which an object holds its table of contents in its own file, its entry keeping a lean one: 64 KiB by
    /// default, what an open reads first, so that the read that opens such an object brings its table. A test sets 0 to
    /// keep the tables of its small objects in their entries, and read them with no open as a large object's is read.
    /// </summary>
    internal long TableInFileBytes { get; init; } = ObjectEntry.FirstReadBytes;

    /// <summary>
    /// The share of an object's rows its marks may reach, as a divisor: past a
    /// <c>1/MarkedShare</c>-th of its rows deleted, a delete rewrites the object instead; 8 by default.
    /// </summary>
    internal int MarkedShare { get; init; } = 8;

    /// <summary>
    /// The fewest bytes an object's marks may take in its entry, past which a delete rewrites the
    /// object instead; 1 KiB by default, a few hundred runs. The entry lives in a leaf page, which
    /// every commit that marks a row of any object on it writes again: the bound trades the rewrites
    /// it saves against the bytes it adds to each of those commits. A larger object's marks may take
    /// a part of its bytes (<see cref="MarkedVectorShare"/>).
    /// </summary>
    internal int MarkedVectorBytes { get; init; } = 1 << 10;

    /// <summary>
    /// The part of an object's bytes its marks may take, as a divisor: a vector past
    /// <see cref="MarkedVectorBytes"/> up to <c>1/MarkedVectorShare</c>-th of its object, 1,024 by
    /// default. A rewrite costs the object's bytes read and written; a vector out of line costs its
    /// own bytes at each open of the object and each delete that grows it, so marks of a thousandth of
    /// the object stay the cheaper until the object has been opened and marked some two thousand times
    /// since. An object of 4 MiB keeps its marks to 4 KiB, one of 64 MiB to 64 KiB.
    /// </summary>
    internal int MarkedVectorShare { get; init; } = 1 << 10;

    /// <summary>
    /// The most time a deleted row may stay in the store's bytes after its delete: within it, the
    /// planner rewrites every object whose marks are as old as half of it, so that the rewrite has the
    /// other half to run, with every delete those marks gathered since. Null, the default, erases a
    /// row when its marks pass their bounds of share and bytes. Fixed when the dataset is created and
    /// carried by every commit, which a library that does not know the delay refuses.
    /// </summary>
    /// <remarks>
    /// The rewritten object leaves the old one behind for the versions the retention keeps, and a
    /// vacuum deletes it once they pass: the bytes are gone from the store when both are, so the delay
    /// the application owes is this one plus the retention. A dataset on a store that locks what it
    /// keeps cannot erase before the lock's term, and refuses a delay.
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">The delay is under a second.</exception>
    public TimeSpan? ErasureDelay
    {
        get => _erasureDelay;
        init
        {
            if (value is { } delay && delay < TimeSpan.FromSeconds(1))
            {
                throw new ArgumentOutOfRangeException(nameof(value), value, "An erasure delay is a second or more.");
            }

            _erasureDelay = value;
        }
    }

    private readonly TimeSpan? _erasureDelay;

    private readonly int _rollupFanout = 64;

    /// <summary>
    /// The runs a rollup sums (<see cref="VortexDataset.RollUpAsync"/>): about this many consecutive objects of the deepest
    /// level a rollup of rank 1, cut where the partition changes, and about this many rollups of the rank below one
    /// of a higher rank, so that a question over a long range of the key reads a rollup where it would read this many
    /// objects' counts, and this many again a rank up. 64 by default; 0 writes none. A setting of the handle that writes
    /// them; a reader takes the rollups whatever their fanout.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The fanout is negative, or 1.</exception>
    public int RollupFanout
    {
        get => _rollupFanout;
        init => _rollupFanout = value is 0 or >= 2
            ? value
            : throw new ArgumentOutOfRangeException(nameof(value), value, "A rollup sums two children or more: a fanout of 0 writes none.");
    }

    /// <summary>
    /// The columns whose values questions look up one at a time, such as a request's id: those an
    /// object indexes by value so that a lookup reads the objects that hold the value and no other.
    /// An identifier may also be a key of a variant column read as a string or an integer, written as a
    /// filter writes it, <c>Attributes['user'].AsString()</c>: a job then shreds that key wherever a
    /// row holds it in that class, and indexes it. Null, the default, names none. Read when the dataset
    /// is created and carried by every commit; <see cref="VortexDataset.AddIdentifiersAsync"/> adds
    /// others later, and a handle opened on an existing dataset follows its commits, whatever this says.
    /// </summary>
    public IReadOnlyList<string>? Identifiers { get; init; }

    /// <summary>
    /// What the postings of the <see cref="Identifiers"/> place each value at (spec C, 5): a unit of granules that holds
    /// about <see cref="ChunkBytes"/> of the identifier's values, the default, or the granule, for a dataset whose questions
    /// are mostly lookups of one value. A setting of the writer: each object says what its postings place values at.
    /// </summary>
    public IdentifierLocation IdentifierLocation { get; init; }

    /// <summary>
    /// Keys of variant columns that every object a job writes keeps in a column of its own, in one class, written as a
    /// filter reads them, <c>Attributes['http.status_code'].AsInt64()</c>: shredded whatever the rows a job counts, so
    /// that a question on the key reads that column rather than parse the variant. A key read as a string, an integer, a double or a boolean (<c>AsString</c>, <c>AsInt64</c>,
    /// <c>AsDouble</c>, <c>AsBool</c>). Null, the default, names none. Read when the dataset is created and carried by
    /// every commit; <see cref="VortexDataset.SetShreddedPathsAsync"/> changes them later, and a handle opened on an
    /// existing dataset follows its commits, whatever this says.
    /// </summary>
    public IReadOnlyList<string>? ShreddedPaths { get; init; }

    /// <summary>
    /// Whether an append shreds the <see cref="ShreddedPaths"/> as a job does, so that a question on them over the rows
    /// no job has rewritten yet, the last minutes', reads their columns rather than parse the variant, at the price of
    /// the shredding in each append. False, the default, leaves an append's variants whole until a job rewrites them.
    /// A setting of the handle, which each writer chooses.
    /// </summary>
    public bool ShredOnAppend { get; init; }

    /// <summary>
    /// Whether an append writes the path directory of each variant column, as a job does: every path and class its rows
    /// hold, and the granules each lies in, counted on another lane while the object is written. A question on a path
    /// then refutes the objects and granules of the last minutes that lack it, and the paths of a window
    /// (<c>PathsAsync</c>) are read from the directories rather than counted from the rows. True, the default; false
    /// spares an append that never asks its variants the counting, about 0.4 µs of a processor a row. A setting of
    /// the handle, which each writer chooses.
    /// </summary>
    public bool PathDirectoryOnAppend { get; init; } = true;

    /// <summary>
    /// The list columns whose paths every object a job writes keeps by emitter (<see cref="Dataset.ListPaths"/>): the tree of
    /// the prefixes of each emitter's lists, which answers a group by prefixes of one emitter over the objects a window holds
    /// whole with no row read. Null, the default, names none. A setting of the handle that compacts: objects written while
    /// it says nothing keep no paths, and are read as rows.
    /// </summary>
    public IReadOnlyList<ListPaths>? ListPaths { get; init; }

    /// <summary>
    /// The bytes an object's marks may take: <see cref="MarkedVectorBytes"/>, or a part of the
    /// object's own (<see cref="MarkedVectorShare"/>), whichever is more.
    /// </summary>
    internal long MarkedVectorBytesOf(long objectBytes) =>
        Math.Max(MarkedVectorBytes, objectBytes / Math.Max(MarkedVectorShare, 1));

    /// <summary>
    /// The most bytes a vector takes inside its entry; past them a commit writes it once into its own
    /// commit object, as an index fragment is, and the entry names it by reference: 256 by default. In
    /// the entry it rides in every page that holds the entry; out of line it costs a read beside the
    /// object's open, once per handle. A run a delete on the key takes is a few bytes; rows scattered
    /// over an object make vectors past this.
    /// </summary>
    internal int InlineVectorBytes { get; init; } = 256;

    /// <summary>
    /// The chunking seed every header carries; 0, the default, for one drawn at creation (<see cref="SeedOf"/>), so that
    /// options built alike are equal.
    /// </summary>
    internal ulong Seed { get; init; }

    /// <summary>The seed a creation under <paramref name="options"/> writes: theirs, or one drawn now, never 0.</summary>
    internal static ulong SeedOf(DatasetOptions options)
    {
        ulong seed = options.Seed;
        while (seed == 0)
        {
            seed = (ulong)Random.Shared.NextInt64();
        }

        return seed;
    }

    /// <summary>
    /// The compaction settings every header carries: the level cap, level 1's object size and the
    /// fan-out. <see langword="default"/> states none, and a planner uses its own options.
    /// </summary>
    internal CompactionSettings Compaction { get; init; }

    /// <summary>
    /// The boundary rule, or null for the prolly rule at the header's chunker settings, which is how
    /// every writer of a dataset agrees on where pages end. A rule given here overrides them, and it
    /// is then the caller's business to give the same rule to every writer: two writers under two
    /// rules still build a correct tree, but not the same pages for the same keys.
    /// </summary>
    internal IBoundaryRule? Rule { get; init; }

    /// <summary>What vacuum keeps, as a header records it.</summary>
    internal RetentionSettings Retention => new RetentionSettings(RetainedVersions, (long)RetentionWindow.TotalSeconds);

    /// <summary>The fan-out a dataset on a locked store merges its levels at, unless it states one: each merge's bytes are kept for the lock's term.</summary>
    internal const int LockedFanout = 100;

    /// <summary>
    /// These options as a handle on a dataset of <paramref name="header"/> applies them: on a locked
    /// store, every delete marks, whatever the object's size or the share of its rows, its vector up to
    /// the bound of a page.
    /// </summary>
    internal DatasetOptions For(CommitHeader header) => !header.LockedStore
        ? this with
        {
            Seed = header.Seed,
            LockedStore = false,
            ErasureDelay = header.ErasureDelay,
            Layout = header.Layout,
        }
        : this with
        {
            Seed = header.Seed,
            LockedStore = true,
            ErasureDelay = null,
            Layout = header.Layout,
            MarkedObjectBytes = 0,
            MarkedShare = 1,
            MarkedVectorBytes = header.Chunker.MaxBytes > 0 ? header.Chunker.MaxBytes : ProllyBoundaryRule.DefaultMaxBytes,
            MarkedVectorShare = int.MaxValue,
        };
}
