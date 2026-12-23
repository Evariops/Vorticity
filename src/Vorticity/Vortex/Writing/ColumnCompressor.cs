using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Editions;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Writing;

/// <summary>What the writer decided to do with one column chunk.</summary>
internal enum ColumnScheme : byte
{
    /// <summary>Write the canonical array as it is.</summary>
    None = 0,

    /// <summary>Run-end encode it: one entry per run.</summary>
    RunEnd = 1,

    /// <summary>Dictionary encode it: one code per row, one entry per distinct value.</summary>
    Dict = 2,

    /// <summary>
    /// FSST: the scheme high-cardinality text wants, taken where every other rule falls through.
    /// </summary>
    Fsst = 4,

    /// <summary>ALP: the scheme decimal-shaped floats want.</summary>
    Alp = 5,

    /// <summary>
    /// An arithmetic progression, in the metadata: the only scheme that costs nothing per row.
    /// </summary>
    Sequence = 6,

    /// <summary>Frame of reference, then bit-pack: the scheme dense integers want.</summary>
    BitPacked = 3,

    /// <summary>
    /// Zstd: general-purpose compression, for text no symbol table can capture.
    /// </summary>
    /// <remarks>
    /// 7 because 6 is taken. The members are not in numeric order — <c>BitPacked</c> is 3 and sits
    /// last — so appending a member and giving it the number after its neighbour's silently aliases
    /// <c>Sequence</c>, and every sequence column then dispatches to the zstd writer and
    /// dereferences a null plan. Read the numbers, not the order.
    /// </remarks>
    Zstd = 7,

    /// <summary>
    /// ALP-RD: the scheme full-precision floats want, whose high bits recur where no short decimal
    /// form exists.
    /// </summary>
    AlpRd = 8,

    /// <summary>
    /// A decimal whose unscaled values fit 64 bits, written as those integers at the narrowest
    /// signed width that holds them, which then take the integer schemes like any column.
    /// </summary>
    DecimalByteParts = 9,

    /// <summary>
    /// One value on every row, or a null on every row: the scalar and the length, nothing a row.
    /// Decided before any other scheme and before a hint, as a progression is: nothing costs less,
    /// and a reader answers a filter or an aggregate from the one value without expanding it.
    /// </summary>
    Constant = 10,

    /// <summary>
    /// A timestamp's instants as their days, seconds within the day and units within the second,
    /// each then taking the integer schemes: priced against the instants' own best plan.
    /// </summary>
    DateTimeParts = 11,

    /// <summary>
    /// A chunk nulls dominate, nine rows in ten or more: the valid rows' positions and values, and
    /// a null everywhere else, with no validity -- where the nulls' runs would cost more.
    /// </summary>
    Sparse = 12,

    /// <summary>
    /// Text as the longest tokens of a trained dictionary that spell each row, the 256 single bytes
    /// and the pairs a sample repeats, a twelve-bit code each: a trial, like FSST, which it has to
    /// beat by a tenth.
    /// </summary>
    OnPair = 13,

    /// <summary>
    /// Numbers as pco compresses them: entropy-coded bins of their latents, after a consecutive
    /// delta or a common divisor where they pay -- a trial of the size-first profile, for a
    /// primitive of sixteen bits or more.
    /// </summary>
    Pco = 14,
}

/// <summary>The chosen scheme and the indices it needs.</summary>
internal readonly struct ColumnPlan
{
    private ColumnPlan(ColumnScheme scheme, Block<int> gather = default, Block<int> codes = default)
    {
        Scheme = scheme;
        Gather = gather;
        Codes = codes;
    }

    /// <summary>Leave the column alone.</summary>
    internal static ColumnPlan Canonical => new ColumnPlan(ColumnScheme.None);

    /// <summary>
    /// The compressed column, for <see cref="ColumnScheme.Fsst"/>. Carried on the plan rather than
    /// rebuilt by the writer because deciding that FSST pays already required producing it.
    /// </summary>
    internal FsstPlan? Fsst { get; private init; }

    /// <summary>The zstd frame, when <see cref="ColumnScheme.Zstd"/>.</summary>
    internal ZstdPlan? Zstd { get; init; }

    /// <summary>The encoded column, for <see cref="ColumnScheme.Alp"/>.</summary>
    internal AlpPlan? Alp { get; private init; }

    /// <summary>The split column, for <see cref="ColumnScheme.AlpRd"/>.</summary>
    internal AlpRdPlan? AlpRd { get; private init; }

    /// <summary>The base and step, for <see cref="ColumnScheme.Sequence"/>.</summary>
    internal SequencePlan? Sequence { get; private init; }

    /// <summary>
    /// The transform, the width and the exceptions, for <see cref="ColumnScheme.BitPacked"/>.
    /// </summary>
    internal BitPackPlan? BitPack { get; private init; }

    /// <summary>The signed width the unscaled values are written at, for <see cref="ColumnScheme.DecimalByteParts"/>.</summary>
    internal PType PartsPType { get; private init; }

    /// <summary>The row whose value every row holds, for <see cref="ColumnScheme.Constant"/>; -1 when every row is null.</summary>
    internal int ConstantRow { get; private init; }

    /// <summary>The split instants, for <see cref="ColumnScheme.DateTimeParts"/>.</summary>
    internal DateTimePartsPlan? DateTimeParts { get; private init; }

    /// <summary>The dictionary and the code stream, for <see cref="ColumnScheme.OnPair"/>.</summary>
    internal OnPairPlan? OnPair { get; private init; }

    /// <summary>The chunks' metadata and pages, for <see cref="ColumnScheme.Pco"/>.</summary>
    internal PcoPlan? Pco { get; private init; }

    /// <summary>What to do.</summary>
    internal ColumnScheme Scheme { get; }

    /// <summary>
    /// The bytes the chooser priced this plan at, which the encoder's actual output is checked
    /// against before the plan is reused.
    /// </summary>
    /// <remarks>
    /// For an exactly priced scheme it is the formula's number; for a trial it is the encoded size
    /// the trial produced; for the plain column it is the plain column's bytes. Zero means "not
    /// priced" — a plan the reference chooser produced, or a child a scheme invented — and a memory
    /// is never formed from it.
    /// </remarks>
    internal long PredictedBytes { get; init; }

    /// <summary>Whether plan memory produced this plan without pricing the alternatives.</summary>
    internal bool FromMemory { get; init; }

    /// <summary>
    /// Whether this trial took the column from an exactly priced plan by coming in under its price.
    /// That price counts the plan's own layer, its children before they are encoded in turn, and
    /// so runs above what the plan writes: size first holds the trial to the written bytes instead.
    /// </summary>
    internal bool DisplacedExact { get; init; }

    /// <summary>
    /// For a dictionary the ingest-time table priced: the table itself, which owns the codes and
    /// the entries the encoder reads directly — nothing is copied into <see cref="Codes"/> or
    /// <see cref="Gather"/>, which are then empty.
    /// </summary>
    /// <remarks>
    /// Valid until the chunk is released: the plan is consumed inside the same emission that chose
    /// it, and the table is reset only after the segment is written.
    /// </remarks>
    internal DistinctTable? Table { get; init; }

    /// <summary>
    /// For a dictionary of texts <see cref="Table"/> priced, the bytes its rows name past an inline value's, as the table
    /// summed them when the chunk's last block closed (<see cref="DistinctTable.NamedDataBytes"/>); null otherwise.
    /// </summary>
    internal long? TableNamedBytes { get; init; }

    /// <summary>How many entries a dictionary has: codes of <see cref="Table"/>, or rows of <see cref="Gather"/>.</summary>
    internal int Entries { get; init; }

    /// <summary>How many rows the chunk has: how much of <see cref="Codes"/> is a code.</summary>
    internal int Rows { get; init; }

    /// <summary>Whether <see cref="Codes"/> came from the pool and the encoder owes it back.</summary>
    internal bool CodesRented { get; init; }

    /// <summary>Whether a dictionary's <see cref="Gather"/> came from the pool, longer than its entries, and the encoder owes it back.</summary>
    internal bool GatherRented { get; init; }

    /// <summary>A dictionary's first row of each entry, walked for: <see cref="Entries"/> of <see cref="Gather"/>.</summary>
    internal ReadOnlySpan<int> EntryRows => Gather.AsSpan(0, Math.Min(Entries, Gather.Length));

    /// <summary>
    /// The rows to gather as the values child: one per run for <see cref="ColumnScheme.RunEnd"/>,
    /// one per distinct value for <see cref="ColumnScheme.Dict"/>.
    /// </summary>
    internal Block<int> Gather { get; }

    /// <summary>
    /// For <see cref="ColumnScheme.RunEnd"/>, each run's exclusive end row. For
    /// <see cref="ColumnScheme.Dict"/>, each row's dictionary entry.
    /// </summary>
    internal Block<int> Codes { get; }

    /// <summary>The runs <paramref name="starts"/> and <paramref name="ends"/> say, copied into blocks the plan gives back (<see cref="ReleaseCodes"/>).</summary>
    internal static ColumnPlan Runs(ReadOnlySpan<int> starts, ReadOnlySpan<int> ends)
    {
        Block<int> startBlock = Blocks.Rent<int>(starts.Length);
        Block<int> endBlock = Blocks.Rent<int>(ends.Length);
        starts.CopyTo(startBlock);
        ends.CopyTo(endBlock);
        return RentedRuns(startBlock, endBlock, ends.Length);
    }

    /// <summary>
    /// The same, over <paramref name="runs"/> runs of blocks rented longer than them, which go back to the pool once the
    /// plan is written, or let go (<see cref="ReleaseCodes"/>).
    /// </summary>
    internal static ColumnPlan RentedRuns(Block<int> starts, Block<int> ends, int runs) =>
        new ColumnPlan(ColumnScheme.RunEnd, starts, ends) { RunCount = runs, RunsRented = true };

    /// <summary>For <see cref="ColumnScheme.RunEnd"/>, the runs <see cref="Gather"/> and <see cref="Codes"/> hold.</summary>
    internal int RunCount { get; init; }

    /// <summary>Whether a run-end plan's <see cref="Gather"/> and <see cref="Codes"/> are rented, longer than its runs.</summary>
    internal bool RunsRented { get; init; }

    /// <summary>Each run's first row, for a run-end plan.</summary>
    internal ReadOnlySpan<int> RunStarts => Gather.AsSpan(0, RunCount);

    /// <summary>Each run's exclusive end row, for a run-end plan.</summary>
    internal ReadOnlySpan<int> RunEnds => Codes.AsSpan(0, RunCount);

    /// <summary>The dictionary <paramref name="firstOccurrences"/> and <paramref name="codes"/> say, copied into blocks the encoder gives back.</summary>
    internal static ColumnPlan Dictionary(ReadOnlySpan<int> firstOccurrences, ReadOnlySpan<int> codes)
    {
        Block<int> first = Blocks.Rent<int>(firstOccurrences.Length);
        Block<int> codeBlock = Blocks.Rent<int>(codes.Length);
        firstOccurrences.CopyTo(first);
        codes.CopyTo(codeBlock);
        return RentedDictionary(first, firstOccurrences.Length, codeBlock, codes.Length);
    }

    /// <summary>
    /// The same, over blocks rented longer than they are used: <paramref name="firstOccurrences"/> for
    /// <paramref name="entries"/> entries, which the encoder hands back once it has gathered the values, and
    /// <paramref name="codes"/> for <paramref name="rows"/> rows, once it has narrowed them into the arena.
    /// </summary>
    internal static ColumnPlan RentedDictionary(Block<int> firstOccurrences, int entries, Block<int> codes, int rows) =>
        new ColumnPlan(ColumnScheme.Dict, firstOccurrences, codes)
        {
            Rows = rows,
            Entries = entries,
            CodesRented = true,
            GatherRented = true,
        };

    internal static ColumnPlan ForFsst(FsstPlan plan) =>
        new ColumnPlan(ColumnScheme.Fsst) { Fsst = plan };

    internal static ColumnPlan ForZstd(ZstdPlan plan) =>
        new ColumnPlan(ColumnScheme.Zstd) { Zstd = plan };

    internal static ColumnPlan ForAlp(AlpPlan plan) =>
        new ColumnPlan(ColumnScheme.Alp) { Alp = plan };

    internal static ColumnPlan ForAlpRd(AlpRdPlan plan) =>
        new ColumnPlan(ColumnScheme.AlpRd) { AlpRd = plan };

    internal static ColumnPlan ForBitPacking(BitPackPlan plan) =>
        new ColumnPlan(ColumnScheme.BitPacked) { BitPack = plan };

    internal static ColumnPlan ForSequence(SequencePlan plan) =>
        new ColumnPlan(ColumnScheme.Sequence) { Sequence = plan };

    internal static ColumnPlan ForDecimalParts(PType parts) =>
        new ColumnPlan(ColumnScheme.DecimalByteParts) { PartsPType = parts };

    internal static ColumnPlan ForConstant(int row) =>
        new ColumnPlan(ColumnScheme.Constant) { ConstantRow = row };

    internal static ColumnPlan ForOnPair(OnPairPlan plan) =>
        new ColumnPlan(ColumnScheme.OnPair) { OnPair = plan, PredictedBytes = plan.EncodedSize };

    internal static ColumnPlan ForPco(PcoPlan plan) =>
        new ColumnPlan(ColumnScheme.Pco) { Pco = plan, PredictedBytes = plan.Price };

    internal static ColumnPlan ForSparse(long predicted) =>
        new ColumnPlan(ColumnScheme.Sparse) { PredictedBytes = predicted };

    internal static ColumnPlan ForDateTimeParts(DateTimePartsPlan plan) =>
        new ColumnPlan(ColumnScheme.DateTimeParts) { DateTimeParts = plan, PredictedBytes = plan.EncodedSize };

    /// <summary>Hands a rented codes block back, and a run-end plan's rented runs, for a plan written or that will not be.</summary>
    internal void ReleaseCodes()
    {
        if (CodesRented || RunsRented)
        {
            Blocks.Return(Codes);
        }

        if (GatherRented || RunsRented)
        {
            Blocks.Return(Gather);
        }
    }

    /// <summary>Hands back everything a plan that will not be written holds from the pools.</summary>
    internal void Release()
    {
        Zstd?.Release();
        Alp?.Release();
        AlpRd?.Release();
        Fsst?.Release();
        DateTimeParts?.Release();
        OnPair?.Release();
        Pco?.Release();
        ReleaseCodes();
    }

    /// <summary>
    /// One line that says what this plan would write: the scheme, its parameters, and a fingerprint
    /// of the arrays it carries. Two plans with the same description write the same bytes.
    /// </summary>
    /// <remarks>
    /// This is the oracle the two choosers are compared through: plan against plan over the whole
    /// corpus, which catches what byte identity alone would let through — two divergences that
    /// compensate. The arrays are fingerprinted rather than printed because a codes buffer holds one
    /// entry per row, and an order-sensitive hash of them is as good a witness as the entries
    /// themselves for the question being asked, which is whether the two choosers decided the same
    /// thing.
    /// </remarks>
    internal string Describe() => Scheme switch
    {
        ColumnScheme.None => "canonical",
        ColumnScheme.RunEnd =>
            $"runend runs={RunCount} ends={Fingerprint(RunEnds):x} starts={Fingerprint(RunStarts):x}",
        ColumnScheme.Dict when Table is not null =>
            $"dict entries={Entries} rows={Rows} codes={Fingerprint(Table.Codes[..Rows]):x} " +
            $"first={Fingerprint(Table.FirstRows[..Entries]):x}",
        ColumnScheme.Dict =>
            $"dict entries={EntryRows.Length} rows={Rows} codes={Fingerprint(Codes.AsSpan(0, Rows)):x} " +
            $"first={Fingerprint(EntryRows):x}",
        ColumnScheme.BitPacked => Describe(BitPack.GetValueOrDefault()),
        ColumnScheme.Sequence =>
            $"sequence base={Sequence.GetValueOrDefault().BaseBits} step={Sequence.GetValueOrDefault().Step}",
        ColumnScheme.Fsst => $"fsst size={Fsst!.EncodedSize}",
        ColumnScheme.Zstd => $"zstd bytes={Zstd.GetValueOrDefault().CompressedLength} frames={Zstd.GetValueOrDefault().FrameCount}",
        ColumnScheme.Alp =>
            $"alp e={Alp.GetValueOrDefault().ExponentE} f={Alp.GetValueOrDefault().ExponentF} " +
            $"size={Alp.GetValueOrDefault().EncodedSize} patches={Alp.GetValueOrDefault().PatchCount}",
        ColumnScheme.AlpRd =>
            $"alprd right={AlpRd!.RightBitWidth} dictionary={AlpRd.DictionaryLength} " +
            $"exceptions={AlpRd.ExceptionCount} size={AlpRd.EncodedSize}",
        ColumnScheme.DecimalByteParts => $"decimalparts msp={PartsPType}",
        ColumnScheme.Constant => ConstantRow < 0 ? "constant null" : "constant",
        ColumnScheme.Sparse => $"sparse size={PredictedBytes}",
        ColumnScheme.OnPair => $"onpair tokens={OnPair!.Tokens} codes={OnPair.CodeCount} size={OnPair.EncodedSize}",
        ColumnScheme.Pco => $"pco chunks={Pco!.ChunkCount} pages={Pco.PageCount} size={Pco.EncodedSize}",
        ColumnScheme.DateTimeParts =>
            $"datetimeparts days={DateTimeParts!.DaysPType} seconds={DateTimeParts.SecondsPType} " +
            $"subseconds={DateTimeParts.SubsecondsPType} size={DateTimeParts.EncodedSize}",
        _ => Scheme.ToString(),
    };

    private static string Describe(in BitPackPlan packed) =>
        $"bitpacked {packed.Transform} reference={packed.Reference} width={packed.BitWidth} " +
        $"patches={packed.Exceptions} cost={packed.Cost}";

    /// <summary>An order-sensitive 64-bit hash of an index array.</summary>
    private static ulong Fingerprint(ReadOnlySpan<int> values)
    {
        ulong hash = 0x9E3779B97F4A7C15UL;
        for (int i = 0; i < values.Length; i++)
        {
            hash = (hash ^ (uint)values[i]) * 0xBF58476D1CE4E5B9UL;
            hash ^= hash >> 31;
        }

        return hash;
    }
}

/// <summary>Decides how to encode one column chunk.</summary>
/// <remarks>
/// The decision is a set of rules over three properties — run count, distinct count and range — each
/// costing at most one pass, rather than a sampling search over every scheme the edition allows.
/// The thresholds are ratios and deliberately conservative: a column that barely benefits from an
/// encoding still pays for a second array, its metadata and a decode step on every read.
/// </remarks>
internal static class ColumnCompressor
{
    /// <summary>
    /// A run-end array must be this many times smaller than the column before it is worth the
    /// second array and the decode step.
    /// </summary>
    private const int RunEndRatio = 4;

