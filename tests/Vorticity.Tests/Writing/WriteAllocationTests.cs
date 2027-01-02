// What writing a file allocates.
//
// PathAllocationTests pins what the read paths allocate. On the write side, WrittenSizeTests'
// output ratio is about the BYTES ON DISK and says nothing about what producing them costs in
// managed memory.
//
// WHAT "AUDITED" MEANS HERE, because a literal zero would be the wrong target and would be learned
// as noise within a week. A writer builds buffers; that is its job. The target is **no
// UNINTENTIONAL allocation**: every remaining one named, justified and bounded by something other
// than the input size where possible. So this file does two things a benchmark cannot:
//
//   * it pins the total against a ceiling, the way WrittenSizeTests pins the size ratio;
//   * it pins the total PER ROW, which is the shape question. A writer that allocates a constant
//     per batch is bounded; one that allocates per row is not, and the two are indistinguishable
//     from a single total. Two files of very different row counts separate them.
//
// The sink discards. The measurement is of the writer, not of a FileStream or of a MemoryStream's
// doubling - both are the caller's choice of destination, and neither is what this audits.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Scanning;
using Vorticity.Tests.Scan;
using Vorticity.Types;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Writing;

/// <summary>What the write path allocates, held against a ratchet.</summary>
/// <remarks>
/// Shares <see cref="Vorticity.Tests.Scan.AllocationCollection"/> for the reason that class
/// records: the library's pool is process-global, so a neighbouring test class
/// draining it turns a rent that would have been free into an allocation charged here.
/// </remarks>
[Collection(nameof(AllocationCollection))]
[Trait("Category", "RunsAlone")]
public sealed class WriteAllocationTests
{
    // One lane, which the ceilings are of; made once, since the options themselves would count in every write.
    private static readonly VortexWriteOptions s_alone = new VortexWriteOptions { DegreeOfParallelism = 1 };

    /// <summary>
    /// Runs discarded before measuring: JIT, statics, and the encoding registry.
    /// </summary>
    /// <remarks>
    /// Five rather than three, and the reason is the counter. This measures process-wide allocation
    /// (see <see cref="Rewrite"/>), so tiered JIT promoting a writer method on its call-count
    /// threshold lands INSIDE a measured run rather than beside it. Warming longer fixes the cause;
    /// widening the ceiling would only hide it.
    /// </remarks>
    private const int Warmup = 5;

    /// <summary>Runs measured, of which the minimum is the answer.</summary>
    private const int Runs = 6;