    /// <summary>
    /// The run-end plan for this column, or <see cref="ColumnPlan.Canonical"/> when runs do not pay.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The pass answers one question — are there at most <c>length / RunEndRatio</c> runs — and the
    /// answer is settled the moment the count passes that, so it stops there rather than reading on
    /// to the last row of a column run-end has already lost.
    /// </para>
    /// <para>
    /// A bitmap answers it sixty-four rows at a time. <c>w ^ ((w &lt;&lt; 1) | previous)</c> has a
    /// set bit exactly where a row differs from the one before it, so a whole word's boundaries are
    /// one xor and a popcount, and the positions come out of the word by trailing-zero count, which
    /// only runs as often as there are boundaries. A <c>bool</c> column walked row by row instead
    /// spends its whole write inside <see cref="RowComparer.Equal"/>, two bit reads a row.
    /// </para>
    /// <para>
    /// The bitmap path takes all-valid columns only: a null row is equal to another null row and
    /// unequal to a valid one whatever the bits say, and folding the validity mask into the word
    /// walk would cost a second bitmap and its own offset. The general path below is correct for
    /// those.
    /// </para>
    /// </remarks>
    private static ColumnPlan TryRuns(in CanonicalNode node, in RowComparer comparer, int length)
    {
        int ceiling = length / RunEndRatio;
        if (ceiling < 1)
        {
            return ColumnPlan.Canonical;
        }

        // Each count stops before it writes a run past the ceiling, so the runs are rented to it, and given to the plan
        // that wins: a column of a million rows took two arrays of its rows to count, and two more of its runs to keep.
        Block<int> runStarts = Blocks.Rent<int>(ceiling + 1);
        Block<int> runEnds = Blocks.Rent<int>(ceiling + 1);
        int runCount = node.Kind == CanonicalKind.Bool && node.Validity.IsAllValid
            ? BitmapRuns(node.Bits.Span, node.BitOffset, length, ceiling, runStarts, runEnds)
            : FixedRuns(in node, length, ceiling, runStarts, runEnds, out int fixedRuns)
                ? fixedRuns
                : ViewRuns(in node, length, ceiling, runStarts, runEnds, out int viewRuns)
                    ? viewRuns
                    : comparer.Mask.Bits is { IsEmpty: false } bits
                        ? NullableRuns(in comparer, bits, comparer.Mask.BitOffset, length, ceiling, runStarts, runEnds)
                        : ComparedRuns(in comparer, length, ceiling, runStarts, runEnds);

        if (runCount > ceiling)
        {
            Blocks.Return(runStarts);
            Blocks.Return(runEnds);
            return ColumnPlan.Canonical;
        }

        runEnds[runCount - 1] = length;
        return ColumnPlan.RentedRuns(runStarts, runEnds, runCount);
    }

    /// <summary>
    /// <see cref="ComparedRuns"/> over a column whose validity is a bitmap, sixty-four rows at a time: a row starts a run
    /// where its validity differs from the row before's, as <see cref="BitmapRuns"/> finds it, or where it and the row before
    /// both hold values and the values differ; a word of nulls after a null holds no boundary and is passed over whole. The
    /// same runs, in the same order, the same count past the ceiling.
    /// </summary>
    /// <remarks>
    /// A variant's shredded columns are mostly nulls: walked a row at a time through <see cref="RowComparer.Equal"/>, two
    /// validity reads a row, their search took a fifth of the managed time of a build of the client's log records.
    /// </remarks>
    private static int NullableRuns(
        in RowComparer comparer, ReadOnlySpan<byte> bits, int bitOffset, int length, int ceiling, Span<int> starts, Span<int> ends)
    {
        int runCount = 1;
        starts[0] = 0;
        int shift = bitOffset & 7;
        int firstByte = bitOffset >> 3;
        ulong previous = 0;
        for (int row = 0; row < length; row += 64)
        {
            int take = Math.Min(64, length - row);
            ulong mask = BitWords.Mask(take);
            ulong word = BitWords.Load(bits, firstByte + (row >> 3), shift) & mask;

            // Row 0, which has no predecessor, takes its own bit, so that it starts no run of its own.
            if (row == 0)
            {
                previous = word & 1;
            }

            ulong before = (word << 1) | previous;
            ulong diff = (word ^ before) & mask;

            // The rows that hold a value after a row that holds one: a boundary where the values differ.
            ulong pairs = word & before & mask & (row == 0 ? ~1UL : ulong.MaxValue);
            while (pairs != 0)
            {
                int at = System.Numerics.BitOperations.TrailingZeroCount(pairs);
                if (!comparer.EqualValues(row + at - 1, row + at))
                {
                    diff |= 1UL << at;
                }

                pairs &= pairs - 1;
            }

            previous = (word >> (take - 1)) & 1;
            while (diff != 0)
            {
                if (runCount > ceiling)
                {
                    return runCount;
                }

                int at = row + System.Numerics.BitOperations.TrailingZeroCount(diff);
                ends[runCount - 1] = at;
                starts[runCount] = at;
                runCount++;
                diff &= diff - 1;
            }
        }

        return runCount;
    }

    /// <summary>
    /// The runs of column <paramref name="nodeIndex"/> as <see cref="NullableRuns"/> finds them when its validity is a
    /// bitmap, as <see cref="ViewRuns"/> does for all-valid views, or as <see cref="ComparedRuns"/> does when
    /// <paramref name="compared"/> or for any other column, up to <paramref name="starts"/>' length less one: for the tests,
    /// which hold the walks to the same runs.
    /// </summary>
    internal static int RunsOf(CanonicalArena arena, int nodeIndex, bool compared, Span<int> starts, Span<int> ends)
    {
        RowComparer comparer = new RowComparer(arena, nodeIndex);
        CanonicalNode node = arena.GetNode(nodeIndex);
        int ceiling = starts.Length - 1;
        ValidityMask mask = comparer.Mask;
        if (compared)
        {
            return ComparedRuns(in comparer, node.Length, ceiling, starts, ends);
        }

        if (!mask.Bits.IsEmpty)
        {
            return NullableRuns(in comparer, mask.Bits, mask.BitOffset, node.Length, ceiling, starts, ends);
        }

        return ViewRuns(in node, node.Length, ceiling, starts, ends, out int runs)
            ? runs
            : ComparedRuns(in comparer, node.Length, ceiling, starts, ends);
    }

    /// <summary>Runs by comparing adjacent rows, abandoning once run-end has already lost.</summary>
    /// <returns>The run count, or a value above <paramref name="ceiling"/> when it gave up.</returns>
    private static int ComparedRuns(
        in RowComparer comparer, int length, int ceiling, Span<int> starts, Span<int> ends)
    {
        int runCount = 1;
        starts[0] = 0;
        for (int i = 1; i < length; i++)
        {
            if (comparer.Equal(i - 1, i))
            {
                continue;
            }

            if (runCount > ceiling)
            {
                return runCount;
            }

            ends[runCount - 1] = i;
            starts[runCount] = i;
            runCount++;
        }

        return runCount;
    }

    /// <summary>
    /// The same count over an all-valid column of views this library's kernels wrote, zero past every inline value's
    /// bytes, read a view at a time: two equal views hold one value, and two whose lengths or first four bytes differ, or
    /// that differ past them inside the view, hold two. Only two long values that agree on their length and their first
    /// four bytes compare their bytes, as <see cref="RowComparer.Equal"/> compares every pair: a column of names, its rows
    /// sorted into runs, is decided a word compare a row.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when this shape was handled, <paramref name="runs"/> holding the count;
    /// <see langword="false"/> when the caller must fall back to <see cref="ComparedRuns"/>.
    /// </returns>
    private static bool ViewRuns(
        in CanonicalNode node, int length, int ceiling, Span<int> starts, Span<int> ends, out int runs)
    {
        runs = 0;
        if (node.Kind != CanonicalKind.VarBinView || !node.Validity.IsAllValid)
        {
            return false;
        }

        // Views another writer wrote may hold anything past an inline value's bytes: two such views that differ are told apart
        // by their bytes, where padded ones differ only if their values do. A chunk's columns gathered by a merge's writer copy
        // the views they read, so they are seldom padded, and their search went row by row through the comparer, two validity
        // reads a row: 828 M rows and 4.46 s of a consolidation of metric records' processor (2026-11-18), 1.9 s since. A long
        // value repeated row after row, each row's bytes a copy of their own, is read once a row: the row before's bytes are
        // those the last comparison read, and its buffer is looked up again only when a view names another.
        bool padded = node.Arena.RecordRef(node.Index).PaddedViews;
        ReadOnlySpan<Int128> views = MemoryMarshal.Cast<byte, Int128>(node.Views.Span)[..length];
        ReadOnlySpan<VortexBuffer> buffers = node.DataBuffers;
        ViewValues values = new ViewValues(node);
        ReadOnlySpan<byte> heap = default;
        int heapIndex = -1;
        ReadOnlySpan<byte> read = default;
        int readRow = -1;
        int runCount = 1;
        starts[0] = 0;
        ref Int128 first = ref MemoryMarshal.GetReference(views);
        for (int i = 1; i < views.Length; i++)
        {
            // A run's views, equal when its rows view one copy, passed four at a time.
            while (i + 4 <= views.Length && FourEqual(ref Unsafe.Add(ref first, i - 1)))
            {
                i += 4;
            }

            if (i >= views.Length)
            {
                break;
            }

            Int128 before = views[i - 1];
            Int128 view = views[i];
            if (before == view)
            {
                continue;
            }

            ulong head = (ulong)before;
            uint bytes = (uint)head;
            if (bytes == (uint)(ulong)view && (bytes < 4 || head == (ulong)view))
            {
                if (bytes > ViewInlineBytes)
                {
                    ReadOnlySpan<byte> left = readRow == i - 1 ? read : Buffered(before, i - 1, buffers, ref heap, ref heapIndex);
                    read = Buffered(view, i, buffers, ref heap, ref heapIndex);
                    readRow = i;
                    if (left.SequenceEqual(read))
                    {
                        continue;
                    }
                }
                else if (!padded && values.At(i - 1).SequenceEqual(values.At(i)))
                {
                    continue;
                }
            }

            if (runCount > ceiling)
            {
                runs = runCount;
                return true;
            }

            ends[runCount - 1] = i;
            starts[runCount] = i;
            runCount++;
        }

        runs = runCount;
        return true;
    }

    /// <summary>The bytes a view holds inline, past its length: a longer value lies in a data buffer.</summary>
    private const int ViewInlineBytes = 12;

    /// <summary>Whether the four views after <paramref name="before"/> each equal the one before them: five loads and a test.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool FourEqual(ref Int128 before)
    {
        ref byte at = ref Unsafe.As<Int128, byte>(ref before);
        Vector128<byte> a = Vector128.LoadUnsafe(ref at);
        Vector128<byte> b = Vector128.LoadUnsafe(ref at, 16);
        Vector128<byte> c = Vector128.LoadUnsafe(ref at, 32);
        Vector128<byte> d = Vector128.LoadUnsafe(ref at, 48);
        Vector128<byte> e = Vector128.LoadUnsafe(ref at, 64);
        return ((a ^ b) | (b ^ c) | (c ^ d) | (d ^ e)) == Vector128<byte>.Zero;
    }