    /// <summary>
    /// The files written, and what each is here to expose.
    /// </summary>
    /// <remarks>
    /// Chosen to differ in the dimension that matters rather than to be representative: the same
    /// schema at two row counts would answer the per-row question, and different schemas answer
    /// which ENCODER is expensive. Both questions are worth one axis each.
    /// </remarks>
    /// <remarks>
    /// Each ceiling sits just above its measurement and comes down with every change that saves
    /// bytes on its file, so the headroom stays the same and the ratchet tightens. A ceiling goes
    /// up only with its cost written down beside what that cost buys, because a ratchet whose
    /// floors drift upward unremarked is how the next one gets excused.
    /// <para>
    /// The files do not all answer to the same costs: `encodings/fsst` and `encodings/zstd` are
    /// dominated by their compressor rather than by the node count, and `delta` and `pco` are the
    /// two whose columns the sequence detector claims before the run scan ever runs.
    /// </para>
    /// <para>
    /// `encodings/variant` pays for the column writers being a TREE: a variant's canonical form is
    /// a two-field struct, so that file keeps three summarizing nodes where a flat column keeps
    /// one, and in exchange its leaves are written as columns of their own. The cost is per COLUMN
    /// and not per row, which is the distinction this file exists to make.
    /// </para>
    /// </remarks>
    // The default writes no index, so the ceilings below carry none of the index machinery. They
    // carry the public writer instead: its own state, 152 bytes over the engine's writer, and the
    // report CompleteAsync returns, 104 bytes, 40 a column and a list a column of what each chunk
    // was written as. Per file and per column, never per row, so the per-row guard does not carry
    // it. A utf8 or binary column's zones also carry bounded string extremes, and that column pays
    // for them: the accumulator, an entry a block, the bounds, and two more zone-map fields.
    private static readonly (string Id, long Ceiling)[] Files =
    [
        // The ALP integers and the dictionary codes come from the pool and go back to it: each is
        // a whole column's worth, eight bytes a row for the first and four for the second, and
        // both are built while PRICING, so the candidate that loses would pay for them too. So do
        // the buffers a scheme produces for the blob -- packed blocks, patches, FSST's stream and
        // row tables, a varbin heap -- which the blob hands back once it is laid out.
        // The read back parses the file's layout tree in rented arrays kept as exact copies, and
        // from the file's own copy of the layout: 60 592 bytes less on the zoned file's many
        // nodes, 1 200 to 1 900 on the others. It scans in a context the process keeps from one
        // scan to the next, which it builds no more: 16 500 to 18 000 bytes less on every file. The
        // writer's zstd encoder is the process's too, 104 bytes and a megabyte of native context
        // less on every file that tries zstd. What a column keeps per block grows, past sixteen
        // blocks, in arrays the writer gives back to the shared pools when it is disposed: on
        // these files of a few dozen blocks the lists stay short and the saving is a few hundred
        // bytes; on the report's 10M write it is 870 KB. The dtype arenas the write and the read
        // back build allocate their nodes up front and each of their other arrays at the first
        // dtype that has some, and a scan's and a layout tree's arena only once a dtype is
        // derived: 2 900 to 5 100 bytes less on every file. A scalar store allocates its nodes up
        // front and its children, bytes and variant dtypes at the first value that has some, and
        // the read back's open sizes the schema's arena and the statistics' store for what they
        // hold: 800 to 1 900 bytes less. The read back's segments are their own lock: 128 bytes.
        // Its split plan gathers the boundaries in a rented array and keeps an exact copy of them:
        // 272 bytes less, 7 544 on the zoned file's many chunks. Its parses share one layout-tree
        // builder, and a tree's zone maps read their aggregates from one table: 136 to 408 bytes.
        // What the writer keeps per chunk and per segment grows in pooled arrays given back at its
        // disposal: 176 bytes, 752 on the zoned file. The file's tail -- statistics, dtype, layout,
        // footer, postscript -- is built in the blobs' builder and written from its buffer, where
        // each had a builder of its own and a copy: 4 250 to 5 700 bytes. Every column's zone map
        // is built in one scratch -- arrays' arena, dtypes' arena, specs -- that completions share,
        // where each zone map made its own: 9 000 bytes a zoned column. The encoding tables look
        // their few ids up in order and take a known id's string from the registry: 360 to 2 000.
        // A zstd trial is a value rather than an object: 40 bytes a column that tries zstd. The FSST
        // symbol table a trial trains -- 128 KiB of lookup for two-byte symbols -- goes back to the
        // trainer once its plan is written or loses, rather than to the collector: 136 KiB on a
        // text column FSST loses on. The shared pool keeps what a batch rents at once: 28 000
        // bytes of owners on the zoned file. The writer keeps no estimate of its size, its rates,
        // the record of what each flight landed and what its chunks in emission counted toward it:
        // 88 bytes less on every file, 376 on the zoned one (2026-11-21). The writer counts what a reader holds of its
        // file open and what its rows weigh decoded, which a dataset's entry says so that a compaction counts its inputs
        // without measuring them: two numbers a file and two a column, its heaviest neighbouring chunks and the chunk
        // before, 32 to 40 bytes more on a file of one column. The two ceilings they passed go up by that, 36 and 28
        // bytes past the ones before, to four bytes over their measures (2026-11-21). A blob's workspace counts one
        // number more, what a batch of its rows weighs past the bytes they name, the texts a dictionary keeps once taken
        // off, so that an entry says what a reader's batches weigh and not what its rows name: 8 bytes more a file, and
        // the same two ceilings go up by 8 (2026-11-21). A writer holds the validity of a root that is a nullable struct,
        // a reference null under any other root: 8 bytes more a file, and the same two ceilings go up by 8 (2026-11-22).
        ("containers/zoned_many_zones_nulls", 70_524),   // 69 376 measured, including 40 bytes more on each batch it reads, the public writer and report, and its text column's string bounds; the read back decompresses through one zstd decoder a scan and, reading only, in batches of several zones
        ("distributions/high_cardinality_i64_r8193", 11_516),   // 11 512 measured on 2026-12-31, 1 008 bytes more: the work of the write and that of the read back, by which they take their memory; 10 504 measured on 2026-12-29, 192 bytes more: the lane its calls compute on and the context it is current in; 10 312 measured on 2026-12-29, 128 bytes more: what the writer waits for memory by, where it went past the budget; 10 184 measured on 2026-11-22 with the reference to a nullable root's validity; 10 176 on 2026-11-21 with the open weights' counts and a batch's weight, 10 132 its ceiling before them; 9 864 measured earlier, including the file statistics segment -- a FlatBufferBuilder, a ScalarStore, the bounds in protobuf -- per file, not per row
        ("encodings/fsst", 9_820),   // 9 816 measured on 2026-12-31, 868 bytes more: the work of the write and that of the read back, by which they take their memory; 8 576 measured
        ("encodings/onpair", 9_888),   // 9 528 measured, including the public writer and report and the text column's string bounds
        ("types/utf8_nullable_r1025", 14_012),   // 13 520 measured, its FSST tables reordered on the stack and the trained one reused, including the public writer and report and the text column's string bounds

        // THE REMAINING COMPONENTS, on the write side, so that each has an allocation ratchet:
        // `fastlanes.delta`, `vortex.pco`, `vortex.zstd`, `vortex.map` and `vortex.variant`. Note
        // that what is written here is the CANONICAL form of each file -- our compressor picks the
        // encoding, it does not preserve the source's -- so these axes measure "what does writing
        // this SHAPE of data cost", which is the question a ratchet can answer. Whether our writer
        // re-elects the same encoding is a different question and `bench/crosscheck.sh` is where
        // it is asked.
        ("encodings/fastlanes_delta", 9_092),   // 9 088 measured on 2026-12-31, 32 bytes more: the sums its blocks' statistics keep; 9 056 measured on 2026-12-31, 1 008 bytes more: the work of the write and that of the read back, by which they take their memory; 8 048 measured on 2026-12-29, 192 bytes more as high_cardinality_i64_r8193's above; 7 856 measured on 2026-12-29: 128 bytes more for what the writer waits for memory by, and 48 that came between the two dates; 7 680 measured on 2026-12-28, 72 bytes more: the file Vortex 0.99.0 wrote declares 50 array ids for 43, which the read back opens; 7 648 measured on 2026-11-22 with the reference to a nullable root's validity; 7 640 on 2026-11-21 with the open weights' counts and a batch's weight, 7 604 its ceiling before them; 7 352 measured earlier, including the file statistics segment: per file, not per row; 7 608 on 2026-10-27, 256 bytes more: the writer's fields for object dictionaries, chunk geometry and gathered columns, the NaN counts its blocks' statistics keep, and the read back's scan, which holds its granules' geometry and its pushed predicates
        ("encodings/pco", 8_932),   // 8 928 measured on 2026-12-31, 32 bytes more as fastlanes_delta's above; 8 896 measured on 2026-12-31, 1 008 bytes more: the work of the write and that of the read back, by which they take their memory; 7 888 measured on 2026-12-29, 192 bytes more as high_cardinality_i64_r8193's above; 7 696 measured on 2026-12-29: 128 bytes more for what the writer waits for memory by, and 8 that came between the two dates; 7 560 measured on 2026-10-27, 256 bytes more as fastlanes_delta's above; 7 304 measured in the suite before, where dynamic PGO adds the JIT's instrumentation, 72 bytes that are not the writer's; the read half reads its page sizes in place and keeps the chunk metadata, its ANS tables and the latent states from one decode to the next
        // The read half of this axis decompresses through the scan's `ZstdFrameDecoder`, so a
        // change on the zstd read path can move this ceiling while the write path stays put.
        ("encodings/zstd", 9_828),   // 9 824 measured on 2026-12-31, 1 008 bytes more: the work of the write and that of the read back, by which they take their memory; 8 816 measured on 2026-12-29, 192 bytes more as high_cardinality_i64_r8193's above; 8 464 measured, the FSST table its trial trains reused, including the public writer and report and the text column's string bounds, whose two zone-map fields bring the writer's encoding table enough encodings to grow it once more
        ("encodings/map", 11_988),   // 11 968 measured on 2026-10-27, 488 bytes more as fastlanes_delta's above, the NaN counts kept for each block of the three nodes under the map; 11 480 measured before, including the three nodes the column tree keeps under a map -- the entries, the key, the value -- each with its block lists, its previous row and the map's window cursor: per column, not per row
        ("encodings/variant", 10_248),   // 10 152 measured, including the file statistics segment and the public writer and report: per file, not per row

        // THE TWO ALP SHAPES, so that the ALP write path is watched on both of its cases:
        // `alp` is a column ALP fits, `alprd` is one built to defeat it so that every row becomes a
        // patch. The second is the case that made the patch buffers worth renting, and a ratchet
        // that only held the easy shape would have said nothing about it. Since the writer has
        // ALP-RD, `alprd` is written as ALP-RD rather than plain, its column about an eighth
        // smaller: the ceiling rose by 552 bytes for it, the file's encoding table growing once more
        // for its two extra ids and the plan and its two packed children.
        ("encodings/alp", 9_012),   // 9 008 measured on 2026-12-31, 920 bytes more: the work of the write and that of the read back, by which they take their memory; 7 744 measured, the ALP plan a value rather than an object
        ("encodings/alprd", 9_116),   // 9 112 measured on 2026-12-31, 808 bytes more: the work of the write and that of the read back, by which they take their memory; 7 888 measured
    ];

    // Pricing FSST means training a table and compressing the whole column, and on a column it
    // loses -- which is the common case, because it is priced against zstd and against the plain
    // form -- the heap, the row table and the code stream are all garbage the moment it returns
    // null. So they are rented rather than allocated, with a row as two ints rather than a
    // `ReadOnlyMemory<byte>` in a `List`, and the ceilings above count on it.

    // Repartitioning costs allocation, and that is a trade rather than a regression. A writer that
    // buffers rows needs an arena to buffer them in, and the rows it buffers are materialized into
    // it -- a fixed cost per FILE, plus a second materialization when several batches are
    // concatenated into one chunk. On a file whose rows fit in one block that cost is all there
    // is; on a file large enough to have chunks to save, it buys far fewer chunks, less write
    // allocation, and a scan of the file written that allocates far less. Setting
    // `RowBlockSize = null` writes one chunk per batch and drops that cost, for a caller whose
    // batches are already its chunking.

    /// <summary>
    /// A shape guard, in bytes per row, over and above each file's own ceiling.
    /// </summary>
    /// <remarks>
    /// The per-file ceilings catch a regression on these files. This catches the thing they
    /// cannot: a cost that scales with the DATA rather than the schema would pass every per-file
    /// ceiling the day it was set and fail on the first larger file anyone wrote. Set well above
    /// the worst current figure rather than near it, because it is not the tight bound - it is the
    /// bound that says "still roughly proportional to what it was".
    /// </remarks>
    private const double PerRowCeiling = 600.0;