    /// <summary>
    /// The bytes of row <paramref name="row"/>, whose <paramref name="view"/> names them in a data buffer: in
    /// <paramref name="heap"/> when it is buffer <paramref name="heapIndex"/>, which otherwise becomes the one it names.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> Buffered(
        Int128 view, int row, ReadOnlySpan<VortexBuffer> buffers, scoped ref ReadOnlySpan<byte> heap, scoped ref int heapIndex)
    {
        ulong tail = (ulong)(view >> 64);
        uint index = (uint)tail;
        uint offset = (uint)(tail >> 32);
        uint size = (uint)(ulong)view;
        if (index != (uint)heapIndex)
        {
            if (index >= (uint)buffers.Length)
            {
                return ArraysThrow.BufferIndex((int)index, buffers.Length).Span;
            }

            heap = buffers[(int)index].Span;
            heapIndex = (int)index;
        }

        return (ulong)offset + size <= (ulong)(uint)heap.Length
            ? heap.Slice((int)offset, (int)size)
            : ArraysThrow.ViewPast(row, offset, size, heap.Length);
    }

    /// <summary>
    /// The same count over a fixed-width, all-valid column, read as raw bits at its own width.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when this shape was handled, in which case <paramref name="runs"/>
    /// holds the count; <see langword="false"/> when the caller must fall back to
    /// <see cref="ComparedRuns"/>.
    /// </returns>
    /// <remarks>
    /// <para>
    /// <see cref="ComparedRuns"/> asks <see cref="RowComparer.Equal"/> once per row, and that call
    /// is two validity lookups, a zero-width test and a switch on the width before it reads
    /// anything — per row, for a column whose kind and width were settled when the comparer was
    /// built. Resolving the width once and reading at it removes all of that from the walk.
    /// </para>
    /// <para>
    /// The comparison is on raw bits, never <c>==</c> on the logical type, and that is what makes
    /// generalizing by width rather than by ptype correct. <see cref="RowComparer"/> reads a 4-byte
    /// row as <see langword="uint"/> and an 8-byte one as <see langword="ulong"/> whatever the
    /// column holds, because -0.0 and +0.0 are different values to a writer and two NaNs with the
    /// same payload are the same value. A <c>float ==</c> loop would fuse the zeros and cut every
    /// run of NaN, changing the runs — and so the bytes. Reading unsigned at the same width
    /// reproduces <see cref="RowComparer.Equal"/> exactly, which is also why a decimal stored in
    /// four bytes may take this path.
    /// </para>
    /// <para>
    /// All-valid columns only, for the same reason <see cref="BitmapRuns"/> is: "null equals null,
    /// and null equals nothing else" is not reproducible from the value bytes, whose contents under
    /// a null row are unspecified.
    /// </para>
    /// </remarks>
    private static bool FixedRuns(
        in CanonicalNode node, int length, int ceiling, Span<int> starts, Span<int> ends, out int runs)
    {
        runs = 0;
        if (!node.Validity.IsAllValid
            || node.Kind is not (CanonicalKind.Primitive or CanonicalKind.Decimal))
        {
            return false;
        }

        int width = node.Kind == CanonicalKind.Decimal
            ? Types.Numerics.DecimalStorage.ByteWidth(node.Storage)
            : node.PType.ByteWidth();

        ReadOnlySpan<byte> values = node.Values.Span;
        switch (width)
        {
            case 1:
                runs = TypedRuns<byte>(values, length, ceiling, starts, ends);
                return true;
            case 2:
                runs = TypedRuns<ushort>(values, length, ceiling, starts, ends);
                return true;
            case 4:
                runs = TypedRuns<uint>(values, length, ceiling, starts, ends);
                return true;
            case 8:
                runs = TypedRuns<ulong>(values, length, ceiling, starts, ends);
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// <see cref="FixedRuns"/> with the width resolved to a type, so the comparison is one load.
    /// </summary>
    /// <remarks>
    /// The vector step skips equal stretches wholesale, which is the shape run-end is being asked
    /// about: a column worth encoding has far fewer boundaries than rows, so most of this walk is
    /// proving that a block has none. Comparing a vector of rows with the vector one row behind it
    /// answers that for the whole vector at once; a vector that holds a boundary falls through to
    /// the scalar step, which finds its exact position. The unaligned second load is the point, not
    /// an oversight.
    /// </remarks>
    internal static int TypedRuns<T>(
        ReadOnlySpan<byte> bytes, int length, int ceiling, Span<int> starts, Span<int> ends)
        where T : unmanaged, IEquatable<T>
    {
        ReadOnlySpan<T> values = MemoryMarshal.Cast<byte, T>(bytes)[..length];
        ref T first = ref MemoryMarshal.GetReference(values);

        int runCount = 1;
        starts[0] = 0;
        int i = 1;

        // A vector of rows against the vector one row behind it: its lanes that differ are the boundaries, each taken from
        // the mask by its trailing zeros, where a vector holding one fell to a row at a time and loaded two vectors again
        // at each row. A column of no runs, the one whose count is given up at the ceiling, paid a vector compare a row.
        if (Vector512.IsHardwareAccelerated && Vector512<T>.IsSupported)
        {
            int lanes = Vector512<T>.Count;
            for (; i + lanes <= length; i += lanes)
            {
                ulong differ = ~Vector512.Equals(Vector512.LoadUnsafe(ref first, (nuint)i), Vector512.LoadUnsafe(ref first, (nuint)(i - 1))).ExtractMostSignificantBits()
                    & (lanes == 64 ? ulong.MaxValue : (1UL << lanes) - 1);
                if (!Note(differ, i, ref runCount, ceiling, starts, ends))
                {
                    return runCount;
                }
            }
        }
        else if (Vector256.IsHardwareAccelerated && Vector256<T>.IsSupported)
        {
            int lanes = Vector256<T>.Count;
            for (; i + lanes <= length; i += lanes)
            {
                ulong differ = ~(ulong)Vector256.Equals(Vector256.LoadUnsafe(ref first, (nuint)i), Vector256.LoadUnsafe(ref first, (nuint)(i - 1))).ExtractMostSignificantBits()
                    & ((1UL << lanes) - 1);
                if (!Note(differ, i, ref runCount, ceiling, starts, ends))
                {
                    return runCount;
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated && Vector128<T>.IsSupported)
        {
            int lanes = Vector128<T>.Count;
            for (; i + lanes <= length; i += lanes)
            {
                ulong differ = ~(ulong)Vector128.Equals(Vector128.LoadUnsafe(ref first, (nuint)i), Vector128.LoadUnsafe(ref first, (nuint)(i - 1))).ExtractMostSignificantBits()
                    & ((1UL << lanes) - 1);
                if (!Note(differ, i, ref runCount, ceiling, starts, ends))
                {
                    return runCount;
                }
            }
        }

        while (i < length)
        {
            if (Unsafe.Add(ref first, i).Equals(Unsafe.Add(ref first, i - 1)))
            {
                i++;
                continue;
            }

            if (runCount > ceiling)
            {
                return runCount;
            }

            ends[runCount - 1] = i;
            starts[runCount] = i;
            runCount++;
            i++;
        }

        return runCount;
    }

    /// <summary>
    /// Notes the boundaries <paramref name="differ"/> holds a bit of, the lanes from row <paramref name="at"/> on: false, the
    /// count past <paramref name="ceiling"/>, once it would note one more than the ceiling allows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Note(ulong differ, int at, ref int runCount, int ceiling, Span<int> starts, Span<int> ends)
    {
        while (differ != 0)
        {
            if (runCount > ceiling)
            {
                return false;
            }

            int boundary = at + BitOperations.TrailingZeroCount(differ);
            ends[runCount - 1] = boundary;
            starts[runCount] = boundary;
            runCount++;
            differ &= differ - 1;
        }

        return true;
    }

    /// <summary>The same count over an all-valid bitmap, a word at a time.</summary>
    private static int BitmapRuns(
        ReadOnlySpan<byte> bits, int bitOffset, int length, int ceiling, Span<int> starts, Span<int> ends)
    {
        int runCount = 1;
        starts[0] = 0;

        // The window slides by whole words, so the shift inside the byte is the same every step and
        // is hoisted out of the loop with the base.
        int shift = bitOffset & 7;
        int firstByte = bitOffset >> 3;
        ulong previous = 0;

        for (int row = 0; row < length; row += 64)
        {
            int take = Math.Min(64, length - row);
            ulong word = BitWords.Load(bits, firstByte + (row >> 3), shift) & BitWords.Mask(take);

            // Row 0 has no predecessor, so it seeds `previous` with its own bit. A zero seed would
            // charge a boundary at row 0 of a column whose first row is set, adding an empty
            // leading run that still decodes correctly and only shows up as a run count disagreeing
            // with the ingest pass's exact one.
            if (row == 0)
            {
                previous = word & 1;
            }

            // Bit j is set where row j differs from row j-1, the first taking its predecessor from
            // the previous word.
            ulong diff = (word ^ ((word << 1) | previous)) & BitWords.Mask(take);
            previous = (word >> (take - 1)) & 1;

            while (diff != 0)
            {
                if (runCount > ceiling)
                {
                    return runCount;
                }

                int at = row + System.Numerics.BitOperations.TrailingZeroCount(diff);
                ends[runCount - 1] = at;
                starts[runCount] = at;
                runCount++;
                diff &= diff - 1;
            }
        }

        return runCount;
    }

    /// <summary>
    /// What a dictionary costs beyond its codes and entries: two more array nodes and their
    /// metadata. Deliberately generous - the point is to refuse encodings that barely pay, not to
    /// squeeze the last byte. <see cref="BitPackPlan"/> carries its own for the same reason.
    /// </summary>
    private const int DictionaryOverhead = 512;

    /// <summary>
    /// The bytes a dictionary plan writes under size first: its entries as it priced them, and its codes at the best of their
    /// bit-packing and a zstd frame of them, which the codes' own cascade takes when they are written. Codes of a few entries
    /// in long runs, a list's elements under a key that repeats its stacks, compress far below their width.
    /// </summary>
    private static long SizeFirstPrice(CanonicalArena arena, in ColumnPlan dictionary, VortexEdition target, ArrayBlobWriter.Workspace? workspace)
    {
        bool packs = Allows(target, "fastlanes.bitpacked");
        int rows = dictionary.Rows;
        long packed = CodeBytes(rows, dictionary.Entries, packs);
        PType ptype = FsstPlan.IndexPType(dictionary.Entries);
        int width = ptype.ByteWidth();

        // The codes' own trial tries a frame from the same size up, so below it the packing is what they cost.
        if (rows == 0 || !Allows(target, "vortex.zstd") || packed >= dictionary.PredictedBytes || (long)rows * width < ZstdMinimumBytes)
        {
            return dictionary.PredictedBytes;
        }

        ReadOnlySpan<int> codes = dictionary.Table is { } table ? table.Codes[..rows] : dictionary.Codes.AsSpan(0, rows);
        VortexBuffer buffer = arena.AllocateUninitialized(rows * width, width, out Span<byte> destination);
        ArrayBlobWriter.WriteIndices(codes, width, destination);
        int node = arena.AddPrimitive(new DTypeArena().Primitive(ptype, Nullability.NonNullable), rows, Arrays.Validity.NonNullable, ptype, buffer);
        if (ZstdPlan.TryBuild(arena, node, packed, workspace, anyGain: true) is not { } frame)
        {
            return dictionary.PredictedBytes;
        }

        long compressed = frame.CompressedLength;
        frame.Release();
        return dictionary.PredictedBytes - packed + Math.Min(packed, compressed);
    }

    /// <summary>
    /// What the codes of <paramref name="rows"/> rows into <paramref name="entries"/> entries cost: bit-packed at the
    /// narrowest width that indexes the entries where <paramref name="packs"/>, as their own cascade writes them at worst;
    /// at the narrowest integer otherwise. Priced so, a dictionary competes with a bit-packing at the bytes both write:
    /// eight status codes, five in a hundred past a bit-packing's width, took 3 bits a row as a dictionary where the
    /// bit-packing and its patches took 6.7, and the codes priced a byte a row lost to it.
    /// </summary>
    private static long CodeBytes(long rows, int entries, bool packs) =>
        packs
            ? ((rows + Arrays.Decoders.Compressed.FastLanes.BlockSize - 1) / Arrays.Decoders.Compressed.FastLanes.BlockSize)
                * Arrays.Decoders.Compressed.FastLanes.BytesPerBlockPerBit * Math.Max(1, 64 - BitOperations.LeadingZeroCount((ulong)Math.Max(entries - 1, 0)))
            : rows * FsstPlan.IndexPType(entries).ByteWidth();

    /// <summary>
    /// The most entries whose codes <see cref="CodeBytes"/> prices as those of <paramref name="entries"/>: the last count
    /// the width that indexes them still holds.
    /// </summary>
    private static int CodeWidthHolds(int entries, bool packs)
    {
        if (!packs)
        {
            return entries <= byte.MaxValue ? byte.MaxValue : entries <= ushort.MaxValue ? ushort.MaxValue : int.MaxValue;
        }

        int bits = Math.Max(1, 64 - BitOperations.LeadingZeroCount((ulong)Math.Max(entries - 1, 0)));
        return bits >= 31 ? int.MaxValue : 1 << bits;
    }

    /// <summary>Below this many rows, a column is a candidate only if it is big in bytes.</summary>
    private const int MinimumRows = 64;

    /// <summary>
    /// ...and this is what "big in bytes" means. A row count alone is the wrong guard: what the
    /// guard is actually for is the fixed cost of a second array and its metadata, a couple of
    /// hundred bytes, so the threshold belongs on the quantity that cost is compared against. A
    /// sixteen-row column holding a megabyte of strings is worth a dictionary; a sixteen-row column
    /// of integers is not, and neither reads as "sixteen".
    /// </summary>
    private const long MinimumBytes = 1024;

    /// <summary>
    /// Column bytes below which zstd is not even priced.
    /// </summary>
    /// <remarks>
    /// A whole zstd pass over a column only to discover it loses is paid on every chunk, so a gate
    /// there must be. It is deliberately low: the float columns that need zstd most are small, and
    /// a gate set from one file's shape excludes the next file's.
    /// </remarks>
    private const long ZstdMinimumBytes = 16 * 1024;

    /// <summary>
    /// The scheme a constant column takes without being expanded, or canonical when it has to be.
    /// </summary>
    /// <param name="arena">The arena holding the node.</param>
    /// <param name="nodeIndex">The column chunk, constant or not.</param>
    /// <param name="target">The edition being written.</param>
    /// <param name="stats">The ingest statistics over exactly these rows, or absent.</param>
    /// <param name="cascade">What the parent knows about this child.</param>
    /// <returns>The plan, or <see cref="ColumnPlan.Canonical"/> to expand and price as usual.</returns>
    /// <remarks>
    /// Expanding a constant costs more than deciding for it. A constant node carries one element
    /// and a row count, and the writer tiles it out to <c>rows * width</c> bytes before the chooser
    /// sees it, because every scheme below reads rows; tiling it a second time to decide dominates
    /// the write of a constant column.
    /// <para>
    /// Such a node is one scalar already, and <c>vortex.constant</c> writes it as one when every row
    /// holds it, or every row is null: the expanded path would reach the same plan through the
    /// ingest pass's counts, and here nothing is expanded at all. A constant with nulls on some rows
    /// only is not one scalar. For it a progression is the one scheme that needs neither the rows
    /// nor a walk — the step between two equal values is zero — so an integer takes it here and
    /// skips the expansion too. Everything else still expands: the guards below are the expanded
    /// path's own, in its order, so a constant this accepts is one that path would have written the
    /// same way, and one it declines takes exactly that route.
    /// </para>
    /// </remarks>
    internal static ColumnPlan ChooseConstant(
        CanonicalArena arena, int nodeIndex, VortexEdition target, in BlockStats stats,
        Cascade cascade)
    {
        CanonicalNode node = arena.GetNode(nodeIndex);
        if (node.Kind != CanonicalKind.Constant)
        {
            return ColumnPlan.Canonical;
        }

        DType dtype = node.DType;
        int length = node.Length;
        if (length > 0 && Allows(target, "vortex.constant"))
        {
            int valid = ValidRows(arena, in node);
            if (valid == length || valid == 0)
            {
                return ColumnPlan.ForConstant(valid == 0 ? -1 : 0);
            }
        }

        long expanded = ExpandedBytes(node, dtype);
        if (expanded < 0)
        {
            return ColumnPlan.Canonical;
        }

        // The small-column guard, on the bytes the expansion would have produced.
        if (length < MinimumRows && expanded < MinimumBytes)
        {
            return ColumnPlan.Canonical;
        }

        if (!Allows(target, "vortex.sequence") || cascade.SequenceIsDead)
        {
            return ColumnPlan.Canonical;
        }

        bool measured = stats.IsPresent && stats.Rows == length;
        if (dtype.Kind == DTypeKind.Primitive && dtype.PType.IsInteger()
            && !(measured && stats.DeltaKnown && stats.DeltaBroken))
        {
            if (SequencePlan.OfConstant(node) is { } sequence)
            {
                return ColumnPlan.ForSequence(sequence) with { PredictedBytes = 0 };
            }
        }

        // One run, reached the way the expanded path reaches it: the pass counted the runs, there is
        // one of them, and inside the ratio run-end wins before anything else is priced. A run of
        // one costs a flat 32 whatever the column holds, so there is no size to reproduce either,
        // and the values child is the constant filtered down to a row, which is a constant.
        if (!Allows(target, "vortex.runend") || cascade.RunsAreDead || length / RunEndRatio < 1
            || !measured || !stats.HasRunBoundaries || stats.RunCount != 1)
        {
            return ColumnPlan.Canonical;
        }

        return ColumnPlan.Runs([0], [length]) with { PredictedBytes = 0 };
    }

    /// <summary>
    /// What <see cref="DataBytes"/> would report once <paramref name="node"/> is expanded, or -1
    /// for a constant whose expanded form this does not account for.
    /// </summary>
    /// <remarks>
    /// A constant of a fixed-width kind expands to one value per row. One of strings expands to a
    /// view per row over a single copy of the element, and a value short enough to sit inside its
    /// view leaves no copy at all.
    /// </remarks>
    private static long ExpandedBytes(CanonicalNode node, DType dtype)
    {
        long rows = node.Length;
        switch (dtype.Kind)
        {
            case DTypeKind.Primitive:
                return rows * dtype.PType.ByteWidth();

            case DTypeKind.Utf8:
            case DTypeKind.Binary:
            {
                int element = node.ConstantElement.Length;
                return (rows * Arrays.Decoders.Canonical.CanonicalSupport.ViewSize)
                    + (element <= Arrays.Decoders.Canonical.CanonicalSupport.MaxInlineViewLength
                        ? 0
                        : element);
            }

            default:
                return -1;
        }
    }

    /// <summary>Picks a scheme for the canonical node at <paramref name="nodeIndex"/>.</summary>
    /// <param name="arena">The arena holding the node.</param>
    /// <param name="nodeIndex">The column chunk.</param>
    /// <param name="target">
    /// The edition being written. The candidate list is derived from it before the column is read
    /// at all, which is the only arrangement that works: otherwise a scheme is elected on suitable
    /// data and the write then fails at serialization because the target does not contain its id.
    /// Failing the write is the right last-resort assertion; it must never be the nominal path.
    /// </param>
    /// <param name="stats">
    /// What the ingest pass already knows about exactly these rows. A candidate that can be priced
    /// from them is priced from them and runs no pass of its own.
    /// <para>
    /// The summary is checked against the node rather than trusted: one whose row count disagrees
    /// with the column is not this column's, and the only honest answer is then to measure, so a
    /// plumbing slip costs a pass and can never produce a wrong plan. A child of a cascade passes
    /// none, and takes that path.
    /// </para>
    /// </param>
    /// <param name="cascade">
    /// What the parent already knows about this column, when it is a child a scheme produced. Every
    /// claim it carries is a proof written out in <see cref="Cascade"/>, so a candidate it declares
    /// dead is one this method would have declined anyway: the plan is the same plan and not a byte
    /// moves. An absent cascade — the default, and what every top-level column passes — claims
    /// nothing.
    /// </param>
    /// <param name="chunk">
    /// The cursor the summary came from, for the statistics that are too big to travel inside it:
    /// the bit-width histograms, the distinct table and its codes buffer. Absent means the same
    /// thing it means everywhere else here: measure it yourself.
    /// </param>
    /// <param name="workspace">
    /// The writer's blob workspace, whose zstd encoder a trial compresses in so that the encoder's
    /// context is made once per writer rather than once per trial; absent, a trial makes its own.
    /// </param>
    /// <returns>The plan; <see cref="ColumnPlan.Canonical"/> when nothing wins.</returns>
    internal static ColumnPlan Choose(
        CanonicalArena arena, int nodeIndex, VortexEdition target = EditionRegistry.Newest,
        in BlockStats stats = default, Cascade cascade = default, ChunkStats chunk = default,
        ArrayBlobWriter.Workspace? workspace = null)
    {
        // The chooser by formulas is the one whose plan is returned. It decides under the run-end
        // rule this writer applies -- run-end wins outright inside its ratio -- because that rule is
        // the one the differential proves byte-identical over the corpus; pricing run-end against
        // the other candidates changes a handful of chunks and is weighed on its own before it is
        // taken.
        DifferentialProbe? probe = workspace?.Probes?.Differential;

        // A column's chunk says so for itself; a child, which has no chunk of its own, takes it
        // from the writer's workspace, so that the size-first profile reaches every array written.
        // A dry chunk is the one exception: it asks for the plan every other profile writes.
        bool sizeFirst = chunk.SizeFirst || (!chunk.IsDry && workspace is { SizeFirst: true });
        ColumnPlan plan = ChooseByFormula(
            arena, nodeIndex, target, in stats, cascade, chunk,
            runEndCompetes: sizeFirst || (probe is not null && probe.RunEndCompetes), workspace, sizeFirst);

        // The oracle: when a test has installed a probe, the other chooser runs on the same chunk
        // with the same inputs and the two decisions are compared plan against plan, with the
        // candidate-by-candidate one standing as the reference. The probe is the writer's, which
        // hands it to its own workspaces, so two tests writing at once cannot see each other's chunks.
        if (probe is not null)
        {
            ColumnPlan reference = ChooseToday(arena, nodeIndex, target, in stats, cascade, chunk, workspace);
            // A plan memory produced is marked as such: the reference prices every candidate on
            // every chunk, so where memory skipped that and reached another verdict the two differ
            // by design, and the test counts those apart from real disagreements.
            string chosen = plan.Describe();
            string expected = reference.Describe();
            if (chosen != expected)
            {
                probe.Report(nodeIndex, (plan.FromMemory ? "memory " : "") + chosen, expected);
            }

            // The reference plan is thrown away, and a zstd frame, ALP's integers and patches, an
            // FSST code stream and row tables or a row of dictionary codes among its candidates is
            // holding a pooled buffer that nothing will write.
            reference.Release();
        }

        return plan;
    }

    /// <summary>What a test installs to compare the two choosers, and which rule to compare under.</summary>
    /// <param name="RunEndCompetes">
    /// <see langword="false"/> holds the formula chooser to the rule in force — run-end wins
    /// outright once inside its ratio — and the two must then agree on every chunk of the corpus,
    /// which is the test of the harness itself. <see langword="true"/> lets run-end compete in
    /// bytes against the other candidates, and every disagreement is then a plan that rule would
    /// change, with its cost on both sides.
    /// </param>
    /// <param name="Report">Called per disagreeing chunk with the node and the two descriptions.</param>
    internal sealed record DifferentialProbe(bool RunEndCompetes, Action<int, string, string> Report);

    /// <summary>The chooser by order: candidates in a fixed order, the first that wins returns.</summary>
    private static ColumnPlan ChooseToday(
        CanonicalArena arena, int nodeIndex, VortexEdition target, in BlockStats stats,
        Cascade cascade, ChunkStats chunk, ArrayBlobWriter.Workspace? workspace)
    {
        CanonicalNode node = arena.GetNode(nodeIndex);
        int length = node.Length;
        bool measured = stats.IsPresent && stats.Rows == length;

        // One value, or nulls only, before anything, the small-column guard included: nothing costs
        // less whatever the kind and the length, and the one node it writes is no second array.
        ColumnPlan constant = ConstantOf(arena, in node, target, in stats, measured);
        if (constant.Scheme != ColumnScheme.None)
        {
            return constant;
        }

        if (!IsComparable(node.Kind) || (length < MinimumRows && DataBytes(node) < MinimumBytes))
        {
            return ColumnPlan.Canonical;
        }

        ColumnPlan sparse = SparseOf(in node, target, in stats, measured);
        if (sparse.Scheme != ColumnScheme.None)
        {
            return sparse;
        }

        ColumnPlan decimalParts = DecimalPartsOf(arena, node, target);
        if (decimalParts.Scheme != ColumnScheme.None)
        {
            return decimalParts;
        }

        // First, because where it applies nothing else can beat it: an arithmetic progression goes
        // entirely into the metadata, so a `vortex.primitive` node and its whole buffer become one
        // node and about thirty bytes. There is no byte comparison to make - every other scheme
        // costs something per row and this one costs nothing.
        //
        // The ingest pass has already answered it. Its steps are exact, so a column it disqualified
        // is not offered the walk at all, and one it confirmed is built in constant time from
        // `v[1] - v[0]`. That is worth having because most columns reaching the walk really are
        // progressions, so the walk reads almost all of their rows rather than bailing early.
        if (Allows(target, "vortex.sequence") && !cascade.SequenceIsDead)
        {
            bool knownSteps = measured && stats.DeltaKnown;
            if (!knownSteps || !stats.DeltaBroken)
            {
                if (SequencePlan.TryBuild(node, stepsAreConstant: knownSteps) is { } sequence)
                {
                    return ColumnPlan.ForSequence(sequence);
                }
            }
        }

        // The comparer is built only if something will compare. Its two consumers are the run scan
        // and the dictionary probe, and a cascade that declares both dead -- a dictionary's codes,
        // a run-end's ends -- leaves nothing to compare with.
        RowComparer comparer = cascade.RunsAreDead && cascade.DictionaryIsDead
            ? default
            : new RowComparer(arena, nodeIndex);

        // One pass for runs. It is the cheaper of the two and wins outright when it wins.
        //
        // The scan's arrays are rented and sized for the worst case, which is one run per row. Two
        // `List<int>` growing by doubling would be cheapest exactly when run-end wins -- few runs,
        // few reallocations -- and most expensive when it loses, because a column with no runs at
        // all makes both lists grow to one entry per row and then throws them away; a column of
        // distinct measurements is the common case.
        //
        // The `finally` covers the scan and the verdict and nothing after: the arrays are dead the
        // moment the plan has copied the prefixes it keeps, and the schemes weighed below never see
        // them.
        //
        // The scan does not run when its answer cannot be used, and it stops as soon as the answer
        // is settled: `Allows` is tested before the pass, so an edition without `vortex.runend`
        // never pays for a count it would throw away, and a count that has passed the point where
        // run-end can win ends the walk instead of reading the rest of an interleaved column.
        //
        // It does not run at all when the answer is already known. The ingest pass counts run
        // boundaries as it reads the rows for the zone map, so the verdict is one comparison -- and
        // the two `int[length]` rentals the scan makes on every comparable column of every chunk
        // happen only for a plan that is going to be kept.
        if (Allows(target, "vortex.runend") && !cascade.RunsAreDead)
        {
            bool known = measured && stats.HasRunBoundaries;

            // One run needs no scan at all: a column whose every row is equal has exactly one run
            // and its boundaries are [0, length). Discovering that row by row -- or bit by bit, for
            // an all-null column -- is most of such a column's write, and the count already says
            // so.
            if (known && stats.RunCount == 1 && length / RunEndRatio >= 1)
            {
                return ColumnPlan.Runs([0], [length]);
            }

            if (!known || stats.RunCount <= length / RunEndRatio)
            {
                ColumnPlan runs = TryRuns(in node, in comparer, length);
                if (runs.Scheme != ColumnScheme.None)
                {
                    return runs;
                }
            }
        }

        // Dense integers: a column of a million distinct measurements has no dictionary worth
        // building and a very good bit width. The frame of reference is the column's minimum, which
        // the ingest pass already has, so nothing here walks every row of every integer column to
        // find it. An all-null column is decided here too -- `BitPackPlan` has nothing to measure a
        // width against and says so -- so that case does not walk the rows either.
        bool integers = node.Kind == CanonicalKind.Primitive && node.PType.IsInteger();
        BitPackPlan? packed = null;
        if (Allows(target, "fastlanes.bitpacked") && !(measured && integers && !stats.HasBounds))
        {
            // The widths come from the ingest pass when it has them, and this is the only place
            // that asks. The buffer is on the stack because the answer is a small fixed set of
            // counters and its consumer returns before this frame does.
            Span<int> ingested = stackalloc int[BitPackWidths.Length];
            bool haveWidths = measured && integers && !stats.WidthsBroken && chunk.Widths(ingested);

            packed = BitPackPlan.TryBuild(
                arena, node, zigzag: Allows(target, "vortex.zigzag"),
                reference: cascade.Reference
                    ?? (measured && integers ? Reference(node, in stats) : null),
                ingested: haveWidths ? ingested : default);
        }

        if (packed is { Transform: BitPackTransform.Frame } && !Allows(target, "fastlanes.for"))
        {
            packed = null;
        }

        // ...but "has a good bit width" is not "is the best scheme", so the bit-packing and the
        // dictionary are compared rather than ordered. Returning the bit-packed plan as soon as it
        // beats the canonical column costs bytes on a nullable integer column a dictionary handles
        // better, which patches make reachable. Both are priced in bytes; whichever is cheaper
        // wins.
        long plain = node.Kind == CanonicalKind.VarBinView
            ? PlainBinarySize(arena, node, measured ? stats.TotalBytes : -1)
            : DataBytes(node);

        // A second pass for distinct values, over a column the runs did not capture. The run count
        // bounds the distinct count from above, so this only runs when the data is genuinely
        // interleaved rather than merely repetitive -- and the budget is what the best plan so far
        // costs, so a dictionary that cannot beat the bit-packing abandons that much sooner.
        //
        // The table answers first, the walk only when it cannot. The ingest pass has already handed
        // every row of this chunk its code, in first-seen order, and owns the distinct values;
        // pricing is then arithmetic on its counts and the plan is a copy of its buffers. The walk
        // stays as the fallback for a cursor that cannot serve -- a child a scheme produced, a chunk
        // the table abandoned -- and the writer counts every such fallback through the same
        // predicate, so it cannot go quiet.
        long budget = packed is { } bitPacking ? Math.Min(plain, bitPacking.Cost) : plain;

        // A timestamp's split instants, against the bit-packing, and the dictionary against both.
        DateTimePartsPlan? temporal = TemporalParts(arena, in node, target, cascade, budget);
        if (temporal is not null)
        {
            budget = temporal.EncodedSize;
        }

        // A float's ALP, which the dictionary then has to beat, as an integer's has to beat its bit-packing.
        bool sizeFirst = chunk.SizeFirst || (!chunk.IsDry && workspace is { SizeFirst: true });
        AlpPlan? alp = AlpAhead(arena, nodeIndex, in node, target, cascade, in chunk, length, plain, sizeFirst, out bool alpPriced);
        ColumnPlan dictionary = ColumnPlan.Canonical;
        if (Allows(target, "vortex.dict") && !cascade.DictionaryIsDead)
        {
            long against = alp is { } ahead ? Math.Min(budget, ahead.EncodedSize + DictionaryOverhead) : budget;
            dictionary = chunk.TableServes(length)
                ? TabledDictionary(node, in chunk, length, against, Allows(target, "fastlanes.bitpacked"))
                : Dictionary(arena, node, comparer, length, against, Allows(target, "fastlanes.bitpacked"));
        }
        if (dictionary.Scheme != ColumnScheme.None)
        {
            alp?.Release();
            temporal?.Release();
            return Sliceable(in dictionary, arena, nodeIndex, in node, target, workspace?.GranuleRows ?? 0, plain);
        }

        if (temporal is not null)
        {
            alp?.Release();
            return ColumnPlan.ForDateTimeParts(temporal);
        }

        if (packed is { } winner)
        {
            alp?.Release();
            return ColumnPlan.ForBitPacking(winner);
        }

        return Trials(arena, nodeIndex, node, target, plain, cascade.IsValuesChild, cascade.Owner, workspace, alpPriced, alp);
    }

    /// <summary>
    /// A float column's ALP, priced before its dictionary is walked for, so that the dictionary has to beat it as an
    /// integer's dictionary has to beat its bit-packing; null when it was not priced, or when it does not pay against the
    /// plain column, which <paramref name="priced"/> tells apart.
    /// </summary>
    /// <remarks>
    /// The dictionary is an exact verdict and goes before the trials, so it used to be held to the plain column alone,
    /// where ALP, the trial a float column of short decimals takes, writes a fraction of it. Its codes priced at a byte or
    /// more a row lost there; priced as they pack, they won: the per-encoding corpus's float32 column went out as a
    /// dictionary on three chunks of four, 2,771,236 bytes where ALP writes 2,130,020, in three times ALP's write. The walk
    /// held to the plain column also read most of a chunk of measurements before it could prove the dictionary lost, where
    /// ALP's bytes prove it much sooner.
    /// <para>
    /// Only for a dictionary the walk prices. A table that serves is a dictionary that held on the chunk before, whose
    /// price is arithmetic where ALP's is a pass over the values: a column of a few distinct floats would pay that pass on
    /// every chunk for a verdict it already has. Not under size first, whose smallest trial displaces a dictionary larger
    /// than it already, nor for the values child of a scheme, whose trials the owner remembers.
    /// </para>
    /// </remarks>
    private static AlpPlan? AlpAhead(
        CanonicalArena arena, int nodeIndex, in CanonicalNode node, VortexEdition target, Cascade cascade, in ChunkStats chunk,
        int length, long plain, bool sizeFirst, out bool priced)
    {
        priced = !sizeFirst && !cascade.IsValuesChild
            && node.Kind == CanonicalKind.Primitive && node.PType.IsFloat()
            && Allows(target, "vortex.alp") && Allows(target, "vortex.dict") && !cascade.DictionaryIsDead
            && !chunk.TableServes(length);
        return priced ? AlpPlan.TryBuild(arena, nodeIndex, plain) : null;
    }

    /// <summary>
    /// The three schemes whose cost is not a function of the statistics — ALP, zstd, FSST — each
    /// tried under <paramref name="budget"/> as its abort bound.
    /// </summary>
    /// <remarks>
    /// Shared by both choosers, which is what makes their comparison a comparison of the
    /// exactly-priced candidates alone: whatever the formulas decide, the trials that follow are
    /// the same code under the same ceiling, so a disagreement between the two can only come from
    /// the arithmetic.
    /// </remarks>
    /// <param name="arena">The arena holding the node.</param>
    /// <param name="nodeIndex">The column chunk.</param>
    /// <param name="node">The same chunk, resolved.</param>
    /// <param name="target">The edition being written.</param>
    /// <param name="budget">The bytes the trial has to beat: the best exact plan's, or the plain column's.</param>
    /// <param name="gatesOff">
    /// Whether the size gate in front of zstd is lifted — the values child of a scheme is small by
    /// construction and its trial cheap, so the guard has nothing to guard
    /// (<see cref="Cascade.IsValuesChild"/>).
    /// </param>
    /// <param name="owner">
    /// For the values child of a dictionary or a run-end, the column they come from, which remembers
    /// what the trials made of its last chunk's values; null for any other column.
    /// </param>
    /// <param name="workspace">The writer's blob workspace, for the zstd trial's encoder; null for one of its own.</param>
    /// <param name="alpPriced">Whether <see cref="AlpAhead"/> priced ALP already, under the same <paramref name="budget"/>.</param>
    /// <param name="alp">What it priced, which the trial takes rather than encode the column again; null when ALP did not pay.</param>
    private static ColumnPlan Trials(
        CanonicalArena arena, int nodeIndex, CanonicalNode node, VortexEdition target, long budget,
        bool gatesOff, IValuesMemory? owner, ArrayBlobWriter.Workspace? workspace, bool alpPriced = false, AlpPlan? alp = null)
    {
        // Values zstd took the chunk before go to zstd alone, when it prices them; every candidate
        // is tried again one chunk in eight, and on every chunk of a size-first write.
        IValuesMemory? remembers = gatesOff && workspace is not { SizeFirst: true } ? owner : null;
        ColumnPlan plan = Candidates(arena, nodeIndex, node, target, budget, gatesOff, remembers is { ValuesHeldByZstd: true }, workspace, out bool everyCandidate, alpPriced, alp);
        remembers?.NoteValues(plan.Scheme, everyCandidate);
        return plan;
    }

    /// <summary>
    /// The trials themselves, with FSST and OnPair passed over when zstd prices the column and
    /// <c>zstdAlone</c> says it took its values the chunk before; <c>everyCandidate</c> says
    /// whether they were tried.
    /// </summary>
    private static ColumnPlan Candidates(
        CanonicalArena arena, int nodeIndex, CanonicalNode node, VortexEdition target, long budget,
        bool gatesOff, bool zstdAlone, ArrayBlobWriter.Workspace? workspace, out bool everyCandidate,
        bool alpPriced = false, AlpPlan? alpAhead = null)
    {
        everyCandidate = true;

        // Every ceiling below is derived from this one.
        long plain = budget;

        // Last, and only for text: a high-cardinality string column defeats runs, defeats
        // dictionaries and has no frame of reference, which is precisely the case FSST exists for.
        // Tried here rather than earlier because a dictionary is cheaper to decode when it applies.
        // Floats get their own scheme, for the same reason integers get frame of reference: a
        // column of prices or coordinates is a column of short decimals, and the integer they
        // scale to bit-packs where the double never could.
        // ALP priced ahead of the dictionary is taken as it was priced, under this same ceiling.
        if (node.Kind == CanonicalKind.Primitive && node.PType.IsFloat() && Allows(target, "vortex.alp"))
        {
            if ((alpPriced ? alpAhead : AlpPlan.TryBuild(arena, nodeIndex, plain)) is { } alp)
            {
                return ColumnPlan.ForAlp(alp) with { PredictedBytes = alp.EncodedSize };
            }
        }

        // The floats ALP refuses, those with no short decimal form, still share their high bits,
        // and ALP-RD cuts those off into a dictionary of eight. It decodes at the speed of the
        // bit-packing underneath it and a row at a time, so a take reads only the rows it wants,
        // where a zstd frame is decompressed whole. So zstd, still held to the quarter it has to
        // save on the plain form, now also has to save a tenth on ALP-RD -- the margin it has to
        // clear against FSST, for the same reason. A tighter bar than that would hand ALP-RD
        // columns zstd makes a fifth smaller, and the file would grow for a faster read no one
        // asked for. The search's estimate stands in for ALP-RD's bytes until zstd has lost, so
        // that the split, which reads every row, is made only for a plan that will be kept: on
        // values that repeat, zstd wins by several times.
        AlpRdPlan.Cut? cut = null;
        if (node.Kind == CanonicalKind.Primitive && node.PType.IsFloat() && Allows(target, "vortex.alprd")
            && AlpRdPlan.Search(arena, nodeIndex) is { } found
            && found.EstimatedBytes(node.Length) * 10 < plain * 9)
        {
            cut = found;
        }

        // Zstd is compared with FSST rather than reached when FSST fails, and the difference is the
        // whole point: a string column FSST wins on can still be smaller as a zstd frame, so
        // running zstd only once every other scheme has declined is cheap and useless. A scheme
        // that wins is not a scheme that wins by enough.
        //
        // The cheap candidate is priced first, and that ordering changes the cost, not the outcome.
        // Pricing zstd is one pass to build the value stream and one call into the library; pricing
        // FSST is a symbol-table training run plus a compression of the whole column, and paying
        // that on a column zstd then takes throws the entire result away. Priced this way round,
        // FSST is handed the size it has to beat and stops as soon as its code stream passes it.
        //
        // What keeps it affordable in the other direction is the size gate: columns below it are
        // exactly the ones where the absolute saving cannot repay either pass.
        ZstdPlan? frame = null;
        if (node.Kind is CanonicalKind.VarBinView or CanonicalKind.Primitive
            && Allows(target, "vortex.zstd")
            && (gatesOff || DataBytes(node) >= ZstdMinimumBytes))
        {
            // The primitive margin keeps a frame below three quarters of the size it is handed:
            // six fifths of ALP-RD's bytes makes that nine tenths of them.
            frame = ZstdPlan.TryBuild(
                arena, nodeIndex,
                cut is { } priced ? Math.Min(plain, priced.EstimatedBytes(node.Length) * 6 / 5) : plain,
                workspace);
        }

        if (cut is { } chosen)
        {
            if (frame is { } priced)
            {
                return ColumnPlan.ForZstd(priced) with { PredictedBytes = priced.CompressedLength };
            }

            // The exact split can still miss the margin the estimate cleared, when the rows the
            // sample skipped hold more exceptions; the column then stays as it is.
            if (AlpRdPlan.TryBuild(arena, nodeIndex, plain, in chosen) is { } split)
            {
                return ColumnPlan.ForAlpRd(split) with { PredictedBytes = split.BufferBytes };
            }
        }

        // Values zstd took the chunk before, and prices again, are its alone this chunk.
        bool rest = !(zstdAlone && frame is not null);
        everyCandidate = rest;

        FsstPlan? fsst = null;
        if (rest && node.Kind == CanonicalKind.VarBinView && Allows(target, "vortex.fsst"))
        {
            // Two bars, and FSST has to clear both, so the ceiling handed down is the tighter one.
            //
            //   * its own margin against the plain form:  encoded * 10 <= plain * 9, where the
            //     plain form is the cheaper of the two serializations and not the view form. A
            //     binary column of incompressible bytes is smaller as `vortex.varbin` - four-byte
            //     offsets rather than sixteen-byte views - than as anything FSST can do with it,
            //     so comparing against the view form alone makes FSST look like a win on exactly
            //     those columns.
            //   * beating a zstd frame that priced: zstd takes the column when
            //     zstdBytes * 10 < encoded * 9, so FSST keeps it only while encoded * 9 <= zstdBytes * 10.
            //
            // Both are integer comparisons and both are turned into a ceiling on `encoded` by
            // flooring, which is exact because `encoded` is an integer. The two together are the
            // condition under which FSST takes the column when it is priced first.
            long ceiling = plain * 9 / 10;
            if (frame is { } priced)
            {
                ceiling = Math.Min(ceiling, priced.CompressedLength * 10L / 9);
            }

            fsst = FsstPlan.TryBuild(arena, nodeIndex, ceiling);
        }

        // OnPair, on text the same bars hold for, and a tenth under FSST where FSST priced: two
        // encodings that decode alike, so the second has to be worth it. Its training scans a
        // sample, and the sample's codes decide before the pass over every row.
        if (rest && node.Kind == CanonicalKind.VarBinView && node.DType.Kind == DTypeKind.Utf8 && Allows(target, "vortex.onpair"))
        {
            long ceiling = plain * 9 / 10;
            if (frame is { } priced)
            {
                ceiling = Math.Min(ceiling, priced.CompressedLength * 10L / 9);
            }

            if (fsst is not null)
            {
                ceiling = Math.Min(ceiling, fsst.EncodedSize * 9 / 10);
            }

            if (OnPairPlan.TryBuild(arena, nodeIndex, ceiling) is { } onpair)
            {
                fsst?.Release();
                frame?.Release();
                return ColumnPlan.ForOnPair(onpair);
            }
        }

        if (fsst is not null)
        {
            // The zstd plan lost, and it is holding a pooled buffer that nothing will write.
            frame?.Release();
            return ColumnPlan.ForFsst(fsst) with { PredictedBytes = fsst.EncodedSize };
        }

        if (frame is { } kept)
        {
            return ColumnPlan.ForZstd(kept) with { PredictedBytes = kept.CompressedLength };
        }

        return ColumnPlan.Canonical with { PredictedBytes = plain };
    }

    /// <summary>
    /// Size first's trials: every scheme that applies, each held to the smallest found before it,
    /// and the smallest kept. <see cref="Trials"/> stops at the first that pays and asks zstd,
    /// FSST and ALP-RD for margins that buy a faster decode, which size first does not price.
    /// </summary>
    /// <param name="arena">The arena holding the node.</param>
    /// <param name="nodeIndex">The column chunk.</param>
    /// <param name="node">The same chunk, resolved.</param>
    /// <param name="target">The edition being written.</param>
    /// <param name="budget">The bytes a trial has to come in under.</param>
    /// <param name="gatesOff">Whether the size gate in front of zstd is lifted.</param>
    /// <param name="workspace">The writer's blob workspace, for the zstd trial's encoder.</param>
    private static ColumnPlan SmallestTrial(
        CanonicalArena arena, int nodeIndex, CanonicalNode node, VortexEdition target, long budget,
        bool gatesOff, ArrayBlobWriter.Workspace? workspace)
    {
        ColumnPlan smallest = ColumnPlan.Canonical with { PredictedBytes = budget };
        long bound = budget;
        bool floats = node.Kind == CanonicalKind.Primitive && node.PType.IsFloat();
        if (floats && Allows(target, "vortex.alp") && AlpPlan.TryBuild(arena, nodeIndex, bound) is { } alp)
        {
            smallest = ColumnPlan.ForAlp(alp) with { PredictedBytes = alp.EncodedSize };
            bound = alp.EncodedSize;
        }

        // ALP-RD keeps a split only under nine tenths of what it is handed, so it is handed ten
        // ninths of the bound and held to the bound itself after.
        if (floats && Allows(target, "vortex.alprd")
            && AlpRdPlan.Search(arena, nodeIndex) is { } cut && cut.EstimatedBytes(node.Length) < bound
            && AlpRdPlan.TryBuild(arena, nodeIndex, (bound * 10 / 9) + 1, in cut) is { } split)
        {
            if (split.BufferBytes < bound)
            {
                smallest.Release();
                smallest = ColumnPlan.ForAlpRd(split) with { PredictedBytes = split.BufferBytes };
                bound = split.BufferBytes;
            }
            else
            {
                split.Release();
            }
        }

        if (node.Kind is CanonicalKind.VarBinView or CanonicalKind.Primitive
            && Allows(target, "vortex.zstd")
            && (gatesOff || DataBytes(node) >= ZstdMinimumBytes)
            && ZstdPlan.TryBuild(arena, nodeIndex, bound, workspace, anyGain: true) is { } frame)
        {
            smallest.Release();
            smallest = ColumnPlan.ForZstd(frame) with { PredictedBytes = frame.CompressedLength };
            bound = frame.CompressedLength;
        }

        // pco, on numbers of sixteen bits and more: its bins entropy-code what a frame of reference
        // packs to a fixed width, and its deltas and divisors see what zstd's matches do not.
        if (PcoPlan.Stores(in node) && Allows(target, "vortex.pco")
            && PcoPlan.TryBuild(arena, nodeIndex, bound) is { } pco)
        {
            smallest.Release();
            smallest = ColumnPlan.ForPco(pco);
            bound = pco.Price;
        }

        if (node.Kind == CanonicalKind.VarBinView && Allows(target, "vortex.fsst")
            && FsstPlan.TryBuild(arena, nodeIndex, bound - 1) is { } fsst)
        {
            smallest.Release();
            smallest = ColumnPlan.ForFsst(fsst) with { PredictedBytes = fsst.EncodedSize };
        }

        return smallest;
    }

    /// <summary>
    /// Builds a dictionary and keeps it only when it is smaller, in bytes, than the column.
    /// </summary>
    /// <remarks>
    /// The verdict is in bytes, not in a count of distinct values per row: a count ratio stands in
    /// for the byte arithmetic without matching it, and refuses by a hair columns the arithmetic
    /// says a dictionary wins by a wide margin.
    ///
    /// The budget is the cheapest plan found so far rather than the plain column, so this both
    /// decides and abandons against the real competition.
    ///
    /// The abandonment guard bounds the work: a dictionary whose entries alone already cost more
    /// than that budget can never win, whatever the rest of the rows hold.
    /// </remarks>
    private static ColumnPlan Dictionary(
        CanonicalArena arena, CanonicalNode node, in RowComparer comparer, int length, long budget, bool packs, bool words = true)
    {
        int minimumEntry = node.Kind switch
        {
            CanonicalKind.Primitive => node.PType.ByteWidth(),
            CanonicalKind.Decimal => DecimalStorage.ByteWidth(node.Storage),
            CanonicalKind.VarBinView => 1,
            _ => 1,
        };

        // A chained hash in three flat arrays, not a `Dictionary<int, List<int>>`: that form costs
        // one `List<int>` per distinct hash plus its own rehashing, and all of it is thrown away
        // the moment the plan is abandoned. Here `buckets[h]` is the newest code with that hash and
        // `chain[c]` the one before it, which is the same collision list with no object per bucket.
        // All three are rented, so a column that abandons allocates nothing.
        //
        // `codes` is rented for the same reason: it is written before the abandonment test can
        // fire, so allocating it would hand every column that considers a dictionary and refuses
        // one a full row vector to throw away.
        //
        // The tables hold the entries the budget pays for and no more: the bound below gives up at
        // the first entry past them, its codes priced at nothing. A column the bit-packing takes
        // affords a few thousand of them where its chunk has tens of thousands of rows, and tables
        // sized by the rows were filled, then probed, over a hundred kilobytes and more.
        int entries = (int)Math.Min(length, Math.Max(1, (budget - DictionaryOverhead + minimumEntry - 1) / minimumEntry));
        int capacity = BucketCount(entries);
        Block<int> bucketBlock = Blocks.Rent<int>(capacity);
        Block<int> chainBlock = Blocks.Rent<int>(Math.Max(entries, 1));
        Block<int> firstRowBlock = Blocks.Rent<int>(Math.Max(entries, 1));
        Block<int> codeBlock = Blocks.Rent<int>(Math.Max(length, 1));
        bool kept = false;
        try
        {
            Span<int> buckets = bucketBlock;
            Span<int> chain = chainBlock;
            Span<int> firstRows = firstRowBlock;
            Span<int> codes = codeBlock;
            buckets.Fill(-1);
            int mask = capacity - 1;

            // A column of four- or eight-byte values, most of those the walk reads, is walked a word a row; one with no null
            // by a loop that never asks.
            ValidityMask validity = comparer.Mask;
            int distinct = !words || node.Kind != CanonicalKind.Primitive ? NotWalked : (node.PType.ByteWidth(), validity.AllValid) switch
            {
                (sizeof(ulong), true) => WalkWords<ulong, No>(
                    MemoryMarshal.Cast<byte, ulong>(node.Values.Span)[..length], in validity, entries, buckets, mask, chain, firstRows, codes, minimumEntry, budget, packs),
                (sizeof(ulong), false) => WalkWords<ulong, Yes>(
                    MemoryMarshal.Cast<byte, ulong>(node.Values.Span)[..length], in validity, entries, buckets, mask, chain, firstRows, codes, minimumEntry, budget, packs),
                (sizeof(uint), true) => WalkWords<uint, No>(
                    MemoryMarshal.Cast<byte, uint>(node.Values.Span)[..length], in validity, entries, buckets, mask, chain, firstRows, codes, minimumEntry, budget, packs),
                (sizeof(uint), false) => WalkWords<uint, Yes>(
                    MemoryMarshal.Cast<byte, uint>(node.Values.Span)[..length], in validity, entries, buckets, mask, chain, firstRows, codes, minimumEntry, budget, packs),
                (sizeof(ushort), true) when length >= ShortValues => WalkShorts<ushort, No>(
                    MemoryMarshal.Cast<byte, ushort>(node.Values.Span)[..length], in validity, firstRows, codes, minimumEntry, budget, packs),
                (sizeof(ushort), false) when length >= ShortValues => WalkShorts<ushort, Yes>(
                    MemoryMarshal.Cast<byte, ushort>(node.Values.Span)[..length], in validity, firstRows, codes, minimumEntry, budget, packs),
                (sizeof(byte), true) => WalkShorts<byte, No>(
                    node.Values.Span[..length], in validity, firstRows, codes, minimumEntry, budget, packs),
                (sizeof(byte), false) => WalkShorts<byte, Yes>(
                    node.Values.Span[..length], in validity, firstRows, codes, minimumEntry, budget, packs),
                _ => NotWalked,
            };
            if (distinct == Abandoned)
            {
                return ColumnPlan.Canonical;
            }

            // The codes' price only moves when the distinct values pass a power of two, where their width grows: it is
            // priced again there, not at each new value. The walk of a column of measurements meets a new value nearly
            // every row, and a call per value was a tenth of its cycles.
            long codeBytes = 0;
            int widthHolds = 0;

            // Each row's hash is taken before the row ahead of it is looked up: a chain walk whose
            // branch was guessed wrong throws away what came after it, never the hash waiting for it.
            int end = distinct == NotWalked ? length : 0;
            distinct = end > 0 ? 0 : Math.Max(distinct, 0);
            int next = end > 0 ? comparer.Hash(0) : 0;
            for (int row = 0; row < end; row++)
            {
                int bucket = next & mask;
                next = row + 1 < length ? comparer.Hash(row + 1) : 0;
                int code = -1;
                for (int candidate = buckets[bucket]; candidate >= 0; candidate = chain[candidate])
                {
                    if (comparer.Equal(firstRows[candidate], row))
                    {
                        code = candidate;
                        break;
                    }
                }

                if (code < 0)
                {
                    code = distinct++;
                    firstRows[code] = row;
                    chain[code] = buckets[bucket];
                    buckets[bucket] = code;

                    // Give up as soon as the dictionary provably cannot win, against the price the
                    // plan will actually be charged rather than a weaker stand-in for it. The codes'
                    // width grows with the distinct values, and a bound that ignores it walks every
                    // row of a column whose verdict was settled at the 257th distinct value.
                    //
                    // It is still a lower bound, so nothing that would have been kept is refused
                    // here and not a byte moves: `distinct` only grows, so the code width only
                    // grows; and `EntriesSize` is at least `distinct * minimumEntry` for every kind
                    // that reaches this line. The final test below is this same expression with the
                    // entries priced exactly.
                    if (distinct > widthHolds)
                    {
                        codeBytes = CodeBytes(length, distinct, packs);
                        widthHolds = CodeWidthHolds(distinct, packs);
                    }

                    if (codeBytes + ((long)distinct * minimumEntry) + DictionaryOverhead >= budget)
                    {
                        return ColumnPlan.Canonical;
                    }
                }

                codes[row] = code;
            }

            // Priced, not assumed: codes at the narrowest width that indexes the entries, plus the
            // entries themselves in whatever form they will actually be written.
            long encoded = CodeBytes(length, distinct, packs)
                + EntriesSize(arena, node, firstRows[..distinct]);
            if (encoded + DictionaryOverhead >= budget)
            {
                return ColumnPlan.Canonical;
            }

            // The rentals travel with the plan and are handed back by the writer: the first rows once it has gathered
            // the values from them, the codes once it has narrowed them into an arena buffer. A copy of the first rows
            // at their length made a tenth of what a consolidation of log records allocated.
            kept = true;
            return ColumnPlan.RentedDictionary(firstRowBlock, distinct, codeBlock, length)
                with { PredictedBytes = encoded };
        }
        finally
        {
            if (!kept)
            {
                Blocks.Return(codeBlock);
                Blocks.Return(firstRowBlock);
            }

            Blocks.Return(chainBlock);
            Blocks.Return(bucketBlock);
        }
    }

    /// <summary>
    /// <see cref="Dictionary"/> over a node, its codes priced bit-packed, walked a word a row or by the comparer: the two
    /// walks a test holds to the same plan.
    /// </summary>
    /// <param name="arena">The arena holding the node.</param>
    /// <param name="nodeIndex">The node to walk.</param>
    /// <param name="budget">The bytes the dictionary has to come in under.</param>
    /// <param name="words">Whether a column of four- or eight-byte values is walked a word a row.</param>
    /// <returns>The plan, or the canonical one when the dictionary does not pay.</returns>
    internal static ColumnPlan WalkDictionary(CanonicalArena arena, int nodeIndex, long budget, bool words)
    {
        CanonicalNode node = arena.GetNode(nodeIndex);
        return Dictionary(arena, node, new RowComparer(arena, nodeIndex), node.Length, budget, packs: true, words);
    }

    /// <summary>What <see cref="WalkWords"/> returns when the dictionary provably cannot win.</summary>
    private const int Abandoned = -1;

    /// <summary>What stands for <see cref="WalkWords"/>'s answer when the column is not one it walks.</summary>
    private const int NotWalked = -2;

    /// <summary>
    /// <see cref="Dictionary"/>'s walk over a column of four- or eight-byte values: the same codes, first rows and
    /// abandonment, each value read as one word, hashed with no call, and compared with the distinct values kept beside
    /// the chains rather than read again through their first rows.
    /// </summary>
    /// <remarks>
    /// The values are compared by their bits, as the comparer's walk compares them: -0.0 and +0.0 are two entries. Codes
    /// go out in order of first appearance whatever the hash, so the plan is the comparer's plan. A row cost that walk
    /// three calls (the comparer's hash, its equality, the read under it) and two dependent loads per candidate, and the
    /// walk reads thousands of rows of a column the bit-packing then takes: on the per-encoding corpus's table of fifty
    /// integer columns, the walks were 15 % of the write.
    ///
    /// The nulls share one code, given at the first of them, as the comparer holds them all equal; they never enter the
    /// chains. <typeparamref name="TNulls"/> says whether a row may be null, so a column with none walks a loop that never
    /// asks.
    /// </remarks>
    /// <returns>The distinct values, or <see cref="Abandoned"/>.</returns>
    private static int WalkWords<T, TNulls>(
        ReadOnlySpan<T> values, in ValidityMask validity, int entries, Span<int> buckets, int mask, Span<int> chain, Span<int> firstRows,
        Span<int> codes, int minimumEntry, long budget, bool packs)
        where T : unmanaged, IBinaryInteger<T>
        where TNulls : struct, IFlag
    {
        int length = values.Length;
        Block<T> keys = Blocks.Rent<T>(Math.Max(entries, 1));
        try
        {
            ulong seed = KeyHash.MixSeed;
            ref T value = ref MemoryMarshal.GetReference(values);
            ref int bucketAt = ref MemoryMarshal.GetReference(buckets);
            ref int chainAt = ref MemoryMarshal.GetReference(chain);
            ref T keyAt = ref keys.GetReference();
            int distinct = 0;
            long codeBytes = 0;
            int widthHolds = 0;
            int nullCode = -1;

            // The next row's hash is taken before this row's chain is walked, as the comparer's walk takes it.
            int next = length > 0 ? (int)KeyHash.SeededMix(ulong.CreateTruncating(value), seed) : 0;
            for (int row = 0; row < length; row++)
            {
                T word = Unsafe.Add(ref value, row);
                int bucket = next & mask;
                next = row + 1 < length ? (int)KeyHash.SeededMix(ulong.CreateTruncating(Unsafe.Add(ref value, row + 1)), seed) : 0;
                if (TNulls.Value && !validity.IsValid(row))
                {
                    if (nullCode < 0)
                    {
                        nullCode = distinct++;
                        firstRows[nullCode] = row;

                        // The bound below, at the one code the nulls take.
                        if (distinct > widthHolds)
                        {
                            codeBytes = CodeBytes(length, distinct, packs);
                            widthHolds = CodeWidthHolds(distinct, packs);
                        }

                        if (codeBytes + ((long)distinct * minimumEntry) + DictionaryOverhead >= budget)
                        {
                            return Abandoned;
                        }
                    }

                    codes[row] = nullCode;
                    continue;
                }

                int code = Unsafe.Add(ref bucketAt, bucket);
                while (code >= 0 && Unsafe.Add(ref keyAt, code) != word)
                {
                    code = Unsafe.Add(ref chainAt, code);
                }

                if (code < 0)
                {
                    code = distinct++;
                    Unsafe.Add(ref keyAt, code) = word;
                    firstRows[code] = row;
                    Unsafe.Add(ref chainAt, code) = Unsafe.Add(ref bucketAt, bucket);
                    Unsafe.Add(ref bucketAt, bucket) = code;

                    // The comparer's walk's bound, on the same numbers.
                    if (distinct > widthHolds)
                    {
                        codeBytes = CodeBytes(length, distinct, packs);
                        widthHolds = CodeWidthHolds(distinct, packs);
                    }

                    if (codeBytes + ((long)distinct * minimumEntry) + DictionaryOverhead >= budget)
                    {
                        return Abandoned;
                    }
                }

                codes[row] = code;
            }

            return distinct;
        }
        finally
        {
            Blocks.Return(keys);
        }
    }

    /// <summary>The rows from which a column of two bytes a value is walked over a table of every value: fewer cost less than emptying it.</summary>
    private const int ShortValues = 1 << 14;

    /// <summary>
    /// <see cref="WalkWords"/> over values of one or two bytes, whose code each value finds at its own place in a table of
    /// every value rather than by a hash and a chain: the codes of a text column's tokens, a million a chunk, are such a
    /// column. The plan is that walk's plan.
    /// </summary>
    /// <returns>The distinct values, or <see cref="Abandoned"/>.</returns>
    private static int WalkShorts<T, TNulls>(
        ReadOnlySpan<T> values, in ValidityMask validity, Span<int> firstRows, Span<int> codes, int minimumEntry, long budget, bool packs)
        where T : unmanaged, IBinaryInteger<T>
        where TNulls : struct, IFlag
    {
        int length = values.Length;
        codes = codes[..length];
        Block<int> places = Blocks.Rent<int>(1 << (8 * Unsafe.SizeOf<T>()));
        try
        {
            // The code of each value met, less one: zero is a value not met yet.
            places.AsSpan().Clear();
            ref int placeAt = ref places.GetReference();
            int distinct = 0;
            long codeBytes = 0;
            int widthHolds = 0;
            int nullCode = 0;
            for (int row = 0; row < values.Length; row++)
            {
                ref int place = ref TNulls.Value && !validity.IsValid(row)
                    ? ref nullCode
                    : ref Unsafe.Add(ref placeAt, int.CreateTruncating(values[row]));
                int code = place - 1;
                if (code < 0)
                {
                    code = distinct++;
                    place = distinct;
                    firstRows[code] = row;

                    // The words' walk's bound, on the same numbers.
                    if (distinct > widthHolds)
                    {
                        codeBytes = CodeBytes(length, distinct, packs);
                        widthHolds = CodeWidthHolds(distinct, packs);
                    }

                    if (codeBytes + ((long)distinct * minimumEntry) + DictionaryOverhead >= budget)
                    {
                        return Abandoned;
                    }
                }

                codes[row] = code;
            }

            return distinct;
        }
        finally
        {
            Blocks.Return(places);
        }
    }

    /// <summary>Buckets for <paramref name="length"/> rows: a power of two, load factor under a half.</summary>
    private static int BucketCount(int length)
    {
        int capacity = 16;
        while (capacity < length && capacity < (1 << 30))
        {
            capacity <<= 1;
        }

        return capacity;
    }

    /// <summary>What the gathered dictionary entries will occupy once written.</summary>
    private static long EntriesSize(CanonicalArena arena, CanonicalNode node, ReadOnlySpan<int> rows)
    {
        switch (node.Kind)
        {
            case CanonicalKind.Bool:
                return (rows.Length + 7) / 8;

            case CanonicalKind.Primitive:
                return (long)rows.Length * node.PType.ByteWidth();

            case CanonicalKind.Decimal:
                return (long)rows.Length * DecimalStorage.ByteWidth(node.Storage);

            default:
            {
                // The entries are written as varbin or varbinview, whichever is smaller, exactly
                // as any other binary column would be.
                ValidityMask mask = ValidityMask.From(arena, node.Validity);
                ReadOnlySpan<byte> views = node.Views.Span;
                long heap = 0;
                for (int i = 0; i < rows.Length; i++)
                {
                    if (mask.IsValid(rows[i]))
                    {
                        heap += System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                            views.Slice(rows[i] * 16, 4));
                    }
                }

                long varbin = (((long)rows.Length + 1) * FsstPlan.IndexPType(heap).ByteWidth()) + heap;
                return Math.Min(((long)rows.Length * 16) + heap, varbin);
            }
        }
    }

    /// <summary>
    /// How many bytes of data the column occupies, for the small-column guard.
    /// </summary>
    /// <remarks>
    /// Only the four comparable forms need an answer, and each of them owns its bytes directly -
    /// no recursion, and no counting of a validity child, whose size is a rounding error next to
    /// the values it qualifies.
    /// </remarks>
    private static long DataBytes(CanonicalNode node)
    {
        switch (node.Kind)
        {
            case CanonicalKind.Bool:
                return node.Bits.Length;

            case CanonicalKind.Primitive:
            case CanonicalKind.Decimal:
                return node.Values.Length;

            default:
            {
                // Views that share their repeats' bytes are sized as the copy of each row's bytes they stand for, as they were
                // before they shared them: the same plan, the same bytes.
                long total = node.Views.Length;
                if (node.Kind == CanonicalKind.VarBinView && node.Arena.StandsFor(node.Index) is long shared and >= 0)
                {
                    return total + shared;
                }

                for (int i = 0; i < node.DataBufferCount; i++)
                {
                    total += node.GetDataBuffer(i).Length;
                }

                return total;
            }
        }
    }

    /// <summary>
    /// The smaller of the two plain serializations of a binary column: <c>vortex.varbinview</c>
    /// (16 bytes of view per row plus its data buffers) and <c>vortex.varbin</c> (one offset per
    /// row plus a contiguous heap).
    /// </summary>
    /// <remarks>
    /// <c>heapBytes</c> is the valid values' bytes when the ingest pass already added them up
    /// (<see cref="BlockStats.TotalBytes"/>), or <c>-1</c> to walk the views here. The walk is one
    /// pass over every row of every string column of the file, run once per chunk to answer a
    /// question the pass that already read those views could answer for free.
    /// </remarks>
    private static long PlainBinarySize(CanonicalArena arena, CanonicalNode node, long heapBytes)
    {
        long viewForm = DataBytes(node);
        long heap = heapBytes;

        if (heap < 0)
        {
            heap = ValidLengths(ValidityMask.From(arena, node.Validity), MemoryMarshal.Cast<byte, Int128>(node.Views.Span)[..node.Length]);
        }

        long varbinForm = (((long)node.Length + 1) * FsstPlan.IndexPType(heap).ByteWidth()) + heap;
        return Math.Min(viewForm, varbinForm);
    }

    /// <summary>
    /// The lengths <paramref name="views"/> hold at the rows <paramref name="mask"/> says are valid, added up: every view's when
    /// all are valid, none when none is, and through a bitmap a word of rows at a time, a word all valid added whole.
    /// </summary>
    /// <remarks>
    /// The leaves of a shredded variant are weighed here, their bytes not counted by the pass that measures a column, and
    /// read a row at a time, each row's validity and a slice of its view, the walk took 2.6 % of a consolidation of metric
    /// records' processor (2026-11-18).
    /// </remarks>
    internal static long ValidLengths(ValidityMask mask, ReadOnlySpan<Int128> views)
    {
        if (mask.AllInvalid)
        {
            return 0;
        }

        long total = 0;
        if (mask.AllValid)
        {
            foreach (Int128 view in views)
            {
                total += (uint)(ulong)view;
            }

            return total;
        }

        ReadOnlySpan<byte> bits = mask.Bits;
        int shift = mask.BitOffset & 7;
        int firstByte = mask.BitOffset >> 3;
        for (int row = 0; row < views.Length; row += 64)
        {
            int take = Math.Min(64, views.Length - row);
            ulong word = BitWords.Load(bits, firstByte + (row >> 3), shift) & BitWords.Mask(take);
            if (word == ulong.MaxValue)
            {
                foreach (Int128 view in views.Slice(row, 64))
                {
                    total += (uint)(ulong)view;
                }

                continue;
            }

            while (word != 0)
            {
                total += (uint)(ulong)views[row + BitOperations.TrailingZeroCount(word)];
                word &= word - 1;
            }
        }

        return total;
    }

    /// <summary>
    /// The frame of reference the ingest pass already found: the column's minimum, as the raw bits
    /// <see cref="BitPackPlan"/> subtracts.
    /// </summary>
    /// <remarks>
    /// Two's complement for a signed column, the value itself for an unsigned one — which is exactly
    /// what <c>BitPackPlan.Minimum</c> computes from its own pass over every row.
    /// <see langword="null"/> when no row is valid, which is that pass's "nothing to measure a width
    /// against".
    /// </remarks>
    private static ulong? Reference(CanonicalNode node, in BlockStats stats) =>
        !stats.HasBounds
            ? null
            : node.PType.IsSignedInteger()
                ? unchecked((ulong)stats.Min.SignedValue)
                : stats.Min.UnsignedValue;

    /// <summary>Whether the target edition carries the array id a scheme would emit.</summary>
    internal static bool Allows(VortexEdition target, string id) =>
        EditionRegistry.Contains(target, ComponentKind.Array, id);

    /// <summary>
    /// The chooser by pricing: degenerate cases from the statistics, then every exact-cost
    /// candidate priced by formula and the cheapest kept, then the trials under that cost. Built
    /// beside <see cref="ChooseToday"/> and compared with it plan against plan.
    /// </summary>
    /// <remarks>
    /// <para>
    /// What differs from <see cref="ChooseToday"/> is the shape, not the arithmetic. That one
    /// returns the first candidate that wins, in a fixed order; this one prices them all and
    /// compares. On every candidate but one the two coincide: bit-packing's cost is the same
    /// <see cref="BitPackPlan"/>, the dictionary's is the same table or walk against the same
    /// budget, and the trials are the same <see cref="Trials"/>. The one that does not is run-end,
    /// which under the rule in force wins outright once inside its ratio and here can instead be
    /// priced at its ends, its values and its framing — but only when
    /// <paramref name="runEndCompetes"/> says so. Under
    /// <see langword="false"/> it keeps the rule in force and the two choosers must agree on every
    /// chunk; under <see langword="true"/> every disagreement is a chunk the other rule would
    /// encode differently, reported with both costs.
    /// </para>
    /// <para>
    /// Run-end is materialized only if it wins: the count from the ingest pass prices the candidate
    /// and the gather runs once, on the winner, instead of gathering the runs of every column
    /// inside the ratio before anything else has been priced. The values child is priced as the
    /// runs' share of the plain column, which is exact for a fixed-width kind and an estimate for
    /// strings, whose run-end values are a gather nobody has made at that point.
    /// </para>
    /// </remarks>
    /// <param name="arena">The arena holding the node.</param>
    /// <param name="nodeIndex">The column chunk.</param>
    /// <param name="target">The edition being written.</param>
    /// <param name="stats">The ingest statistics over exactly these rows, or absent.</param>
    /// <param name="cascade">What the parent knows about this child.</param>
    /// <param name="chunk">The cursor the statistics came from.</param>
    /// <param name="runEndCompetes">Whether run-end is priced against the others or wins outright.</param>
    /// <param name="workspace">The writer's blob workspace, for the zstd trial's encoder; null for one of its own.</param>
    /// <param name="sizeFirst">
    /// Whether the column goes to its smallest encoding whatever it costs to decode: no remembered
    /// plan stands in for the pricing, a caller's hint aside, and the trials are offered the column
    /// under the best exact plan's bytes instead of only when no exact plan took it.
    /// </param>
    private static ColumnPlan ChooseByFormula(
        CanonicalArena arena, int nodeIndex, VortexEdition target, in BlockStats stats,
        Cascade cascade, ChunkStats chunk, bool runEndCompetes, ArrayBlobWriter.Workspace? workspace,
        bool sizeFirst = false)
    {
        CanonicalNode node = arena.GetNode(nodeIndex);
        int length = node.Length;
        bool measured = stats.IsPresent && stats.Rows == length;

        // 0. One value, or nulls only, of any kind and length: before the small-column guard, since
        // the one node it writes is no second array; before the progression an integer constant
        // also is, because a progression decodes to its rows where a constant stays one value
        // through a scan; and before a hint, because nothing is left for a hint to decide.
        ColumnPlan constant = ConstantOf(arena, in node, target, in stats, measured);
        if (constant.Scheme != ColumnScheme.None)
        {
            return constant;
        }

        if (!IsComparable(node.Kind) || (length < MinimumRows && DataBytes(node) < MinimumBytes))
        {
            return ColumnPlan.Canonical;
        }

        long plain = node.Kind == CanonicalKind.VarBinView
            ? PlainBinarySize(arena, node, measured ? stats.TotalBytes : -1)
            : DataBytes(node);

        // 1. Degenerate cases first, and before memory: a progression costs nothing per row and
        // nothing can beat it, and the statistics answer it without a walk, so plan memory has
        // nothing to save by standing in front of it. Letting it stand there writes a remembered
        // bit-packing over every progression that follows the one chunk with a jump in it: a buffer
        // per chunk where the metadata alone would have been exact.
        ColumnPlan progression = SequenceOf(node, target, in stats, cascade, measured);
        if (progression.Scheme != ColumnScheme.None)
        {
            return progression;
        }

        // A caller's hint, before the run count and under every profile: runs cost nothing to
        // price but not nothing to decode, a column one percent true reads twelve times faster as
        // a bitmap than as runs, and the caller who pins a scheme is the one who knows which. It
        // is re-priced on this chunk and written when it applies, as a remembered plan is.
        if (measured && chunk.Memory is { Pinned: true } pin)
        {
            ColumnPlan pinned = Reprice(pin.Scheme, arena, nodeIndex, node, target, in stats, cascade, chunk, plain, workspace, pinned: true);
            if (pinned.Scheme == pin.Scheme)
            {
                return pinned with { FromMemory = true };
            }
        }

        // Nulls on nine rows in ten or more, from the pass's counts: the valid rows alone, at their
        // positions, when that costs less than the runs the nulls make -- before the run-end rule,
        // which would otherwise take every such chunk as runs, and before a decimal's parts, which
        // would take its nulls into the integers.
        ColumnPlan sparse = SparseOf(in node, target, in stats, measured);
        if (sparse.Scheme != ColumnScheme.None)
        {
            return sparse;
        }

        // A decimal whose values fit 64 bits is those integers, and the integers' own schemes --
        // a progression, runs, a frame of reference, a dictionary -- then price them, which is
        // what the reference writer does with every such decimal: a decimal of its own has no
        // scheme but runs and a dictionary, and a plain decimal(28, 10) spends 16 bytes a value.
        ColumnPlan decimalParts = DecimalPartsOf(arena, node, target);
        if (decimalParts.Scheme != ColumnScheme.None)
        {
            return decimalParts;
        }

        RowComparer comparer = cascade.RunsAreDead && cascade.DictionaryIsDead
            ? default
            : new RowComparer(arena, nodeIndex);

        // 2. Run-end from the pass, under the rule in force -- inside its ratio it wins before
        // anything else is priced -- and before memory for the same reason as the progression: a
        // count the pass took makes the verdict arithmetic, and a constant chunk reached through a
        // remembered bit-packing goes out as a zero-width packing with its framing where one run
        // costs a flat 32. A count the pass did not take is walked further down, after memory has
        // had its say.
        bool runEndAllowed =
            Allows(target, "vortex.runend") && !cascade.RunsAreDead && length / RunEndRatio >= 1;
        bool runsCounted = runEndAllowed && measured && stats.HasRunBoundaries;
        ColumnPlan walkedRuns = ColumnPlan.Canonical;
        long runEndCost = long.MaxValue;
        long runs = 0;
        if (runsCounted)
        {
            runs = stats.RunCount;
            runEndCost = RunEndCostOf(runs, length, plain);
            if (!runEndCompetes && runEndCost != long.MaxValue)
            {
                return MaterializeRuns(in node, in comparer, length, runs, in walkedRuns, runEndCost);
            }
        }

        // 3. Plan memory: a column whose last plan produced the bytes it was priced at, within a
        // small tolerance, is offered that plan again -- re-priced on this chunk's own statistics,
        // which is arithmetic -- and nothing else is priced. Only a plan that still wins on its own
        // terms is reused; one that has stopped winning sends the column back to full pricing, as
        // does a column without a memory. A child a scheme invented has no cursor and so no memory,
        // and a chunk the pass did not measure is not trusted with one. What memory skips is
        // exactly what costs: the walks below and the trials at the end, never a candidate the
        // statistics have already answered above.
        if (!sizeFirst && measured && chunk.Memory is { WithinTolerance: true, Pinned: false } memory)
        {
            ColumnPlan remembered = Reprice(
                memory.Scheme, arena, nodeIndex, node, target, in stats, cascade, chunk, plain, workspace);
            if (remembered.Scheme == memory.Scheme)
            {
                // A dictionary remembered still answers to the granules a reader reads a part of a chunk by.
                remembered = remembered with { FromMemory = true };
                return Sliceable(in remembered, arena, nodeIndex, in node, target, workspace?.GranuleRows ?? 0, plain);
            }
        }

        // 4. The candidates whose cost is exact, each priced, the cheapest kept as `best`.
        long best = plain;
        ColumnScheme bestScheme = ColumnScheme.None;

        // Run-end, when the pass did not count it: walked here, because nothing else can price it;
        // the gather still waits for the verdict.
        if (runEndAllowed && !runsCounted)
        {
            walkedRuns = TryRuns(in node, in comparer, length);
            runs = walkedRuns.Scheme == ColumnScheme.None ? long.MaxValue : walkedRuns.RunCount;
            runEndCost = RunEndCostOf(runs, length, plain);
            if (!runEndCompetes && runEndCost != long.MaxValue)
            {
                // The rule in force: inside the ratio, run-end wins before anything else is priced.
                return MaterializeRuns(in node, in comparer, length, runs, in walkedRuns, runEndCost);
            }
        }

        // Bit-packing: exact, patches included. The frame of reference's histogram comes from the
        // ingest pass when the reference is zero, and from `BitPackPlan`'s own walk otherwise.
        bool integers = node.Kind == CanonicalKind.Primitive && node.PType.IsInteger();
        BitPackPlan? packed = null;
        if (Allows(target, "fastlanes.bitpacked") && !(measured && integers && !stats.HasBounds))
        {
            Span<int> ingested = stackalloc int[BitPackWidths.Length];
            bool haveWidths = measured && integers && !stats.WidthsBroken && chunk.Widths(ingested);
            if (haveWidths)
            {
                chunk.NoteWidthsServed();
            }

            packed = BitPackPlan.TryBuild(
                arena, node, zigzag: Allows(target, "vortex.zigzag"),
                reference: cascade.Reference
                    ?? (measured && integers ? Reference(node, in stats) : null),
                ingested: haveWidths ? ingested : default);
        }

        if (packed is { Transform: BitPackTransform.Frame } && !Allows(target, "fastlanes.for"))
        {
            packed = null;
        }

        if (packed is { } bitPacking && bitPacking.Cost < best)
        {
            best = bitPacking.Cost;
            bestScheme = ColumnScheme.BitPacked;
        }

        if (runEndCompetes && runEndCost < best)
        {
            best = runEndCost;
            bestScheme = ColumnScheme.RunEnd;
        }

        // A timestamp's instants split into days, seconds and subseconds, when the parts bit-pack a
        // tenth under the best so far: instants coarser than their unit, whose multiples of a
        // second a frame of reference cannot see. Before the dictionary, which then has to beat it.
        DateTimePartsPlan? temporal = TemporalParts(arena, in node, target, cascade, best);
        if (temporal is not null)
        {
            best = temporal.EncodedSize;
            bestScheme = ColumnScheme.DateTimeParts;
        }

        // The dictionary, against the best so far: it returns a plan only when it beats it. A float's against its ALP too,
        // as an integer's against its bit-packing.
        AlpPlan? alp = AlpAhead(arena, nodeIndex, in node, target, cascade, in chunk, length, plain, sizeFirst, out bool alpPriced);
        if (Allows(target, "vortex.dict") && !cascade.DictionaryIsDead)
        {
            long against = alp is { } ahead ? Math.Min(best, ahead.EncodedSize + DictionaryOverhead) : best;
            ColumnPlan dictionary = chunk.TableServes(length)
                ? TabledDictionary(node, in chunk, length, against, Allows(target, "fastlanes.bitpacked"))
                : Dictionary(arena, node, comparer, length, against, Allows(target, "fastlanes.bitpacked"));
            if (dictionary.Scheme != ColumnScheme.None)
            {
                // The runs walked when run-end competes, which the dictionary beat, go back to the pool.
                walkedRuns.ReleaseCodes();
                temporal?.Release();
                alp?.Release();
                // Under size first, the dictionary at what it will cost: its codes go through their own cascade when written,
                // which a zstd frame of them takes where it wins, so that is their price, and the trials have to beat it.
                if (sizeFirst && dictionary.PredictedBytes > 0)
                {
                    dictionary = dictionary with { PredictedBytes = SizeFirstPrice(arena, in dictionary, target, workspace) };
                }

                if (sizeFirst && dictionary.PredictedBytes > 0
                    && SmallestTrial(arena, nodeIndex, node, target, dictionary.PredictedBytes, cascade.IsValuesChild, workspace) is { Scheme: not ColumnScheme.None } smaller)
                {
                    dictionary.ReleaseCodes();
                    return smaller with { DisplacedExact = true };
                }

                return Sliceable(in dictionary, arena, nodeIndex, in node, target, workspace?.GranuleRows ?? 0, plain);
            }
        }

        // An exactly priced winner stands, and the trials are not offered the column. Running the
        // trials under the best cost in hand instead would let a zstd frame take a column a
        // bit-packing already holds -- smaller on disk, slower to decode, and different bytes -- so
        // a trial is offered only the columns no exactly priced scheme took, under the plain
        // column's bytes as its ceiling. Size first is the one profile that wants exactly that.
        //
        // The trial is held to what the winner writes, its buffers, and not to its price, which
        // adds the framing of its node: a trial's size is its buffers too, and held to the price it
        // would take a column by less than that framing while writing more than the winner would.
        if (sizeFirst && bestScheme != ColumnScheme.None
            && SmallestTrial(arena, nodeIndex, node, target, ExactBytes(bestScheme, best, packed), cascade.IsValuesChild, workspace) is { Scheme: not ColumnScheme.None } trial)
        {
            walkedRuns.ReleaseCodes();
            temporal?.Release();
            return trial with { DisplacedExact = true };
        }

        if (bestScheme != ColumnScheme.RunEnd)
        {
            walkedRuns.ReleaseCodes();
        }

        if (bestScheme != ColumnScheme.None)
        {
            alp?.Release();
        }

        switch (bestScheme)
        {
            case ColumnScheme.RunEnd:
                return MaterializeRuns(in node, in comparer, length, runs, in walkedRuns, runEndCost);

            case ColumnScheme.DateTimeParts:
                return ColumnPlan.ForDateTimeParts(temporal!);

            case ColumnScheme.BitPacked:
                BitPackPlan chosen = packed.GetValueOrDefault();
                return ColumnPlan.ForBitPacking(chosen) with { PredictedBytes = chosen.BufferBytes };

            default:
                return sizeFirst
                    ? SmallestTrial(arena, nodeIndex, node, target, plain, cascade.IsValuesChild, workspace)
                    : Trials(arena, nodeIndex, node, target, plain, cascade.IsValuesChild, cascade.Owner, workspace, alpPriced, alp);
        }
    }

    /// <summary>
    /// The constant plan for a chunk whose every row is null, of any dtype a reader can fill with
    /// nulls -- a struct's and a list's included, whose validity is otherwise a bitmap of zeros a
    /// row -- or whose every row holds one value a scalar spells; canonical for any other chunk.
    /// </summary>
    /// <remarks>
    /// The ingest pass has counted the nulls and the runs, so a chunk it measured is decided by two
    /// comparisons; one it did not, a child a scheme invented, is asked of its validity alone,
    /// which is a population count. Never priced, as a progression is not: the plan costs a few
    /// bytes whatever the column holds.
    /// </remarks>
    private static ColumnPlan ConstantOf(
        CanonicalArena arena, in CanonicalNode node, VortexEdition target, in BlockStats stats, bool measured)
    {
        int length = node.Length;
        if (length == 0 || node.Kind == CanonicalKind.Null || !Allows(target, "vortex.constant"))
        {
            return ColumnPlan.Canonical;
        }

        if ((measured ? stats.NullCount == length : ValidRows(arena, in node) == 0) && CanonicalFill.CanBuild(node.DType))
        {
            return ColumnPlan.ForConstant(-1);
        }

        return measured && IsComparable(node.Kind) && stats.NullCount == 0 && stats.HasRunBoundaries && stats.RunCount == 1
            ? ColumnPlan.ForConstant(0)
            : ColumnPlan.Canonical;
    }

    /// <summary>
    /// Whether <paramref name="node"/>, a chunk the ingest pass did not measure, takes the constant plan of nulls
    /// (<see cref="ConstantOf"/>): nulls only, of a dtype a reader fills with nulls. Its validity and its dtype answer it,
    /// so a node that holds no child yet is answered as the node that holds them.
    /// </summary>
    internal static bool TakesNulls(CanonicalArena arena, in CanonicalNode node, VortexEdition target) =>
        ConstantOf(arena, in node, target, default, measured: false).Scheme == ColumnScheme.Constant;

    /// <summary>The rows a node's validity says are valid.</summary>
    private static int ValidRows(CanonicalArena arena, in CanonicalNode node)
    {
        ValidityMask mask = ValidityMask.From(arena, node.Validity);
        return mask.AllValid ? node.Length
            : mask.AllInvalid ? 0
            : BitmapKernels.CountSet(mask.Bits, mask.BitOffset, node.Length);
    }

    /// <summary>
    /// The sparse plan for a chunk nulls dominate -- nine rows in ten or more, from the pass's null
    /// count -- when its valid rows at their positions cost less than the runs its nulls make; a
    /// pin takes any chunk with a null in it. Canonical for any other chunk.
    /// </summary>
    /// <remarks>
    /// Every other scheme pays for a null row: a bit of validity, and its slot at the packed width
    /// besides. A sparse chunk pays for its valid rows only, a position each and a value, priced
    /// as a frame of reference packs them: the positions over the chunk's rows, the values over
    /// the bounds the pass took, or plain where it took none. Run-end is the one scheme that also
    /// skips null rows, a run at a time, and is what it has to beat. Nine nulls in ten is a price:
    /// sparse takes fewer bytes from half the rows null but decodes slower until nearly all are, and
    /// at nine in ten each byte it saves costs about a third of a nanosecond of decode, for integers,
    /// doubles and text alike (<c>vortex-queries --micro sparsecost</c>).
    /// </remarks>
    private static ColumnPlan SparseOf(
        in CanonicalNode node, VortexEdition target, in BlockStats stats, bool measured,
        bool pinned = false)
    {
        int length = node.Length;
        long valid = length - stats.NullCount;
        if (!measured || !IsComparable(node.Kind) || !Allows(target, "vortex.sparse") || valid <= 0 || valid == length
            || (!pinned && stats.NullCount * 10 < (long)length * 9))
        {
            return ColumnPlan.Canonical;
        }

        long cost = SparseCostOf(in node, in stats, valid, length);
        if (pinned)
        {
            return ColumnPlan.ForSparse(cost);
        }

        long runs = Allows(target, "vortex.runend") && stats.HasRunBoundaries
            ? RunEndCostOf(stats.RunCount, length, DataBytes(node))
            : long.MaxValue;
        return cost < runs ? ColumnPlan.ForSparse(cost) : ColumnPlan.Canonical;
    }

    /// <summary>
    /// A sparse chunk's bytes: its positions and its values, each bit-packed in blocks of 1 024 or
    /// plain, whichever is smaller -- a few hundred valid rows do not fill the one block they would
    /// pad -- and its framing.
    /// </summary>
    private static long SparseCostOf(in CanonicalNode node, in BlockStats stats, long valid, int length)
    {
        long blocks = (valid + 1023) / 1024;
        long positions = Math.Min(
            blocks * 128 * (64 - BitOperations.LeadingZeroCount((ulong)Math.Max(length - 1, 1))),
            valid * FsstPlan.IndexPType(length - 1).ByteWidth());
        long values = node.Kind switch
        {
            CanonicalKind.Bool => (valid + 7) / 8,
            CanonicalKind.Primitive when node.PType.IsInteger() && stats.HasBounds => Math.Min(
                blocks * 128 * (64 - BitOperations.LeadingZeroCount(node.PType.IsSignedInteger()
                    ? unchecked((ulong)(stats.Max.SignedValue - stats.Min.SignedValue))
                    : stats.Max.UnsignedValue - stats.Min.UnsignedValue)),
                valid * node.PType.ByteWidth()),
            CanonicalKind.Primitive => valid * node.PType.ByteWidth(),
            CanonicalKind.Decimal => valid * DecimalStorage.ByteWidth(node.Storage),
            _ => stats.TotalBytes + (valid * sizeof(int)),
        };
        return positions + values + 96;
    }

    /// <summary>
    /// The instants of a timestamp's storage split into days, seconds and subseconds, when the parts
    /// bit-pack a tenth under <paramref name="ceiling"/>; null for any other column.
    /// </summary>
    private static DateTimePartsPlan? TemporalParts(
        CanonicalArena arena, in CanonicalNode node, VortexEdition target, Cascade cascade, long ceiling) =>
        cascade.UnitsPerSecond > 0 && Allows(target, "vortex.datetimeparts")
            ? DateTimePartsPlan.TryBuild(arena, in node, cascade.UnitsPerSecond, ceiling)
            : null;

    /// <summary>
    /// The byte-parts plan for a decimal chunk whose unscaled values fit 64 bits, at the narrowest
    /// signed width that holds every valid one; canonical for any other chunk.
    /// </summary>
    /// <remarks>
    /// Never priced: the integers' own chooser decides what they cost, once they exist, so there is
    /// no number to hold a memory to, and the walk that settles the width is what each chunk pays.
    /// </remarks>
    private static ColumnPlan DecimalPartsOf(CanonicalArena arena, CanonicalNode node, VortexEdition target)
    {
        if (node.Kind != CanonicalKind.Decimal || !Allows(target, "vortex.decimal_byte_parts"))
        {
            return ColumnPlan.Canonical;
        }

        return DecimalParts.Width(arena, in node) is PType parts ? ColumnPlan.ForDecimalParts(parts) : ColumnPlan.Canonical;
    }

    /// <summary>
    /// Run-end's bytes for <paramref name="runs"/> runs over <paramref name="length"/> rows, or
    /// <see cref="long.MaxValue"/> outside its ratio: a flat 32 for a constant, and the ends plus
    /// the values plus a framing allowance otherwise, the values priced as the runs' share of the
    /// plain column.
    /// </summary>
    /// <param name="runs">The run count, from the pass or from a walk.</param>
    /// <param name="length">The chunk's rows.</param>
    /// <param name="plain">The plain column's bytes.</param>
    private static long RunEndCostOf(long runs, int length, long plain)
    {
        if (runs == 1)
        {
            return 32;
        }

        if (runs > length / RunEndRatio)
        {
            return long.MaxValue;
        }

        long ends = runs * FsstPlan.IndexPType(length).ByteWidth();
        return ends + (plain * runs / length) + 256;
    }

    /// <summary>The progression plan when the column is one, priced; canonical otherwise.</summary>
    private static ColumnPlan SequenceOf(
        CanonicalNode node, VortexEdition target, in BlockStats stats,
        Cascade cascade, bool measured)
    {
        if (!Allows(target, "vortex.sequence") || cascade.SequenceIsDead)
        {
            return ColumnPlan.Canonical;
        }

        bool knownSteps = measured && stats.DeltaKnown;
        if (knownSteps && stats.DeltaBroken)
        {
            return ColumnPlan.Canonical;
        }

        // A progression writes no buffer -- the base and the step go in the metadata -- so the
        // prediction plan memory checks is zero, and holds exactly when the encoder wrote none.
        return SequencePlan.TryBuild(node, stepsAreConstant: knownSteps) is { } sequence
            ? ColumnPlan.ForSequence(sequence) with { PredictedBytes = 0 }
            : ColumnPlan.Canonical;
    }

    /// <summary>
    /// Prices one remembered scheme on this chunk, and nothing else: the plan when it still wins on
    /// its own terms, canonical (with the plain bytes) when it has stopped winning or never applied.
    /// </summary>
    /// <remarks>
    /// The verdict is "still wins" against the plain column alone, not against the field, because
    /// the field is exactly what memory exists to not price. A remembered scheme that has stopped
    /// winning returns a plan of another scheme, which the caller reads as "back to full pricing";
    /// a remembered canonical is the cheapest case of all, and the one the distinct table is turned
    /// off for.
    /// <para>
    /// A caller's pin (<c>pinned</c>) is honoured wherever the scheme applies, so a dictionary no
    /// table served is walked for, where a memory gives up rather than pay the walk it exists to skip.
    /// </para>
    /// </remarks>
    private static ColumnPlan Reprice(
        ColumnScheme scheme, CanonicalArena arena, int nodeIndex, CanonicalNode node,
        VortexEdition target, in BlockStats stats, Cascade cascade, ChunkStats chunk, long plain,
        ArrayBlobWriter.Workspace? workspace, bool pinned = false)
    {
        int length = node.Length;
        switch (scheme)
        {
            case ColumnScheme.None:
                return ColumnPlan.Canonical with { PredictedBytes = plain };

            case ColumnScheme.Sequence:
                return SequenceOf(node, target, in stats, cascade, measured: true);

            case ColumnScheme.DecimalByteParts:
                return DecimalPartsOf(arena, node, target);

            case ColumnScheme.Constant:
                return ConstantOf(arena, in node, target, in stats, measured: stats.IsPresent && stats.Rows == length);

            case ColumnScheme.OnPair:
            {
                // Held to the plain column, as every remembered plan is; a pin to nothing at all.
                OnPairPlan? onpair = node.Kind == CanonicalKind.VarBinView && node.DType.Kind == DTypeKind.Utf8
                    && Allows(target, "vortex.onpair")
                    ? OnPairPlan.TryBuild(arena, nodeIndex, pinned ? long.MaxValue : plain)
                    : null;
                return onpair is null ? ColumnPlan.Canonical : ColumnPlan.ForOnPair(onpair);
            }

            case ColumnScheme.Sparse:
                return SparseOf(in node, target, in stats, measured: stats.IsPresent && stats.Rows == length, pinned);

            case ColumnScheme.Pco:
            {
                // Held to the plain column, as every remembered plan is; a pin to nothing at all.
                PcoPlan? pco = PcoPlan.Stores(in node) && Allows(target, "vortex.pco")
                    ? PcoPlan.TryBuild(arena, nodeIndex, pinned ? long.MaxValue : plain)
                    : null;
                return pco is null ? ColumnPlan.Canonical : ColumnPlan.ForPco(pco);
            }

            case ColumnScheme.DateTimeParts:
            {
                // Held to the plain column, as every remembered plan is; a pin to nothing at all.
                DateTimePartsPlan? parts = TemporalParts(arena, in node, target, cascade, pinned ? long.MaxValue : plain);
                return parts is null ? ColumnPlan.Canonical : ColumnPlan.ForDateTimeParts(parts);
            }

            case ColumnScheme.RunEnd:
            {
                if (!Allows(target, "vortex.runend") || cascade.RunsAreDead
                    || !stats.HasRunBoundaries || length / RunEndRatio < 1)
                {
                    return ColumnPlan.Canonical;
                }

                long runs = stats.RunCount;
                long cost = RunEndCostOf(runs, length, plain);
                if (cost == long.MaxValue)
                {
                    return ColumnPlan.Canonical;
                }

                RowComparer comparer = new RowComparer(arena, nodeIndex);
                ColumnPlan none = ColumnPlan.Canonical;
                return MaterializeRuns(in node, in comparer, length, runs, in none, cost);
            }

            case ColumnScheme.BitPacked:
            {
                bool integers = node.Kind == CanonicalKind.Primitive && node.PType.IsInteger();
                if (!Allows(target, "fastlanes.bitpacked") || !integers || !stats.HasBounds)
                {
                    return ColumnPlan.Canonical;
                }

                Span<int> ingested = stackalloc int[BitPackWidths.Length];
                bool haveWidths = !stats.WidthsBroken && chunk.Widths(ingested);
                if (haveWidths)
                {
                    chunk.NoteWidthsServed();
                }

                if (BitPackPlan.TryBuild(
                        arena, node, zigzag: Allows(target, "vortex.zigzag"),
                        reference: cascade.Reference ?? Reference(node, in stats),
                        ingested: haveWidths ? ingested : default) is not { } packed
                    || (packed.Transform == BitPackTransform.Frame && !Allows(target, "fastlanes.for")))
                {
                    return ColumnPlan.Canonical;
                }

                return ColumnPlan.ForBitPacking(packed) with { PredictedBytes = packed.BufferBytes };
            }

            case ColumnScheme.Dict:
                if (!Allows(target, "vortex.dict") || cascade.DictionaryIsDead)
                {
                    return ColumnPlan.Canonical;
                }

                if (chunk.TableServes(length))
                {
                    return TabledDictionary(node, in chunk, length, plain, Allows(target, "fastlanes.bitpacked"));
                }

                // No table runs on a column two bytes wide or narrower, whose worst case no
                // dictionary beats, though sixteen values of a short take a byte a row. Memory
                // exists to skip this walk; a caller's pin pays it.
                return pinned
                    ? Dictionary(arena, node, new RowComparer(arena, nodeIndex), length, plain, Allows(target, "fastlanes.bitpacked"))
                    : ColumnPlan.Canonical;

            default:
                return TrialOf(scheme, arena, nodeIndex, node, target, plain, workspace);
        }
    }

    /// <summary>One of the three trials alone, under the plain column's bytes.</summary>
    private static ColumnPlan TrialOf(
        ColumnScheme scheme, CanonicalArena arena, int nodeIndex, CanonicalNode node,
        VortexEdition target, long plain, ArrayBlobWriter.Workspace? workspace)
    {
        switch (scheme)
        {
            case ColumnScheme.Alp:
            {
                if (node.Kind != CanonicalKind.Primitive || !node.PType.IsFloat()
                    || !Allows(target, "vortex.alp"))
                {
                    return ColumnPlan.Canonical;
                }

                return AlpPlan.TryBuild(arena, nodeIndex, plain) is { } alp
                    ? ColumnPlan.ForAlp(alp) with { PredictedBytes = alp.EncodedSize }
                    : ColumnPlan.Canonical;
            }

            case ColumnScheme.AlpRd:
            {
                if (node.Kind != CanonicalKind.Primitive || !node.PType.IsFloat()
                    || !Allows(target, "vortex.alprd"))
                {
                    return ColumnPlan.Canonical;
                }

                AlpRdPlan? split = AlpRdPlan.TryBuild(arena, nodeIndex, plain);
                return split is null
                    ? ColumnPlan.Canonical
                    : ColumnPlan.ForAlpRd(split) with { PredictedBytes = split.BufferBytes };
            }

            case ColumnScheme.Zstd:
            {
                if (node.Kind is not (CanonicalKind.VarBinView or CanonicalKind.Primitive)
                    || !Allows(target, "vortex.zstd") || DataBytes(node) < ZstdMinimumBytes)
                {
                    return ColumnPlan.Canonical;
                }

                return ZstdPlan.TryBuild(arena, nodeIndex, plain, workspace) is { } frame
                    ? ColumnPlan.ForZstd(frame) with { PredictedBytes = frame.CompressedLength }
                    : ColumnPlan.Canonical;
            }

            case ColumnScheme.Fsst:
            {
                if (node.Kind != CanonicalKind.VarBinView || !Allows(target, "vortex.fsst"))
                {
                    return ColumnPlan.Canonical;
                }

                FsstPlan? fsst = FsstPlan.TryBuild(arena, nodeIndex, plain * 9 / 10);
                return fsst is null
                    ? ColumnPlan.Canonical
                    : ColumnPlan.ForFsst(fsst) with { PredictedBytes = fsst.EncodedSize };
            }

            default:
                return ColumnPlan.Canonical;
        }
    }

    /// <summary>
    /// The bytes an exact winner writes, its buffers: a bit-packing's price less its node's framing,
    /// run-end's the same as <see cref="MaterializeRuns"/> predicts them, any other's its price.
    /// </summary>
    private static long ExactBytes(ColumnScheme scheme, long price, BitPackPlan? packed) => scheme switch
    {
        ColumnScheme.BitPacked when packed is { } plan => plan.BufferBytes,
        ColumnScheme.RunEnd => Math.Max(0, price - 256),
        _ => price,
    };

    /// <summary>The run-end plan for a winner: one run needs no gather, a walked count already has it.</summary>
    private static ColumnPlan MaterializeRuns(
        in CanonicalNode node, in RowComparer comparer, int length, long runs,
        in ColumnPlan walked, long cost)
    {
        ColumnPlan plan = walked.Scheme != ColumnScheme.None
            ? walked
            : runs == 1
                ? ColumnPlan.Runs([0], [length])
                : TryRuns(in node, in comparer, length);
        // The 256 is framing, which the encoder's buffers do not hold; the prediction plan memory
        // checks is the ends and the values alone.
        return plan with { PredictedBytes = Math.Max(0, cost - 256) };
    }

    /// <summary>
    /// The dictionary plan from the ingest-time table: the same verdict <see cref="Dictionary"/>
    /// reaches by walking the chunk, reached by arithmetic on what the table already holds.
    /// </summary>
    /// <remarks>
    /// The final test is the same expression, on the same numbers. The walk prices
    /// <c>CodeBytes(rows, entries) + EntriesSize(entries)</c> against the budget once it has seen
    /// every row; its early abandonment is a lower bound of that test and never fires on a plan the
    /// test would have kept. So the plan here is the plan there, and what changes is that no row is
    /// read to reach it.
    /// <para>
    /// The entries are the count at the last block's close, not the table's current count: the
    /// table has since probed the tail the writer will carry into the next chunk, and codes are
    /// handed out in first-seen order, so the chunk's rows use exactly the codes below that count
    /// and its heap bytes are exactly the heap at that moment.
    /// </para>
    /// </remarks>
    /// <param name="node">The column chunk.</param>
    /// <param name="chunk">The cursor whose table serves this chunk.</param>
    /// <param name="length">The chunk's row count.</param>
    /// <param name="budget">The cheapest plan so far, in bytes.</param>
    /// <param name="packs">Whether the edition bit-packs the codes (<see cref="CodeBytes"/>).</param>
    private static ColumnPlan TabledDictionary(
        CanonicalNode node, in ChunkStats chunk, int length, long budget, bool packs)
    {
        DistinctTable table = chunk.Table!;
        (int entries, long heap, long named) = chunk.TableAtClose;

        long encoded = CodeBytes(length, entries, packs) + EntriesSizeOf(node, entries, heap);
        if (encoded + DictionaryOverhead >= budget)
        {
            return ColumnPlan.Canonical;
        }

        // No copy: the plan points at the table, and the encoder reads the codes and lays out the
        // entries from it directly. The table lives until the segment is written, which is after
        // the plan has been consumed.
        return ColumnPlan.Dictionary([], []) with
        {
            Table = table,
            TableNamedBytes = named >= 0 && node.Kind == CanonicalKind.VarBinView ? named : null,
            Entries = entries,
            Rows = length,
            PredictedBytes = encoded,
        };
    }

    /// <summary>
    /// FSST in place of <paramref name="dictionary"/>, a text column's, in a chunk a reader reads a part of granule by
    /// granule, <paramref name="granuleRows"/> rows each: when the dictionary's values weigh more than one granule's
    /// share of it, so that a read of one granule reads more than twice its share, and FSST writes the chunk in no more
    /// than the dictionary does and one granule's share of it, an eighth at most. The dictionary otherwise, and in a file
    /// read by its chunks alone.
    /// </summary>
    /// <remarks>
    /// A read of a few granules slices a dictionary's codes but reads its values whole, as every row may name any of them
    /// (<see cref="Indexes.GranuleBytes"/>), where FSST's bytes lie between its granules' marks. A dictionary of nearly as
    /// many values as rows saves a chunk read whole a few hundredths, and costs each read of a part its values; a key of
    /// 150 000 values, its codes 590 KB and its values 517, read 1.52 MB through its granules where its rows read 1.17.
    /// <para>
    /// The dictionary's values are priced as FSST writes them, at FSST's ratio to the plain column, ρ = F / P, F its bytes
    /// and P the plain column's: FSST takes the chunk when F ≤ (C + ρ·V)·(k + 1) / k, C the codes, V the values plain and
    /// k the chunk's granules, eight at least. Solved for F, F·(k·P − (k + 1)·V) ≤ (k + 1)·C·P is the ceiling its build
    /// stops at, under its own bar against the plain column; where the left factor is not positive, the values weigh as
    /// much as the column and any F holds.
    /// </para>
    /// </remarks>
    /// <param name="dictionary">The dictionary chosen, priced.</param>
    /// <param name="arena">The arena holding the chunk.</param>
    /// <param name="nodeIndex">The chunk.</param>
    /// <param name="node">The same chunk, resolved.</param>
    /// <param name="target">The edition written.</param>
    /// <param name="granuleRows">The rows of the file's granules; 0 for a file read by its chunks alone.</param>
    /// <param name="plain">The plain column's bytes.</param>
    private static ColumnPlan Sliceable(
        in ColumnPlan dictionary, CanonicalArena arena, int nodeIndex, in CanonicalNode node, VortexEdition target,
        int granuleRows, long plain)
    {
        int length = node.Length;
        if (dictionary.Scheme != ColumnScheme.Dict || granuleRows <= 0 || length < 2 * granuleRows
            || node.Kind != CanonicalKind.VarBinView || !Allows(target, "vortex.fsst") || dictionary.PredictedBytes <= 0)
        {
            return dictionary;
        }

        int entries = dictionary.Entries;
        long codes = CodeBytes(length, entries, Allows(target, "fastlanes.bitpacked"));
        long values = dictionary.PredictedBytes - codes;
        long granules = length / granuleRows;
        if (values * (granules - 1) <= codes)
        {
            return dictionary;
        }

        long k = Math.Max(8, granules);
        long ceiling = plain * 9 / 10;
        Int128 factor = (Int128)k * plain - (Int128)(k + 1) * values;
        if (factor > 0)
        {
            ceiling = (long)Int128.Min(ceiling, (Int128)(k + 1) * codes * plain / factor);
        }

        if (FsstPlan.TryBuild(arena, nodeIndex, ceiling) is not { } fsst)
        {
            return dictionary;
        }

        dictionary.ReleaseCodes();
        return ColumnPlan.ForFsst(fsst) with { PredictedBytes = fsst.EncodedSize };
    }

    /// <summary>
    /// The bytes the dictionary layer was priced at, over what the encoder built: the codes as
    /// <see cref="CodeBytes"/> prices those that index <paramref name="values"/>, plus the entries in the form
    /// <see cref="EntriesSize(CanonicalArena, CanonicalNode, ReadOnlySpan{int})"/> prices them.
    /// </summary>
    /// <remarks>
    /// This is what plan memory holds a dictionary to, and not the bytes its subtree produced. The
    /// prediction is codes plus entries; the children then take their own schemes -- the codes
    /// zstd, the values FSST or zstd -- and the buffers they append are a fraction of that.
    /// Comparing the prediction against the subtree instead breaks the memory on every chunk of a
    /// dictionary column, which then walks for a dictionary the table has already built. What the
    /// children make of the layer is theirs; the dictionary's own decision is what is checked.
    /// </remarks>
    /// <param name="arena">The arena holding the values child.</param>
    /// <param name="values">The values child as the encoder built it, one row per entry.</param>
    /// <param name="rows">The rows of the column the codes index.</param>
    /// <param name="target">The edition written, which says whether the codes are bit-packed (<see cref="CodeBytes"/>).</param>
    internal static long DictionaryLayerBytes(CanonicalArena arena, CanonicalNode values, int rows, VortexEdition target)
    {
        int entries = values.Length;
        return CodeBytes(rows, entries, Allows(target, "fastlanes.bitpacked")) + EntriesSize(arena, values, entries);
    }

    /// <summary>
    /// <see cref="EntriesSize(CanonicalArena, CanonicalNode, ReadOnlySpan{int})"/> over the first
    /// <paramref name="count"/> rows of <paramref name="node"/> in order -- a node that is itself
    /// the entries.
    /// </summary>
    private static long EntriesSize(CanonicalArena arena, CanonicalNode node, int count)
    {
        switch (node.Kind)
        {
            case CanonicalKind.Bool:
                return (count + 7) / 8;

            case CanonicalKind.Primitive:
                return (long)count * node.PType.ByteWidth();

            case CanonicalKind.Decimal:
                return (long)count * DecimalStorage.ByteWidth(node.Storage);

            default:
            {
                ValidityMask mask = ValidityMask.From(arena, node.Validity);
                ReadOnlySpan<byte> views = node.Views.Span;
                long heap = 0;
                for (int i = 0; i < count; i++)
                {
                    if (mask.IsValid(i))
                    {
                        heap += System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(
                            views.Slice(i * 16, 4));
                    }
                }

                long varbin = (((long)count + 1) * FsstPlan.IndexPType(heap).ByteWidth()) + heap;
                return Math.Min(((long)count * 16) + heap, varbin);
            }
        }
    }

    /// <summary>
    /// <see cref="EntriesSize(CanonicalArena, CanonicalNode, ReadOnlySpan{int})"/> from counts
    /// instead of rows: what <paramref name="entries"/> distinct values holding
    /// <paramref name="heap"/> bytes cost as a values child.
    /// </summary>
    /// <param name="node">The column chunk, for its kind and widths.</param>
    /// <param name="entries">Distinct values, the null counted as one.</param>
    /// <param name="heap">For a view column, the bytes of the non-null distinct values.</param>
    private static long EntriesSizeOf(CanonicalNode node, int entries, long heap)
    {
        switch (node.Kind)
        {
            case CanonicalKind.Bool:
                return (entries + 7) / 8;

            case CanonicalKind.Primitive:
                return (long)entries * node.PType.ByteWidth();

            case CanonicalKind.Decimal:
                return (long)entries * DecimalStorage.ByteWidth(node.Storage);

            default:
            {
                long varbin = (((long)entries + 1) * FsstPlan.IndexPType(heap).ByteWidth()) + heap;
                return Math.Min(((long)entries * 16) + heap, varbin);
            }
        }
    }

    /// <summary>Whether a canonical form has a row equality this compressor can compute.</summary>
    private static bool IsComparable(CanonicalKind kind) =>
        kind is CanonicalKind.Primitive or CanonicalKind.Bool or CanonicalKind.VarBinView
            or CanonicalKind.Decimal;

    /// <summary>
    /// Row equality and hashing over one canonical column.
    /// </summary>
    /// <remarks>
    /// Nullness is part of the value. Two null rows are equal and a null is equal to nothing else,
    /// which is what makes a run of nulls one run and a dictionary hold at most one null entry.
    /// This is not the filter's three-valued logic -- that answers "does this row match a
    /// predicate" and this answers "are these two rows the same value", and conflating them would
    /// make a run of nulls unrepresentable.
    ///
    /// Floats are compared by their raw bits: -0.0 and +0.0 are different values to a writer even
    /// though they compare equal, and collapsing them into one dictionary entry would change the
    /// data.
    /// </remarks>
    private readonly ref struct RowComparer
    {
        private readonly CanonicalNode _node;
        private readonly ValidityMask _mask;

        /// <summary>
        /// Bytes per row for a fixed-width column, or 0 for <c>Bool</c> and <c>VarBinView</c>.
        /// </summary>
        /// <remarks>
        /// The kind and the width are properties of the column, so they are resolved once in the
        /// constructor rather than re-derived per call — a `switch` on the kind, then
        /// `PType.ByteWidth()` or `DecimalStorage.ByteWidth()`. `Equal` and `Hash` are called once
        /// or more per row of every column of the file, so what is left of them is what the write
        /// costs; a single width test is something the compiler can fold away.
        /// </remarks>
        private readonly int _width;

        /// <summary>The values of a fixed-width column, the bits of a Bool one, the strings of a VarBinView one.</summary>
        /// <remarks>
        /// Taken once, as the width is: the node's accessors look its record up and check its kind
        /// at each call, and a comparer is asked about every row.
        /// </remarks>
        private readonly ReadOnlySpan<byte> _values;

        private readonly ReadOnlySpan<byte> _bits;

        private readonly int _bitOffset;

        private readonly ViewValues _strings;

        /// <summary>
        /// The views of a VarBinView column, and whether this library's kernels wrote them, zero past every inline value's
        /// bytes: two equal views hold one value whoever wrote them, and two padded views of a value of twelve bytes or less
        /// that differ hold two.
        /// </summary>
        private readonly ReadOnlySpan<Int128> _views;

        private readonly bool _padded;

        internal RowComparer(CanonicalArena arena, int nodeIndex)
        {
            _node = arena.GetNode(nodeIndex);
            _mask = ValidityMask.From(arena, _node.Validity);
            _width = _node.Kind switch
            {
                CanonicalKind.Bool or CanonicalKind.VarBinView => 0,
                CanonicalKind.Decimal => Types.Numerics.DecimalStorage.ByteWidth(_node.Storage),
                _ => _node.PType.ByteWidth(),
            };

            switch (_node.Kind)
            {
                case CanonicalKind.VarBinView:
                    _strings = new ViewValues(_node);
                    _views = MemoryMarshal.Cast<byte, Int128>(_node.Views.Span);
                    _padded = _node.Arena.RecordRef(_node.Index).PaddedViews;
                    break;
                case CanonicalKind.Bool:
                    _bits = _node.Bits.Span;
                    _bitOffset = _node.BitOffset;
                    break;
                default:
                    _values = _node.Values.Span;
                    break;
            }
        }

        internal bool Equal(int a, int b)
        {
            bool validA = _mask.IsValid(a);
            if (validA != _mask.IsValid(b))
            {
                return false;
            }

            return !validA || EqualValues(a, b);
        }

        /// <summary>The validity of the column's rows.</summary>
        internal ValidityMask Mask => _mask;

        /// <summary>Whether rows <paramref name="a"/> and <paramref name="b"/>, both valid, hold the same value.</summary>
        internal bool EqualValues(int a, int b)
        {
            if (_width == 0)
            {
                return _node.Kind == CanonicalKind.Bool
                    ? CanonicalSupport.BitAt(_bits, _bitOffset + a) == CanonicalSupport.BitAt(_bits, _bitOffset + b)
                    : EqualViews(a, b);
            }

            // The widths that are one load are read as one load. `SequenceEqual` over four bytes is
            // a call with a length check in front of it, and a handful of bytes is what the average
            // row actually is.
            ReadOnlySpan<byte> values = _values;
            return _width switch
            {
                1 => values[a] == values[b],
                2 => Read<ushort>(values, a) == Read<ushort>(values, b),
                4 => Read<uint>(values, a) == Read<uint>(values, b),
                8 => Read<ulong>(values, a) == Read<ulong>(values, b),
                _ => Fixed(a).SequenceEqual(Fixed(b)),
            };
        }

        /// <summary>
        /// Whether rows <paramref name="a"/> and <paramref name="b"/> of a VarBinView column hold the same bytes, read from
        /// their views first, as <see cref="ViewRuns"/> reads them: equal views hold one value; views of two lengths hold two;
        /// past four bytes a view carries the value's first four, and padded views of twelve bytes or less carry it whole.
        /// Only two values that agree as far as their views tell compare their bytes.
        /// </summary>
        /// <remarks>
        /// The run search over a text column with nulls, a variant's shredded leaf, asks this of every pair of values that
        /// follow each other, and each comparison sliced both rows out of their buffers: a kernel of 8192 rows of them, in
        /// runs, took 28.2 µs, 27.3 µs reading the views first (<c>RunScanBenchmarks</c>, 2026-11-18).
        /// </remarks>
        private bool EqualViews(int a, int b)
        {
            Int128 left = _views[a];
            Int128 right = _views[b];
            if (left == right)
            {
                return true;
            }

            ulong head = (ulong)left;
            uint length = (uint)head;
            if (length != (uint)(ulong)right
                || (length >= 4 && head != (ulong)right)
                || (_padded && length <= 12))
            {
                return false;
            }

            return _strings.At(a).SequenceEqual(_strings.At(b));
        }

        internal int Hash(int row)
        {
            if (!_mask.IsValid(row))
            {
                return 0;
            }

            if (_width == 0)
            {
                return _node.Kind == CanonicalKind.Bool
                    ? CanonicalSupport.BitAt(_bits, _bitOffset + row) ? 1 : 2
                    : Hash(_strings.At(row));
            }

            ReadOnlySpan<byte> values = _values;
            return _width switch
            {
                1 => Mix(values[row]),
                2 => Mix(Read<ushort>(values, row)),
                4 => Mix(Read<uint>(values, row)),
                8 => Mix(Read<ulong>(values, row)),
                _ => Hash(Fixed(row)),
            };
        }

        /// <summary>Row <paramref name="row"/> of a fixed-width column, read as its own width.</summary>
        private static T Read<T>(ReadOnlySpan<byte> values, int row)
            where T : unmanaged =>
            MemoryMarshal.Read<T>(values.Slice(row * Unsafe.SizeOf<T>(), Unsafe.SizeOf<T>()));

        /// <summary>
        /// A whole fixed-width value mixed in one step, where <see cref="Hash(ReadOnlySpan{byte})"/>
        /// would have taken one step per byte.
        /// </summary>
        /// <remarks>
        /// It need not agree with the byte-wise hash, and does not. Nothing persists this hash: it
        /// picks a bucket, collisions are settled by <see cref="Equal"/>, and a dictionary code is
        /// handed out by order of first appearance, so the file's bytes do not depend on it at all.
        /// </remarks>
        private static int Mix(ulong value) => (int)KeyHash.Mix(value);

        private ReadOnlySpan<byte> Fixed(int row) =>
            _values.Slice(row * _width, _width);

        /// <summary>
        /// The write path's one byte-string hash, <see cref="KeyHash.Bytes"/>: it lives there so
        /// that this comparer and the ingest-time <see cref="DistinctTable"/> cannot disagree on
        /// what a value hashes to.
        /// </summary>
        /// <param name="bytes">The value's bytes.</param>
        private static int Hash(ReadOnlySpan<byte> bytes) => (int)KeyHash.Bytes(bytes);
    }
}