    [Fact]
    public async Task WritingAllocatesWithinItsPerRowCeiling()
    {
        ReleaseOnlyCeilings.Require();
        Decoders.EnsureRegistered();

        StringBuilder report = new StringBuilder("WRITE ALLOCATIONS: floor of ")
            .Append(Runs.ToString(CultureInfo.InvariantCulture))
            .Append(" runs after ")
            .Append(Warmup.ToString(CultureInfo.InvariantCulture))
            .Append(" warm-ups\n");

        List<string> over = [];
        foreach ((string id, long ceiling) in Files)
        {
            string path = Corpus.Path(id);
            if (!System.IO.File.Exists(path))
            {
                continue;
            }

            (long floor, long rows) = await Measure(path);
            double perRow = rows == 0 ? 0 : (double)floor / rows;
            report.Append("    ")
                .Append(id.PadRight(42))
                .Append(rows.ToString(CultureInfo.InvariantCulture).PadLeft(7))
                .Append(" rows  ")
                .Append(floor.ToString(CultureInfo.InvariantCulture).PadLeft(10))
                .Append(" B  ")
                .Append(perRow.ToString("F1", CultureInfo.InvariantCulture).PadLeft(7))
                .Append(" B/row   ceiling ")
                .Append(ceiling.ToString(CultureInfo.InvariantCulture).PadLeft(10))
                .Append('\n');

            if (floor > ceiling)
            {
                over.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{id} allocated {floor} B against a ceiling of {ceiling}"));
            }

            if (perRow > PerRowCeiling)
            {
                over.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{id} allocated {perRow:F1} B/row against the shape guard of {PerRowCeiling:F1}"));
            }
        }

        Console.Out.Write(report.ToString());
        Assert.True(over.Count == 0, string.Join("\n", over) + "\n" + report);
    }

    /// <summary>Columns of the narrow and the wide schema of the axis below.</summary>
    private const int NarrowColumns = 100;

    private const int WideColumns = 1_000;

    /// <summary>Rows each column of that axis holds, small so that state outweighs data.</summary>
    private const int WideRows = 64;

    /// <summary>
    /// What one more column adds, in bytes: the ceiling that says the cost is a state and not a
    /// scratch. The writer's block scratch is ~130 KiB and measured here is **1 055 B**, a
    /// hundred and twentieth of it, so the claim holds with room; the ceiling is set just above the measurement
    /// as a ratchet, not as a target. It was 1 687 B while the columns compressed side by side kept
    /// their blobs, their new ids and their statistics in arrays of a column each; each chunk is now
    /// emitted by a task of its own, which keeps them. It is 1 199 B since 2026-12-31, with the sums the statistics of a
    /// column and of its open block keep. The blob a column's chunk becomes is assembled in the one
    /// workspace the writer keeps, and every column's zone map in the one scratch completions
    /// share, so a column adds none of either.
    /// </summary>
    /// <remarks>
    /// Under the default, which writes no index, that is the writer's own per-column state and
    /// the compressor's, and it does not move with the rows, which is the shape claim this axis
    /// exists to make. `IndexPolicy.Auto` adds to it the index writer's per-column arrays and the
    /// Bloom builder it abandons at the first block. A thousand columns therefore cost about 2 MB
    /// to write once, against 130 KiB of scratch.
    /// </remarks>
    private const double PerColumnCeiling = 1_210.0;

    /// <summary>The wide schema's own ratchet, in bytes. Measured at 1 212 472 B, the batch built outside the measure.</summary>
    private const long WideCeiling = 1_225_000;

    /// <summary>
    /// The schema axis: a schema of a thousand columns costs a thousand small states and one
    /// scratch, not a thousand scratches.
    /// </summary>
    /// <remarks>
    /// Marginal, not total, because the claim is about the shape of the cost rather than its size.
    /// A per-file ceiling on a thousand columns would pass the day it was set whatever the shape,
    /// so this measures a hundred columns and a thousand of the same rows and divides the
    /// difference by the nine hundred: that number is what one column costs, and it is compared to
    /// what one scratch costs. Sixty-four rows a column, so that a column's data (512 bytes) does
    /// not drown its state. The write takes the default options, as everywhere else in this file.
    /// </remarks>
    [Fact]
    public async Task AThousandColumnsCostAThousandStatesAndOneScratch()
    {
        ReleaseOnlyCeilings.Require();
        Decoders.EnsureRegistered();

        long narrow = await MeasureWide(NarrowColumns);
        long wide = await MeasureWide(WideColumns);
        double perColumn = (double)(wide - narrow) / (WideColumns - NarrowColumns);
        string report = string.Create(
            CultureInfo.InvariantCulture,
            $"WIDE SCHEMA: {NarrowColumns} columns {narrow} B, {WideColumns} columns {wide} B, " +
            $"{perColumn:F0} B per column ({WideRows} rows each)\n");
        Console.Out.Write(report);

        Assert.True(
            perColumn <= PerColumnCeiling,
            string.Create(
                CultureInfo.InvariantCulture,
                $"one column costs {perColumn:F0} B against a ceiling of {PerColumnCeiling:F0}\n{report}"));
        Assert.True(
            wide <= WideCeiling,
            string.Create(CultureInfo.InvariantCulture, $"{wide} B against a ceiling of {WideCeiling}\n{report}"));
    }

    /// <summary>Rows of the degree axis below: two chunks of sixteen blocks.</summary>
    private const int DegreeRows = 262_144;

    /// <summary>
    /// The bytes a write on several threads may allocate past one on one: the states of the methods that awaited its
    /// helpers, those above the fan's own path made anew, a pooled one missed now and then. 728 to 1,256 bytes
    /// measured at 262,144 rows, the most beside the other tests that run alone.
    /// </summary>
    private const long AwaitedStates = 2 << 10;

    /// <summary>
    /// The line a writer of more than four blocks makes once on several lanes, to send its blocks through several at once:
    /// its flights, their stagings and counted rows, the states of its items; and its first four blocks, each sent through
    /// alone on a task of its own before the line is made. 11,368 to 13,624 bytes past one thread measured at 262,144 rows,
    /// over four runs, and 12,672 at twice that (2026-11-17): a writer's, not a row's. Its stagings, four to six as its
    /// flights come and go, made their arrays up front, and the bytes past one thread reached 15,300 to 17,450 over eight
    /// runs; made as a block needs them, 9,970 to 12,740 (2026-11-18). A block that makes its chunk alone cut column by
    /// column (7066ec65) keeps what each column held at each flight's cut, a ring of records by flight and column, and the
    /// slots its cuts write into: 15,152 to 15,712 past one thread at that commit, 12,608 to 13,560 at the one before, and
    /// 15,432 to 16,400 once the writer kept no estimate of its size (2026-11-21), over three runs each.
    /// </summary>
    private const long LineState = 16 << 10;

    /// <summary>
    /// The degree axis: zstd columns compressed side by side on four threads cost nothing one thread
    /// does not. The fan-out, its helpers and the helpers' encoders are the process's, rented by a
    /// writer and given back, and every chunk queues the same helpers again.
    /// </summary>
    /// <remarks>
    /// The counter is process-wide, so what the helpers allocate on the pool's threads is counted.
    /// The batch and the options are built outside the measured region, once for every write. A
    /// write on four threads awaits its helpers rather than block a thread for them: the states of
    /// the methods on the fan's path are pooled, those of the methods above them made anew when they
    /// suspend with it, a few states a write whatever its rows (<see cref="AwaitedStates"/>). Pooled
    /// as well, those slowed a compaction by 1.5 %, at eight lanes as at one, where none awaits a
    /// helper. And it sends its blocks through its line, made once (<see cref="LineState"/>), whose
    /// steps of each block are pooled.
    /// </remarks>
    [Fact]
    public async Task AWriteOnFourThreadsAllocatesWhatAWriteOnOneDoes()
    {
        ReleaseOnlyCeilings.Require();
        Decoders.EnsureRegistered();
        (DType schema, CanonicalArena arena, int root) = Dense(DegreeRows);
        Dictionary<string, EncodingHint> hints = new Dictionary<string, EncodingHint>
        {
            ["k"] = EncodingHint.Zstd,
            ["x"] = EncodingHint.Zstd,
        };
        VortexWriteOptions alone = new VortexWriteOptions { EncodingHints = hints, DegreeOfParallelism = 1 };
        VortexWriteOptions across = alone with { DegreeOfParallelism = 4 };
        Assert.Equal(0, await WriteDense(schema, arena, root, alone));
        Assert.True(await WriteDense(schema, arena, root, across) > 0, "the axis must compress its columns across threads");

        long one = await MeasureDegree(schema, arena, root, alone);
        long four = await MeasureDegree(schema, arena, root, across);
        string report = string.Create(
            CultureInfo.InvariantCulture,
            $"DEGREE: {DegreeRows} rows of zstd columns, one thread {one} B, four threads {four} B\n");
        Console.Out.Write(report);
        Assert.True(four <= one + AwaitedStates + LineState, report);
    }

    /// <summary>The floor of several writes of the degree axis's batch under <paramref name="options"/>.</summary>
    private static async Task<long> MeasureDegree(DType schema, CanonicalArena arena, int root, VortexWriteOptions options)
    {
        for (int i = 0; i < Warmup; i++)
        {
            await WriteDense(schema, arena, root, options);
        }

        long floor = long.MaxValue;
        for (int i = 0; i < Runs; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await WriteDense(schema, arena, root, options);
            floor = Math.Min(floor, GC.GetTotalAllocatedBytes(precise: true) - before);
        }

        return floor;
    }

    /// <summary>
    /// A table written in one call, fewer rows than a chunk, is copied once. Its blocks wait in transit for the chunk, each
    /// copied as the call returns and placed end to end with the others, and the chunk's concatenation borrows them as they
    /// lie. Copied as they waited and again into one buffer as the chunk went out, they were copied twice: 16 % of the
    /// write of a table of wide integers, against 8 % before its rows were taken a block at a time (2026-12-06).
    /// </summary>
    [Fact]
    public async Task ATableWrittenInOneCallFewerRowsThanAChunkIsCopiedOnce()
    {
        const int Rows = 50_000;
        (DType schema, CanonicalArena arena, int root) = Dense(Rows);
        long values = (long)Rows * (sizeof(long) + sizeof(double));
        using CanonicalArena.Listening listening = CanonicalArena.CountMaterialized();
        long before = CanonicalArena.BytesMaterialized;
        _ = await WriteDense(schema, arena, root, s_alone);
        long copied = CanonicalArena.BytesMaterialized - before;
        Console.Out.WriteLine(string.Create(
            CultureInfo.InvariantCulture, $"ONE CALL: {copied} bytes copied for {values} bytes of values"));
        Assert.True(
            copied <= values * 5 / 4,
            string.Create(CultureInfo.InvariantCulture, $"{copied} bytes copied for {values} bytes of values: more than one copy"));
    }

    /// <summary>Writes the degree axis's batch and returns the chunks of columns compressed side by side.</summary>
    /// <remarks>
    /// Its frame kept for the process as the writer's own are: a write on several threads awaits its helpers and suspends,
    /// and the test's own method with it, whose state a plain builder makes anew each time.
    /// </remarks>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    private static async ValueTask<int> WriteDense(DType schema, CanonicalArena arena, int root, VortexWriteOptions options)
    {
        await using VortexFileWriter writer = VortexFileWriter.Create(new NullSink(), schema, options);
        using (RecordBatch batch = new RecordBatch(arena, root, 0))
        {
            await writer.WriteAsync(batch, CancellationToken.None);
        }

        await writer.CompleteAsync(CancellationToken.None);
        return writer.ColumnChunksAcross;
    }

    /// <summary>Keys scattered over twenty bits and sevenths: columns zstd keeps.</summary>
    private static (DType Schema, CanonicalArena Arena, int Root) Dense(int rows)
    {
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        DType f64 = types.Primitive(PType.F64, Nullability.NonNullable);
        DType schema = types.Struct(["k", "x"], [i64, f64], Nullability.NonNullable);
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer keys = arena.Allocate(rows * sizeof(long), sizeof(long), out Span<byte> keyBytes);
        VortexBuffer values = arena.Allocate(rows * sizeof(double), sizeof(double), out Span<byte> valueBytes);
        Span<long> k = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(keyBytes);
        Span<double> x = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, double>(valueBytes);
        for (int row = 0; row < rows; row++)
        {
            k[row] = (row * 7_919L) % 1_000_003;
            x[row] = row / 7.0;
        }

        int[] children =
        [
            arena.AddPrimitive(i64, rows, Validity.NonNullable, PType.I64, keys),
            arena.AddPrimitive(f64, rows, Validity.NonNullable, PType.F64, values),
        ];
        return (schema, arena, arena.AddStruct(schema, rows, Validity.NonNullable, children));
    }

    /// <summary>The floor of several writes of a schema of <paramref name="columns"/> i64 columns.</summary>
    /// <param name="columns">The columns.</param>
    private static async Task<long> MeasureWide(int columns)
    {
        for (int i = 0; i < Warmup; i++)
        {
            await WriteWide(Wide(columns));
        }

        long floor = long.MaxValue;
        for (int i = 0; i < Runs; i++)
        {
            (DType Schema, CanonicalArena Arena, int Root) batch = Wide(columns);
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await WriteWide(batch);
            floor = Math.Min(floor, GC.GetTotalAllocatedBytes(precise: true) - before);
        }

        return floor;
    }

    /// <summary>Writes one batch of a schema of i64 columns, built by <see cref="Wide"/>.</summary>
    /// <param name="built">The schema, the arena holding the columns and the batch's root.</param>
    /// <remarks>
    /// The arena and its buffers are built OUTSIDE the measured region: this axis is about the
    /// writer, and materializing a thousand canonical columns is the caller's cost, whose blocks the
    /// collector counts. What is measured is the write of an already-built batch.
    /// </remarks>
    private static async Task WriteWide((DType Schema, CanonicalArena Arena, int Root) built)
    {
        (DType schema, CanonicalArena arena, int root) = built;

        // The batch's arena gives its blocks back once written: kept by nothing, they would be the collector's, and the next
        // batch built would take from the pool the blocks the writer gave back, leaving the writer to allocate its own.
        using CanonicalArenaReset reset = new CanonicalArenaReset(arena);
        await using VortexFileWriter writer = VortexFileWriter.Create(new NullSink(), schema, s_alone);
        using (RecordBatch batch = new RecordBatch(arena, root, 0))
        {
            await writer.WriteAsync(batch, CancellationToken.None);
        }

        await writer.CompleteAsync(CancellationToken.None);
    }

    /// <summary>A struct of <paramref name="columns"/> i64 columns of <see cref="WideRows"/> rows.</summary>
    /// <param name="columns">The columns.</param>
    private static (DType Schema, CanonicalArena Arena, int Root) Wide(int columns)
    {
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, Nullability.NonNullable);
        string[] names = new string[columns];
        DType[] fields = new DType[columns];
        for (int column = 0; column < columns; column++)
        {
            names[column] = string.Create(CultureInfo.InvariantCulture, $"c{column:D4}");
            fields[column] = i64;
        }

        DType schema = types.Struct(names, fields, Nullability.NonNullable);
        CanonicalArena arena = new CanonicalArena();
        int[] children = new int[columns];
        for (int column = 0; column < columns; column++)
        {
            VortexBuffer buffer = arena.Allocate(WideRows * sizeof(long), sizeof(long), out Span<byte> bytes);
            Span<long> values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(bytes);
            for (int row = 0; row < WideRows; row++)
            {
                // Values a chooser cannot fold away: a constant column would cost nothing to write
                // and the axis would measure an empty writer.
                values[row] = ((long)column * 7_919L) + (row * 104_729L);
            }

            children[column] = arena.AddPrimitive(i64, WideRows, Validity.NonNullable, PType.I64, buffer);
        }

        return (schema, arena, arena.AddStruct(schema, WideRows, Validity.NonNullable, children));
    }

    /// <summary>Rewrites one file through a discarding sink and returns the floor and its rows.</summary>
    private static async Task<(long Floor, long Rows)> Measure(string path)
    {
        long rows = 0;
        for (int i = 0; i < Warmup; i++)
        {
            rows = await Rewrite(path);
        }

        long floor = long.MaxValue;
        for (int i = 0; i < Runs; i++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            rows = await Rewrite(path);
            floor = Math.Min(floor, GC.GetTotalAllocatedBytes(precise: true) - before);
        }

        return (floor, rows);
    }

    /// <summary>
    /// Reads every batch of a file and writes it back out, which is the writer's whole job.
    /// </summary>
    /// <remarks>
    /// <see cref="GC.GetTotalAllocatedBytes"/> rather than the per-thread counter
    /// <see cref="Vorticity.Tests.Scan.PathAllocationTests"/> uses: writing goes through
    /// <c>WriteAsync</c>, and a sink is entitled to complete asynchronously on another thread even
    /// when this one does not. Process-wide is the safe direction to be wrong in - it can only
    /// over-count - and the class runs alone, so there is nothing else to over-count.
    ///
    /// The READ half is inside the measurement and cannot be subtracted without a second harness.
    /// PathAllocationTests prices it: 193 408 B for a full scan of the largest file here. The
    /// figures below are therefore an upper bound on what writing costs, which is the honest
    /// direction for a ceiling.
    ///
    /// The rewrite keeps its frame as the library keeps its own (KeptAsyncMethodBuilder): its open
    /// suspends on the tail read where the system serves none without waiting, Windows, and a
    /// frame of the runtime would charge 180 to 210 bytes a file there and none on Linux.
    /// </remarks>
    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder<>))]
    private static async ValueTask<long> Rewrite(string path)
    {
        long rows = 0;
        await using VortexFile source = await VortexFile.OpenAsync(path, CancellationToken.None);
        await using VortexFileWriter writer = VortexFileWriter.Create(new NullSink(), source.DType, s_alone);

        await foreach (RecordBatch batch in source.ScanBuilder().WithDegreeOfParallelism(1).ExecuteAsync()
            .WithCancellation(CancellationToken.None))
        {
            rows += batch.RowCount;
            await writer.WriteAsync(batch, CancellationToken.None);
        }

        await writer.CompleteAsync(CancellationToken.None);
        return rows;
    }

    /// <summary>A sink that counts and keeps nothing, so the writer is what gets measured.</summary>
    /// <summary>Resets an arena when disposed, so that its blocks go back to the pool.</summary>
    private readonly struct CanonicalArenaReset(CanonicalArena arena) : IDisposable
    {
        public void Dispose() => arena.Reset();
    }

    private sealed class NullSink : ISegmentSink
    {
        public long Position { get; private set; }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        {
            Position += data.Length;
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
