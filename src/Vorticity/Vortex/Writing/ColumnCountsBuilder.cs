using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.Types;

namespace Vorticity.Writing;

/// <summary>A number column the counts of the other columns carry the states of, when it is among the first (<see cref="CountsPlan.MostCarried"/>); its values in a batch are the batch's (<see cref="MeasureRows"/>).</summary>
internal sealed class CountedMeasure(int field, MeasureKind kind, int width)
{
    /// <summary>The top-level column.</summary>
    internal int Field { get; } = field;

    /// <summary>How its values are summed.</summary>
    internal MeasureKind Kind { get; } = kind;

    /// <summary>The bytes of one of its values.</summary>
    internal int Width { get; } = width;

    /// <summary>
    /// Whether the counts still carry it: a number of few values counts as a column of its own instead, and one whose
    /// batch came in a form the plan does not read is carried by none. Once false, never true again; a measure the
    /// counts stopped carrying is written by none, whatever each folded of it before.
    /// </summary>
    internal volatile bool Live = true;
}

/// <summary>A measure's values in one batch, read once for every column's counts (<see cref="CountsPlan.Prepare"/>).</summary>
internal sealed class MeasureRows
{
    /// <summary>The batch's integers, unsigned ones as their bits, by row.</summary>
    internal Block<long> Integers;

    /// <summary>The batch's floats, by row.</summary>
    internal Block<double> Floats;

    /// <summary>
    /// The batch's floats split once into their bins' parts, which every column's entry of a row adds (<see cref="IndexedSum.Split"/>);
    /// empty for a measure past those the counts carry (<see cref="CountsPlan.MostCarried"/>), which its own statistics alone read.
    /// </summary>
    internal Block<IndexedSum.Split> Splits;

    /// <summary>
    /// The bucket of each row's value on the sketches' grid, which every column's entry of a row counts
    /// (<see cref="EntrySketches.Add(int, ReadOnlySpan{int}, ReadOnlySpan{int})"/>): found while a column of the plan builds sketches.
    /// </summary>
    internal Block<int> Buckets;

    /// <summary>Whether each row of the batch holds a value, 1 or 0, when <see cref="HasNulls"/>.</summary>
    internal Block<byte> Flags;

    /// <summary>Whether a row of the batch holds no value.</summary>
    internal bool HasNulls;

    /// <summary>Whether no row of the batch holds a value: the blocks are then as a batch before left them, perhaps shorter than this one.</summary>
    internal bool NoValue;

    /// <summary>Whether each of the rows <c>[start, start + count)</c> holds a value; empty when every one does.</summary>
    internal ReadOnlySpan<byte> ValidOf(int start, int count) => HasNulls ? Flags.AsSpan(start, count) : default;

    /// <summary>The blocks back to the pool, for <paramref name="account"/>, which they were counted in: of no batch until the next is read.</summary>
    internal void Release(MemoryAccount account)
    {
        Blocks.Return(account, Integers);
        Blocks.Return(account, Floats);
        Blocks.Return(account, Splits);
        Blocks.Return(account, Buckets);
        Blocks.Return(account, Flags);
        Integers = default;
        Floats = default;
        Splits = default;
        Buckets = default;
        Flags = default;
        HasNulls = false;
    }
}

/// <summary>
/// What a batch's counts read beside their own column, read or written once for every column: each measure's values
/// (<see cref="CountsPlan.Prepare"/>) and each wide column's hash of each row, which its sheet writes as it takes the rows
/// (<see cref="ColumnSheetBuilder.HashRows"/>). The batch's own, not the plan's, so that the columns of one batch read
/// the values of that batch whatever another batch is doing; handed to each builder that reads them before it is fed
/// (<see cref="IndexBuilder.Counted"/>).
/// </summary>
/// <param name="account">Whom its blocks are counted for, the writer's: 53 bytes a row of each float the counts carry, as much as the rows themselves of a table of numbers. The process's for none.</param>
internal sealed class CountedRows(MemoryAccount? account = null) : IDisposable
{
    private readonly MemoryAccount _account = account ?? MemoryAccount.Kept;
    private MeasureRows?[] _measures = [];
    private Block<ulong>[] _hashes = [];
    private bool[] _whole = [];

    /// <summary>
    /// Makes the place of each of <paramref name="measures"/> measures and <paramref name="wide"/> wide columns, before the
    /// batch's columns are fed side by side: each then reads or writes its own place alone, and none grows an array another
    /// column reads. On the thread that prepares the batch (<see cref="CountsPlan.Prepare"/>).
    /// </summary>
    internal void Shape(int measures, int wide)
    {
        if (_measures.Length < measures)
        {
            Array.Resize(ref _measures, measures);
        }

        for (int m = 0; m < measures; m++)
        {
            _measures[m] ??= new MeasureRows();
        }

        if (_hashes.Length < wide)
        {
            Array.Resize(ref _hashes, wide);
            Array.Resize(ref _whole, wide);
        }
    }

    /// <summary>The values of measure <paramref name="measure"/>, by its number in the plan.</summary>
    internal MeasureRows Measure(int measure)
    {
        if (_measures.Length <= measure)
        {
            Array.Resize(ref _measures, measure + 1);
        }

        return _measures[measure] ??= new MeasureRows();
    }

    /// <summary>
    /// Room for the hashes of wide column <paramref name="wide"/>'s rows <c>[start, start + count)</c>, those before
    /// <paramref name="start"/> kept: a batch's first rows start its hashes, its next pieces keep those before them.
    /// </summary>
    internal Span<ulong> Hashes(int wide, int start, int count)
    {
        if (_hashes.Length <= wide)
        {
            Array.Resize(ref _hashes, wide + 1);
            Array.Resize(ref _whole, wide + 1);
        }

        _whole[wide] = start == 0 || _whole[wide];
        ref Block<ulong> hashes = ref _hashes[wide];
        if (hashes.Length < start + count)
        {
            Block<ulong> grown = Blocks.Rent<ulong>(_account, (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(start + count, Math.Max(1_024, hashes.Length * 2))));
            int kept = Math.Min(start, hashes.Length);
            hashes.AsSpan(0, kept).CopyTo(grown);
            grown.AsSpan(kept).Clear();
            Blocks.Return(_account, hashes);
            hashes = grown;
        }

        return hashes.AsSpan();
    }

    /// <summary>Says that a row of the batch fed to wide column <paramref name="wide"/> has no hash: none of its rows is read.</summary>
    internal void Unhashed(int wide) => _whole[wide] = false;

    /// <summary>The hash of each row of the batch of wide column <paramref name="wide"/>, 0 for a null; empty when a row of it has none.</summary>
    internal ReadOnlySpan<ulong> RowHashes(int wide) =>
        wide < _hashes.Length && _whole[wide] ? _hashes[wide].AsSpan() : default;

    /// <summary>Whom its blocks are counted for.</summary>
    internal MemoryAccount Account => _account;

    /// <summary>Its blocks back to the pool: of no batch, until the next is read into others.</summary>
    public void Dispose()
    {
        for (int w = 0; w < _hashes.Length; w++)
        {
            Blocks.Return(_account, _hashes[w]);
            _hashes[w] = default;
            _whole[w] = false;
        }

        foreach (MeasureRows? measure in _measures)
        {
            measure?.Release(_account);
        }
    }
}

/// <summary>
/// A text column of many values that repeat, whose distinct values the counts of every column of few values keep, an entry
/// each: its sheet hashes each row of a batch for them.
/// </summary>
internal sealed class WideColumn(int field, ColumnSheetBuilder sheet)
{
    /// <summary>The top-level column.</summary>
    internal int Field { get; } = field;

    /// <summary>Its sheet, which hashes its rows.</summary>
    internal ColumnSheetBuilder Sheet { get; } = sheet;

    /// <summary>Whether the counts still keep its distinct values; once false, never true again.</summary>
    internal bool Live { get; set; } = true;
}

/// <summary>
/// What the counts of a file's columns share (<see cref="ColumnCountsBuilder"/>): the number columns every column's counts
/// carry as measures. Each batch's measures are read once, before any column is counted (<see cref="Prepare"/>), so that
/// the columns, counted side by side, only read them.
/// </summary>
/// <remarks>
/// The grain of the counts is the object: the application cuts its objects by the values it chooses, and the counts
/// describe each one's rows whole.
/// </remarks>
internal sealed class CountsPlan
{
    private CountsPlan(CountedMeasure[] measures)
    {
        Measures = measures;
    }

    /// <summary>The number columns whose values are read once a batch: every top-level integer and float.</summary>
    internal CountedMeasure[] Measures { get; }

    /// <summary>
    /// The number columns the counts of a column carry the states of at most, the first of the schema: each row folds them all in
    /// the entry of each column counted. Carried whole, those of a table of 400 numbers and 200 texts of a thousand values took
    /// 9.8 GiB and four fifths of the time of a job of 80,000 rows. A question of another reads the rows.
    /// </summary>
    internal const int MostCarried = 64;

    /// <summary>The columns up to which each one's counts have their limits whole; those of a wider table share as much (<see cref="ShareOf"/>).</summary>
    internal const int WholeColumns = 128;

    /// <summary>The columns of the file.</summary>
    internal int Columns { get; private init; } = 1;

    /// <summary>What a column may take of <paramref name="limit"/>, a limit of one of a table of <see cref="WholeColumns"/> columns at most.</summary>
    internal long ShareOf(long limit) => Columns <= WholeColumns ? limit : limit * WholeColumns / Columns;

    /// <summary>
    /// The text columns whose distinct values the counts of the columns whose values hold <see cref="ColumnCountsBuilder.AttachRows"/>
    /// rows each on average keep, an entry each: every text column with a sheet at first, then those of more than
    /// <see cref="ColumnCountsBuilder.WideValues"/> values whose values repeat (<see cref="SettleWide"/>).
    /// </summary>
    internal List<WideColumn> Wide { get; } = [];

    /// <summary>
    /// The rows the object holds at most, 0 when unknown: what tells a column's counts, before the object ends, that its
    /// values can no longer hold the rows each that its sketches and its registers ask for (<see cref="ColumnCountsBuilder.SketchRows"/>,
    /// <see cref="ColumnCountsBuilder.AttachRows"/>), so that it lets them go rather than build what its end would drop.
    /// </summary>
    internal long RowBound { get; set; }

    // The columns that still build sketches of their measures: once there is none, no batch's buckets are found.
    private int _sketching;

    /// <summary>Counts a column that builds sketches from now on, or no longer does.</summary>
    internal void Sketching(bool starts) => Interlocked.Add(ref _sketching, starts ? 1 : -1);

    /// <summary>
    /// Settles which text columns stay wide: one whose values hardly repeat is an identifier, whose distinct values in an
    /// entry are the entry's rows, which the counts give, and one of at most <see cref="ColumnCountsBuilder.WideValues"/> values
    /// is counted as a column instead: once its sheet gave its counts up, or once its first rows are in or the file ends.
    /// </summary>
    internal void SettleWide(bool end)
    {
        foreach (WideColumn wide in Wide)
        {
            Settle(wide, end);
        }
    }

    /// <summary>
    /// <see cref="SettleWide"/> for the one wide column <paramref name="wide"/>, from its sheet alone: what the column's own
    /// pose of a batch settles, the batch in, whatever the other columns are doing.
    /// </summary>
    internal static void Settle(WideColumn wide, bool end)
    {
        ColumnSheetBuilder sheet = wide.Sheet;
        bool settled = end || sheet.Rows - sheet.Nulls >= ColumnCountsBuilder.FirstCheck;
        long valid = sheet.Rows - sheet.Nulls;
        if (wide.Live && (!sheet.Counting || (settled && (sheet.Distinct <= ColumnCountsBuilder.WideValues || sheet.Distinct * 4L > valid))))
        {
            wide.Live = false;
            sheet.StopHashing();
        }
    }

    /// <summary>The plan of a file of <paramref name="schema"/>, a struct of its columns; null for another.</summary>
    internal static CountsPlan? For(DType schema)
    {
        if (schema.Kind != DTypeKind.Struct)
        {
            return null;
        }

        List<CountedMeasure> measures = [];
        for (int field = 0; field < schema.FieldCount; field++)
        {
            DType dtype = schema.GetField(field);
            if (dtype.Kind != DTypeKind.Primitive)
            {
                continue;
            }

            MeasureKind? kind = dtype.PType switch
            {
                PType.I8 or PType.I16 or PType.I32 or PType.I64 => MeasureKind.Signed,
                PType.U8 or PType.U16 or PType.U32 or PType.U64 => MeasureKind.Unsigned,
                PType.F32 or PType.F64 => MeasureKind.Float,
                _ => null,
            };
            if (kind is { } measured)
            {
                measures.Add(new CountedMeasure(field, measured, dtype.PType.ByteWidth()));
            }
        }

        return new CountsPlan([.. measures]) { Columns = schema.FieldCount };
    }

    /// <summary>The measure column <paramref name="field"/> is, or -1.</summary>
    internal int MeasureOf(int field) => Array.FindIndex(Measures, m => m.Field == field);

    /// <summary>Reads the batch's measures' values into <paramref name="into"/>, the batch's, before its columns are counted.</summary>
    internal void Prepare(CountedRows into, CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int rows)
    {
        // Every measure's and every wide column's place made here, before the columns are fed: the columns of a block in
        // flight are fed side by side, and two growing the same array at once lost one's place.
        into.Shape(Measures.Length, Wide.Count);
        for (int m = 0; m < Measures.Length; m++)
        {
            CountedMeasure measure = Measures[m];
            if (!measure.Live)
            {
                continue;
            }

            MeasureRows held = into.Measure(m);
            if (!Read(measure, held, into.Account, arena, fieldNodes[measure.Field], rows, splits: m < MostCarried))
            {
                measure.Live = false;
            }
            else if (m < MostCarried && !held.NoValue && Volatile.Read(ref _sketching) > 0)
            {
                Bucket(measure.Kind, held, into.Account, rows);
            }
        }
    }

    /// <summary>The bucket of each of a batch's values, found once for the entries of every column its row falls in.</summary>
    private static void Bucket(MeasureKind kind, MeasureRows held, MemoryAccount account, int rows)
    {
        Blocks.Ensure(account, ref held.Buckets, rows);
        Span<int> buckets = held.Buckets.AsSpan(0, rows);
        if (kind == MeasureKind.Float)
        {
            EntrySketches.Buckets(held.Floats.AsSpan(0, rows), held.ValidOf(0, rows), buckets);
        }
        else
        {
            EntrySketches.Buckets(held.Integers.AsSpan(0, rows), kind == MeasureKind.Signed, held.ValidOf(0, rows), buckets);
        }
    }

    /// <summary>
    /// The values of measure <paramref name="measure"/>'s node <paramref name="nodeIndex"/>, into <paramref name="held"/>;
    /// false for a form it does not read. A float's are split too with <paramref name="splits"/>.
    /// </summary>
    private static bool Read(CountedMeasure measure, MeasureRows held, MemoryAccount account, CanonicalArena arena, int nodeIndex, int rows, bool splits)
    {
        CanonicalNode node = arena.GetNode(nodeIndex);
        ValidityMask valid = ValidityMask.From(arena, node.Validity);
        held.NoValue = valid.AllInvalid;
        if (held.NoValue)
        {
            Flags(held, account, rows).Clear();
            return true;
        }

        bool floats = measure.Kind == MeasureKind.Float;
        if (floats)
        {
            Blocks.Ensure(account, ref held.Floats, rows);
        }
        else
        {
            Blocks.Ensure(account, ref held.Integers, rows);
        }

        if (node.Kind == CanonicalKind.Constant)
        {
            ReadOnlySpan<byte> element = node.ConstantElement;
            if (floats)
            {
                held.Floats.AsSpan(0, rows).Fill(Float(element, measure.Width, 0));
            }
            else
            {
                held.Integers.AsSpan(0, rows).Fill(Integer(element, measure.Width, 0, measure.Kind == MeasureKind.Signed));
            }
        }
        else if (node.Kind == CanonicalKind.Primitive)
        {
            ReadOnlySpan<byte> values = node.Values.Span;
            if (floats)
            {
                Span<double> into = held.Floats.AsSpan(0, rows);
                if (measure.Width == 8)
                {
                    MemoryMarshal.Cast<byte, double>(values)[..rows].CopyTo(into);
                }
                else
                {
                    Arrays.Kernels.NumberWidening.Widen(MemoryMarshal.Cast<byte, float>(values), into);
                }
            }
            else
            {
                Span<long> into = held.Integers.AsSpan(0, rows);
                bool signed = measure.Kind == MeasureKind.Signed;
                switch (measure.Width)
                {
                    case 8:
                        MemoryMarshal.Cast<byte, long>(values)[..rows].CopyTo(into);
                        break;
                    case 4 when signed:
                        Widen(MemoryMarshal.Cast<byte, int>(values), into);
                        break;
                    case 4:
                        Widen(MemoryMarshal.Cast<byte, uint>(values), into);
                        break;
                    case 2 when signed:
                        Widen(MemoryMarshal.Cast<byte, short>(values), into);
                        break;
                    case 2:
                        Widen(MemoryMarshal.Cast<byte, ushort>(values), into);
                        break;
                    case 1 when signed:
                        Widen(MemoryMarshal.Cast<byte, sbyte>(values), into);
                        break;
                    default:
                        Widen(values, into);
                        break;
                }
            }
        }
        else
        {
            return false;
        }

        if (floats && splits)
        {
            // Each float split once, for the entries of every column its row falls in.
            Blocks.Ensure(account, ref held.Splits, rows);
            Split(held.Floats.AsSpan(0, rows), held.Splits.AsSpan(0, rows));
        }

        held.HasNulls = !valid.AllValid;
        if (!held.HasNulls)
        {
            return true;
        }

        Span<byte> flags = Flags(held, account, rows);
        for (int row = 0; row < rows; row++)
        {
            flags[row] = valid.IsValid(row) ? (byte)1 : (byte)0;
        }

        return true;
    }

    private static Span<byte> Flags(MeasureRows held, MemoryAccount account, int rows)
    {
        Blocks.Ensure(account, ref held.Flags, rows);
        held.HasNulls = true;
        return held.Flags.AsSpan(0, rows);
    }

    /// <summary>Each of <paramref name="values"/> split into its bins' parts.</summary>
    internal static void Split(ReadOnlySpan<double> values, Span<IndexedSum.Split> splits)
    {
        for (int row = 0; row < values.Length; row++)
        {
            splits[row] = IndexedSum.SplitOf(values[row]);
        }
    }

    /// <summary>
    /// What the values of a batch of <paramref name="rows"/> rows take (<see cref="Prepare"/>), and the hashes of its wide columns: what
    /// the writer of a block has lent for them.
    /// </summary>
    internal long BytesOf(int rows)
    {
        long bytes = 0;
        for (int m = 0; m < Measures.Length; m++)
        {
            bool isFloat = Measures[m].Kind == MeasureKind.Float;
            bytes += !Measures[m].Live ? 0
                : m >= MostCarried ? sizeof(long)
                : sizeof(long) + sizeof(int) + (isFloat ? Unsafe.SizeOf<IndexedSum.Split>() : 0);
        }

        foreach (WideColumn wide in Wide)
        {
            bytes += wide.Live ? sizeof(ulong) : 0;
        }

        return bytes * rows;
    }

    private static void Widen<T>(ReadOnlySpan<T> values, Span<long> into)
        where T : unmanaged, System.Numerics.IBinaryInteger<T> =>
        Arrays.Kernels.NumberWidening.Widen(values, into);

    /// <summary>The integer at <paramref name="at"/> of <paramref name="value"/>'s values of <paramref name="width"/> bytes, unsigned ones as their bits.</summary>
    internal static long Integer(ReadOnlySpan<byte> value, int width, int at, bool signed) => (width, signed) switch
    {
        (8, _) => MemoryMarshal.Read<long>(value[(at * 8)..]),
        (4, true) => MemoryMarshal.Read<int>(value[(at * 4)..]),
        (4, false) => MemoryMarshal.Read<uint>(value[(at * 4)..]),
        (2, true) => MemoryMarshal.Read<short>(value[(at * 2)..]),
        (2, false) => MemoryMarshal.Read<ushort>(value[(at * 2)..]),
        (_, true) => (sbyte)value[at],
        _ => value[at],
    };

    private static double Float(ReadOnlySpan<byte> value, int width, int at) =>
        width == 8 ? MemoryMarshal.Read<double>(value[(at * 8)..]) : MemoryMarshal.Read<float>(value[(at * 4)..]);
}
/// <summary>
/// Builds one column's counts (<see cref="ColumnCounts"/>) as the column is written: each row's value, numbered by the
/// column's sheet, names an entry that counts its rows and folds every measure the plan carries, its values, its exact
/// sum, its least and its greatest. A column whose values hardly repeat, one whose sheet gave its counts up, and a number
/// of more than <see cref="FewValues"/> values, a measure, keep none.
/// </summary>
/// <remarks>
/// <para>
/// A number of at most <see cref="FewValues"/> values in its first <see cref="FirstCheck"/> rows, a status or a code,
/// is counted as a column and stops being a measure of the others; one of more is a measure and is not counted. A file
/// of fewer rows settles it at its end (<see cref="Settle"/>), before any column's counts are written.
/// </para>
/// <para>
/// An entry is one record of words in <see cref="StateWords"/>' layout over every measure of the plan, so that a row
/// folds into the few lines of the cache its entry takes, a float sum in place; the counts write the words of the
/// measures still carried. A row's entry is looked up in a table of the values' numbers.
/// </para>
/// <para>
/// The entries are an absolute budget, <see cref="EntryLimit"/> a column: past it, the values whose rows are fewest
/// so far are left out, their entries merged into the entry of the values left out, exact, and a value left out stays
/// out, so that every value kept is counted from its first row.
/// </para>
/// </remarks>
internal sealed class ColumnCountsBuilder : IndexBuilder
{
    /// <summary>The entries a column's counts keep at most, the values left out aside.</summary>
    internal const int EntryLimit = 1 << 20;

    /// <summary>
    /// The words a column's entries hold at most, 128 MiB: a table of many number columns, whose entries are long, keeps
    /// fewer of them.
    /// </summary>
    private const int WordLimit = 1 << 24;

    /// <summary>The most values a number column holds and is counted as a column rather than carried as a measure.</summary>
    internal const int FewValues = 64;

    /// <summary>
    /// The valid rows each of a column's values holds on average, at least, for its entries to keep a quantile sketch of
    /// each measure, the distribution of its values (spec H, 2): a sketch of about a kibibyte then costs some four bytes a
    /// row of the column at most, whatever the object's size. Decided once the object is written, and known before when
    /// the column holds more values than the object's rows can give this many each (<see cref="CountsPlan.RowBound"/>).
    /// </summary>
    internal const int SketchRows = 256;

    /// <summary>
    /// The bytes a column's sketches take at most while the object is written, about a kibibyte each (<see cref="SketchBytes"/>):
    /// past as many values as fit, the column keeps none.
    /// </summary>
    internal const long SketchBudget = 64L << 20;

    /// <summary>What a sketch of a measure of a value is reckoned to take while it is built.</summary>
    private const int SketchSize = 1 << 10;

    /// <summary>The valid rows at which a number shows whether it is counted or carried, and a text column whether it is wide.</summary>
    internal const long FirstCheck = 1 << 16;

    /// <summary>The fewest values a text column holds past which it is wide: the columns of few values keep its distinct values.</summary>
    internal const int WideValues = 1_000;

    /// <summary>
    /// The valid rows each of a column's values holds on average, at least, for its entries to keep the distinct values of
    /// every wide column (spec H, 2): registers of some two kibibytes a wide column then cost about a byte a row. Decided
    /// once the object is written, and known before when the column holds more values than the object's rows can give
    /// this many each (<see cref="CountsPlan.RowBound"/>).
    /// </summary>
    internal const int AttachRows = 2_048;

    /// <summary>
    /// The most values a column's entries keep registers of while the object is written: past them, none. An object of
    /// known rows keeps them of fewer, its rows over <see cref="AttachRows"/> (<see cref="AttachLimit"/>).
    /// </summary>
    internal const int AttachCeiling = 8_192;

    /// <summary>The bits of the sketches' grid: a relative error of 1 %, the engine's for a quantile asked with none.</summary>
    internal static readonly int SketchBits = QuantileSketch.BitsFor(0.01);

    /// <summary>The share of the valid rows the distinct values may reach for the column to be counted: a quarter.</summary>
    private const int RepeatShare = 4;
    private const int NullValue = -1;
    private const int OtherValues = -2;

    private readonly ColumnSheetBuilder _sheet;

    // Whom the distinct columns' registers are counted for: the writer the counts are built for.
    private readonly MemoryAccount _account;

    // The same for what the counts do without when there is no room: their sketches and their registers.
    private readonly MemoryAccount _spare;
    private readonly CountsPlan _plan;
    private readonly int _limit;
    private readonly int _self;
    private readonly bool _number;
    private int _entryLimit;

    // The measures an entry's record holds, by their number in the plan, how each is summed, and where its words lie past
    // the entry's rows: every measure the plan still carries, the column itself aside.
    private int[] _measures;
    private MeasureKind[] _kinds;
    private int[] _at;
    private int _stride;
    private bool _settled;
    private bool _dropped;

    // The entries: each one's value's number, NullValue or OtherValues, and its record of words. Like every working block
    // of the counts, from the pool, given back as they grow and when the counts drop or are disposed.
    private int _entries;
    private Block<int> _entryValue;
    private Block<long> _words;

    // The entry of each value's number, -1 for none; and the entries of the nulls and of the values left out, -1 for none.
    private Block<int> _entryOf;
    private int _nullEntry = -1;
    private int _otherEntry = -1;
    private bool[]? _leftOut;

    // Each row's entry, as where its record starts and as its number.
    private Block<int> _rowEntries;
    private Block<int> _rowIndexes;

    // For each measure the records hold, the quantile sketches of the entries, each made at its entry's first value, encoded
    // at the end; null once they would pass SketchBudget.
    private EntrySketches[]? _sketches;

    // Each row's entry by its row in the batch being fed, which the distinct values read once the batch is in; and for each
    // wide column of the plan, the registers of its entries, ColumnSheet.Registers bytes an entry one after another in a
    // block of the shared pool, those of an entry no row reached left at zero (a rank is 1 at least): none for a column
    // whose counts went, and the whole null once the column holds more than AttachLimit values.
    private readonly int _field;
    private Block<int> _batchEntries;
    private BlockOwner?[]? _distinct;

    /// <param name="sheet">The column's sheet, fed first, which numbers its rows' values.</param>
    /// <param name="plan">What the file's counts share.</param>
    /// <param name="field">The column.</param>
    /// <param name="account">Whom the distinct columns' registers are counted for: the writer's or the indexer's work.</param>
    /// <param name="entryLimit">The entries kept at most, <see cref="EntryLimit"/> unless a test asks for fewer.</param>
    internal ColumnCountsBuilder(ColumnSheetBuilder sheet, CountsPlan plan, int field, MemoryAccount account, int entryLimit = EntryLimit)
    {
        _account = account;
        _spare = account.Spare();
        _sheet = sheet;
        _plan = plan;
        _field = field;
        _distinct = new BlockOwner?[plan.Wide.Count];

        _self = plan.MeasureOf(field);
        _number = _self >= 0;
        _settled = !_number;
        _limit = entryLimit;
        (_measures, _kinds, _at, _stride) = Layout([.. Enumerable.Range(0, Math.Min(plan.Measures.Length, CountsPlan.MostCarried)).Where(m => m != _self)]);
        _entryLimit = EntriesOf(_stride);
        if (_measures.Length > 0)
        {
            _sketches = new EntrySketches[_measures.Length];
            for (int k = 0; k < _measures.Length; k++)
            {
                _sketches[k] = new EntrySketches(SketchBits, _spare);
            }

            plan.Sketching(starts: true);
        }

        sheet.NumberRows();
    }

    /// <summary>Whom the entries are counted for: with those of the file's other columns (<see cref="CountsAccount"/>), or the writer's account.</summary>
    internal MemoryAccount Entries
    {
        get => field ?? _account;
        init;
    }

    /// <summary>The entries of <paramref name="stride"/> words the column keeps at most.</summary>
    private int EntriesOf(int stride) => Math.Min(_limit, (int)Math.Max(1_024, _plan.ShareOf(WordLimit) / stride));

    /// <summary>The layout of a record of the measures <paramref name="measures"/>: their kinds, where their words lie, and the record's words.</summary>
    private (int[] Measures, MeasureKind[] Kinds, int[] At, int Stride) Layout(int[] measures)
    {
        MeasureKind[] kinds = new MeasureKind[measures.Length];
        int[] at = new int[measures.Length];
        int next = 1;
        for (int k = 0; k < measures.Length; k++)
        {
            kinds[k] = _plan.Measures[measures[k]].Kind;
            at[k] = next;
            next += MeasureLayout.Words(kinds[k] == MeasureKind.Float);
        }

        return (measures, kinds, at, next);
    }

    /// <summary>
    /// Drops from every record the words of the measures the plan no longer carries, a number counted as a column since:
    /// the records shorter, the rows that follow reach fewer lines of the cache.
    /// </summary>
    private void Relayout()
    {
        // Every batch asks; the measures change once at most, when a number column settles. The work apart, whose lambdas'
        // closure would be made at every call, before any return.
        foreach (int m in _measures)
        {
            if (!_plan.Measures[m].Live)
            {
                Relayout([.. _measures.Where(kept => _plan.Measures[kept].Live)]);
                return;
            }
        }
    }

    /// <summary>The records laid out again for the measures <paramref name="live"/>, those the plan still carries.</summary>
    private void Relayout(int[] live)
    {
        int[] oldAt = _at;
        int[] oldMeasures = _measures;
        int oldStride = _stride;
        Block<long> old = _words;
        if (_sketches is { } sketches)
        {
            int[] from = Array.ConvertAll(live, m => Array.IndexOf(oldMeasures, m));
            for (int o = 0; o < sketches.Length; o++)
            {
                if (Array.IndexOf(from, o) < 0)
                {
                    sketches[o].Dispose();
                }
            }

            _sketches = Array.ConvertAll(from, o => sketches[o]);
        }

        (_measures, _kinds, _at, _stride) = Layout(live);
        _entryLimit = EntriesOf(_stride);
        _words = Blocks.Rent<long>(Entries, _entryValue.Length * _stride);
        for (int e = 0; e < _entries; e++)
        {
            _words[e * _stride] = old[e * oldStride];
            for (int k = 0, o = 0; k < _measures.Length; k++)
            {
                while (oldMeasures[o] != _measures[k])
                {
                    o++;
                }

                old.AsSpan((e * oldStride) + oldAt[o], MeasureLayout.Words(_kinds[k] == MeasureKind.Float))
                    .CopyTo(_words.AsSpan((e * _stride) + _at[k]));
            }
        }

        Blocks.Return(Entries, old);
    }

    internal override void Accumulate(CanonicalArena arena, int nodeIndex, int start, int count)
    {
        if (_dropped || count <= 0)
        {
            return;
        }

        ReadOnlySpan<int> ids = _sheet.RowIds;
        if (ids.IsEmpty || _sheet.Rows >= WideIndexedSum.Epoch)
        {
            // The sheet numbers no row: its counts went, the column's values hardly repeating, or its kind is none an
            // index keys. Nor does a file of an epoch of rows count, some 34 billion, whose entries' float sums would have
            // to settle.
            Drop();
            return;
        }

        // What Finish refuses already, the values only growing: a number of more values than a few is carried by the other
        // columns' counts and counted by none (Settle), and a column of more values than the object's rows can give
        // RepeatShare each keeps no counts. Their entries would grow for nothing, until the first check: 4 to 8 MiB a column
        // in a job of 100 000 rows of identifiers, which the writer's account, once it counted them, refused under a jobs'
        // budget of 8 MiB (2026-11-16).
        if (_number && _sheet.Distinct > FewValues)
        {
            Settle();
            if (!_dropped)
            {
                Drop();
            }

            return;
        }

        if (_plan.RowBound > 0 && (long)_sheet.Distinct * RepeatShare > _plan.RowBound)
        {
            Drop();
            return;
        }

        // The measures these rows fold: those the plan still carries, the column itself aside.
        try
        {
            Fold(ids, start, count);
        }
        catch (VortexMemoryException)
        {
            // No room for its entries among those of the file's counts, which only grow: it keeps none, and a question of it
            // reads the rows.
            Drop();
        }
    }

    /// <summary>The <paramref name="count"/> rows from the batch's row <paramref name="start"/>, whose values are <paramref name="ids"/>, into their entries.</summary>
    /// <exception cref="VortexMemoryException">The entries find no room: what they hold is to be let go.</exception>
    private void Fold(ReadOnlySpan<int> ids, int start, int count)
    {
        Relayout();

        // The rows' entries, and their rows; then each measure folded over the rows, a loop of its kind, so that a row's
        // words are reached from its entry with no slice of them.
        if (_rowEntries.Length < count)
        {
            int length = Blocks.Grown(count, _rowEntries.Length);
            Blocks.Ensure(Entries, ref _rowEntries, length);
            Blocks.Ensure(Entries, ref _rowIndexes, length);
        }

        Span<int> entries = _rowEntries.AsSpan(0, count);
        Span<int> indexes = _rowIndexes.AsSpan(0, count);
        if (_distinct is not null && _batchEntries.Length < start + count)
        {
            Blocks.Resize(Entries, ref _batchEntries, Blocks.Grown(start + count, _batchEntries.Length));
        }

        Span<int> map = _entryOf;
        for (int i = 0; i < count; i++)
        {
            int id = ids[i];
            int entry;
            if ((uint)id >= (uint)map.Length || (entry = map[id]) < 0)
            {
                entry = NewEntryOf(id);
                map = _entryOf;
            }

            entries[i] = entry * _stride;
            indexes[i] = entry;
            if (_distinct is not null)
            {
                _batchEntries[start + i] = entry;
            }
        }

        ref long words = ref _words.GetReference();
        foreach (int at in entries)
        {
            Unsafe.Add(ref words, at)++;
        }

        for (int k = 0; k < _measures.Length; k++)
        {
            MeasureRows held = BatchRows.Measure(_measures[k]);
            if (held.NoValue)
            {
                continue;
            }

            ref long states = ref Unsafe.Add(ref words, _at[k]);
            switch (_kinds[k])
            {
                case MeasureKind.Float:
                    FoldFloats(ref states, entries, held.Splits.AsSpan(start, count), held.Floats.AsSpan(start, count), held.ValidOf(start, count));
                    break;
                case MeasureKind.Signed:
                    FoldSigned(ref states, entries, held.Integers.AsSpan(start, count), held.ValidOf(start, count));
                    break;
                default:
                    FoldUnsigned(ref states, entries, held.Integers.AsSpan(start, count), held.ValidOf(start, count));
                    break;
            }
        }

        if (_sketches is not null)
        {
            if ((long)_sheet.Distinct * _sketches.Length * SketchSize > _plan.ShareOf(SketchBudget) || _sheet.Distinct > SketchLimit)
            {
                ReleaseSketches();
            }
            else
            {
                Sketch(indexes, start);
            }
        }

        if (_entries > _entryLimit)
        {
            LeaveOut();
        }

        if (!_settled && _sheet.Rows - _sheet.Nulls >= FirstCheck)
        {
            Settle();
        }
    }

    /// <summary>
    /// The most values the column holds while its entries keep registers: <see cref="AttachCeiling"/>, and for an object of
    /// known rows the most values that can hold <see cref="AttachRows"/> rows each. Past it, the end of the object would
    /// keep none (<see cref="Finish"/>), whatever rows come, since the values only grow and the rows are bounded.
    /// </summary>
    internal int AttachLimit => _plan.RowBound > 0 ? (int)Math.Min(AttachCeiling, _plan.RowBound / AttachRows) : AttachCeiling;

    /// <summary>
    /// The most values the column holds while its entries build sketches, for an object of known rows: the most values that
    /// can hold <see cref="SketchRows"/> rows each. Past it, the end of the object would keep none.
    /// </summary>
    private long SketchLimit => _plan.RowBound > 0 ? _plan.RowBound / SketchRows : long.MaxValue;

    /// <summary>The bytes of the blocks the column holds for its entries' registers, every wide column's.</summary>
    internal long RegisterBytes
    {
        get
        {
            long bytes = 0;
            foreach (BlockOwner? block in _distinct ?? [])
            {
                bytes += block?.Length ?? 0;
            }

            return bytes;
        }
    }

    /// <summary>Whether the column still builds sketches of its measures.</summary>
    internal bool Sketches => _sketches is not null;

    /// <summary>
    /// Raises, for each of the batch's <paramref name="rows"/>, the register its wide columns' hashes call for in its entry's
    /// registers of each: once the whole batch is in, every column's sheet having hashed its rows.
    /// </summary>
    internal void Attach(int rows)
    {
        if (_distinct is not { } distinct || _dropped)
        {
            return;
        }

        if (_sheet.Distinct > AttachLimit || !_sheet.Counting || PassesShare(distinct.Length))
        {
            ReleaseRegisters();
            return;
        }

        for (int w = 0; w < distinct.Length; w++)
        {
            WideColumn wide = _plan.Wide[w];

            // The batch's hashes of the wide column's rows, while its sheet still counts: past it, its counts went.
            ReadOnlySpan<ulong> hashes = wide.Sheet.Counting ? BatchRows.RowHashes(w) : default;
            if (!wide.Live || wide.Field == _field)
            {
                Release(ref distinct[w]);
                continue;
            }

            if (hashes.Length < rows)
            {
                // The wide column's sheet gave its hashes up: its counts went.
                wide.Live = false;
                Release(ref distinct[w]);
                continue;
            }

            Span<byte> registers;
            try
            {
                registers = Registers(ref distinct[w], _entries, _spare);
            }
            catch (VortexMemoryException)
            {
                // As its sketches (Sketch).
                ReleaseRegisters();
                return;
            }

            for (int row = 0; row < rows; row++)
            {
                ulong hash = hashes[row];
                if (hash == 0)
                {
                    continue;
                }

                ref byte rank = ref registers[(_batchEntries[row] * ColumnSheet.Registers) + HyperLogLog.Register(hash, ColumnSheet.Precision)];
                rank = Math.Max(rank, HyperLogLog.Rank(hash, ColumnSheet.Precision));
            }
        }
    }

    /// <summary>
    /// Whether the registers of <paramref name="wide"/> wide columns pass what a column of a wide table may take: each column of few
    /// values holds as many for each column of many.
    /// </summary>
    private bool PassesShare(int wide) =>
        _plan.Columns > CountsPlan.WholeColumns && (long)_entries * ColumnSheet.Registers * wide > _plan.ShareOf(SketchBudget);

    /// <summary>
    /// The registers of <paramref name="entries"/> entries in <paramref name="block"/>, a block of the shared pool grown
    /// twice over when they pass it, the registers past those it held zeroed: a column's registers were an array an entry,
    /// a sixth of what a consolidation allocated, and its block goes back to the pool for the next object's.
    /// </summary>
    private static Span<byte> Registers(ref BlockOwner? block, int entries, MemoryAccount account)
    {
        int bytes = checked(entries * ColumnSheet.Registers);
        if (block is null || block.Length < bytes)
        {
            int held = block?.Length ?? 0;
            BlockOwner grown = account.Rent(Math.Max(bytes, Math.Max(16 * ColumnSheet.Registers, 2 * held)), 64);
            Span<byte> into = grown.WritableSpan;
            if (block is not null)
            {
                block.WritableSpan.CopyTo(into);
                block.Release();
            }

            into[held..].Clear();
            block = grown;
        }

        return block.WritableSpan;
    }

    /// <summary>Gives a column's registers back to the pool.</summary>
    private static void Release(ref BlockOwner? block)
    {
        if (block is not null)
        {
            block.Release();
            block = null;
        }
    }

    /// <summary>Gives every column's registers back to the pool, and keeps none: the counts carry no wide column's.</summary>
    private void ReleaseRegisters()
    {
        if (_distinct is { } distinct)
        {
            for (int w = 0; w < distinct.Length; w++)
            {
                Release(ref distinct[w]);
            }
        }

        _distinct = null;
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        ReleaseRegisters();
        ReleaseSketches();
        ReleaseEntries();
        base.Dispose();
    }

    /// <summary>Gives the entries' blocks and the rows' back to the pool, and keeps none: the counts hold no entry.</summary>
    private void ReleaseEntries()
    {
        Blocks.Return(Entries, _entryValue);
        Blocks.Return(Entries, _entryOf);
        Blocks.Return(Entries, _rowEntries);
        Blocks.Return(Entries, _rowIndexes);
        Blocks.Return(Entries, _batchEntries);
        Blocks.Return(Entries, _words);
        _entries = 0;
        _entryValue = default;
        _words = default;
        _entryOf = default;
        _rowEntries = default;
        _rowIndexes = default;
        _batchEntries = default;
        _nullEntry = -1;
        _otherEntry = -1;
    }

    /// <summary>Gives every measure's sketches back, their arrays to the pool, and keeps none.</summary>
    private void ReleaseSketches()
    {
        if (_sketches is { } sketches)
        {
            _sketches = null;
            _plan.Sketching(starts: false);
            foreach (EntrySketches held in sketches)
            {
                held.Dispose();
            }
        }
    }

    /// <summary>
    /// Adds the rows' values of each measure to the sketch of their entry, from the batch's row <paramref name="start"/>. Short of
    /// room for one, the column keeps none: they grow with what the rows hold, and nothing of the object gives any back before its
    /// end. A question of quantiles then reads the rows.
    /// </summary>
    private void Sketch(ReadOnlySpan<int> indexes, int start)
    {
        try
        {
            for (int k = 0; k < _measures.Length; k++)
            {
                MeasureRows held = BatchRows.Measure(_measures[k]);
                if (!held.NoValue)
                {
                    _sketches![k].Add(_entries, indexes, held.Buckets.AsSpan(start, indexes.Length));
                }
            }
        }
        catch (VortexMemoryException)
        {
            ReleaseSketches();
        }
    }

    /// <summary>The encoded sketch of measure <paramref name="k"/> over entry <paramref name="entry"/>, once sealed; null for none.</summary>
    private byte[]? SketchBytes(int k, int entry) => _sketches?[k].Encoded(entry);

    /// <summary>The batch being fed's measures and hashes, which the writer hands the builder before it feeds it.</summary>
    private CountedRows BatchRows => Counted ?? throw new InvalidOperationException("The counts were fed a batch without its counted rows.");

    /// <summary>
    /// Folds the rows' floats into the states that start at <paramref name="states"/> past each row's entry: the values,
    /// the exact sum from the parts each value was split into once, the least and the greatest, a NaN's aside.
    /// </summary>
    internal static void FoldFloats(ref long states, ReadOnlySpan<int> entries, ReadOnlySpan<IndexedSum.Split> splits, ReadOnlySpan<double> floats, ReadOnlySpan<byte> valid)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (!valid.IsEmpty && valid[i] == 0)
            {
                continue;
            }

            ref long state = ref Unsafe.Add(ref states, entries[i]);
            Unsafe.Add(ref state, MeasureLayout.Values)++;

            // The sum inside the wide one, whose high part stays nought below an epoch of values, which no entry of a file
            // that keeps counts reaches. The extremes start at the infinities, past which a NaN never compares.
            Unsafe.As<long, WideIndexedSum>(ref Unsafe.Add(ref state, MeasureLayout.Sum)).Sum.Add(in splits[i]);
            double value = floats[i];
            ref long least = ref Unsafe.Add(ref state, MeasureLayout.FloatLeast);
            ref long greatest = ref Unsafe.Add(ref state, MeasureLayout.FloatGreatest);
            if (value < BitConverter.Int64BitsToDouble(least))
            {
                least = BitConverter.DoubleToInt64Bits(value);
            }

            if (value > BitConverter.Int64BitsToDouble(greatest))
            {
                greatest = BitConverter.DoubleToInt64Bits(value);
            }
        }
    }

    /// <summary>Folds the rows' signed integers into the states that start at <paramref name="states"/> past each row's entry.</summary>
    internal static void FoldSigned(ref long states, ReadOnlySpan<int> entries, ReadOnlySpan<long> integers, ReadOnlySpan<byte> valid)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (!valid.IsEmpty && valid[i] == 0)
            {
                continue;
            }

            ref long state = ref Unsafe.Add(ref states, entries[i]);
            long value = integers[i];
            Unsafe.Add(ref state, MeasureLayout.Values)++;
            ref long low = ref Unsafe.Add(ref state, MeasureLayout.Sum);
            ulong before = (ulong)low;
            ulong after = before + (ulong)value;
            low = (long)after;
            Unsafe.Add(ref state, MeasureLayout.Sum + 1) += (value >> 63) + (after < before ? 1 : 0);
            ref long least = ref Unsafe.Add(ref state, MeasureLayout.IntegerLeast);
            ref long greatest = ref Unsafe.Add(ref state, MeasureLayout.IntegerGreatest);
            least = Math.Min(least, value);
            greatest = Math.Max(greatest, value);
        }
    }

    /// <summary>Folds the rows' unsigned integers, as their bits, into the states that start at <paramref name="states"/> past each row's entry.</summary>
    internal static void FoldUnsigned(ref long states, ReadOnlySpan<int> entries, ReadOnlySpan<long> integers, ReadOnlySpan<byte> valid)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            if (!valid.IsEmpty && valid[i] == 0)
            {
                continue;
            }

            ref long state = ref Unsafe.Add(ref states, entries[i]);
            ulong value = (ulong)integers[i];
            Unsafe.Add(ref state, MeasureLayout.Values)++;
            ref long low = ref Unsafe.Add(ref state, MeasureLayout.Sum);
            ulong before = (ulong)low;
            ulong after = before + value;
            low = (long)after;
            Unsafe.Add(ref state, MeasureLayout.Sum + 1) += after < before ? 1 : 0;
            ref long least = ref Unsafe.Add(ref state, MeasureLayout.IntegerLeast);
            ref long greatest = ref Unsafe.Add(ref state, MeasureLayout.IntegerGreatest);
            least = (long)Math.Min((ulong)least, value);
            greatest = (long)Math.Max((ulong)greatest, value);
        }
    }

    /// <summary>
    /// Folds the rows' integers, those <paramref name="valid"/> keeps (every one when it is empty), into the one state that
    /// starts at <paramref name="state"/>, signed or as their bits: as <see cref="FoldSigned"/> and <see cref="FoldUnsigned"/>
    /// fold them into the state of every row's entry, the count, the sum and the extremes kept in registers, where a fold
    /// into one entry stored and read them back at every row.
    /// </summary>
    internal static void Reduce(ref long state, ReadOnlySpan<long> integers, ReadOnlySpan<byte> valid, bool signed)
    {
        long values = 0;
        ulong low = 0;
        long high = 0;
        long least = Unsafe.Add(ref state, MeasureLayout.IntegerLeast);
        long greatest = Unsafe.Add(ref state, MeasureLayout.IntegerGreatest);

        // A null row adds nothing, and stands for the bound each extreme starts at: no branch a row.
        long lowest = signed ? long.MaxValue : -1;
        long highest = signed ? long.MinValue : 0;
        int i = 0;
        if (System.Runtime.Intrinsics.X86.Avx2.IsSupported && integers.Length >= 8)
        {
            i = ReduceVectors(integers, valid, signed, ref values, ref low, ref high, ref least, ref greatest);
        }

        for (; i < integers.Length; i++)
        {
            long keep = valid.IsEmpty ? -1 : -(long)valid[i];
            long value = integers[i] & keep;
            values -= keep;
            ulong after = low + (ulong)value;
            high += (signed ? value >> 63 : 0) + (after < low ? 1 : 0);
            low = after;
            long small = value | (lowest & ~keep);
            long large = value | (highest & ~keep);
            if (signed)
            {
                least = Math.Min(least, small);
                greatest = Math.Max(greatest, large);
            }
            else
            {
                least = (long)Math.Min((ulong)least, (ulong)small);
                greatest = (long)Math.Max((ulong)greatest, (ulong)large);
            }
        }

        Unsafe.Add(ref state, MeasureLayout.Values) += values;
        ref long held = ref Unsafe.Add(ref state, MeasureLayout.Sum);
        ulong before = (ulong)held;
        ulong sum = before + low;
        held = (long)sum;
        Unsafe.Add(ref state, MeasureLayout.Sum + 1) += high + (sum < before ? 1 : 0);
        Unsafe.Add(ref state, MeasureLayout.IntegerLeast) = least;
        Unsafe.Add(ref state, MeasureLayout.IntegerGreatest) = greatest;
    }

    /// <summary>
    /// The whole vectors of four of <see cref="Reduce"/>: each value masked by its row's flag, counted, summed exactly as
    /// its two halves of 32 bits in lanes of 64, the low ones unsigned and the high ones with the value's sign, which no
    /// batch of fewer than 2^31 values overflows; and its extremes, a null row standing for the bound each starts at, an
    /// unsigned value's taken with its top bit turned so that the signed comparisons rank it. How many rows it took.
    /// </summary>
    private static int ReduceVectors(
        ReadOnlySpan<long> integers, ReadOnlySpan<byte> valid, bool signed, ref long values, ref ulong low, ref long high, ref long least, ref long greatest)
    {
        ref long first = ref MemoryMarshal.GetReference(integers);
        ref byte flags = ref MemoryMarshal.GetReference(valid);
        Vector256<long> flip = signed ? Vector256<long>.Zero : Vector256.Create(long.MinValue);
        Vector256<long> lowest = Vector256.Create(signed ? long.MaxValue : -1);
        Vector256<long> highest = Vector256.Create(signed ? long.MinValue : 0);
        Vector256<long> lows = Vector256<long>.Zero;
        Vector256<long> highs = Vector256<long>.Zero;
        Vector256<long> counted = Vector256<long>.Zero;
        Vector256<long> small = Vector256.Create(least) ^ flip;
        Vector256<long> large = Vector256.Create(greatest) ^ flip;
        Vector256<long> halfMask = Vector256.Create(0xFFFF_FFFFL);
        Vector256<long> halfSign = Vector256.Create(0x8000_0000L);
        int i = 0;
        for (; i <= integers.Length - 4; i += 4)
        {
            Vector256<long> keep = valid.IsEmpty
                ? Vector256<long>.AllBitsSet
                : Vector256<long>.Zero - System.Runtime.Intrinsics.X86.Avx2.ConvertToVector256Int64(
                    Vector128.CreateScalarUnsafe(Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref flags, i))).AsByte());
            Vector256<long> value = Vector256.LoadUnsafe(ref first, (nuint)i) & keep;
            counted -= keep;
            lows += value & halfMask;
            Vector256<long> top = (value.AsUInt64() >>> 32).AsInt64();
            highs += signed ? (top ^ halfSign) - halfSign : top;
            small = Vector256.Min(small, (value | Vector256.AndNot(lowest, keep)) ^ flip);
            large = Vector256.Max(large, (value | Vector256.AndNot(highest, keep)) ^ flip);
        }

        values += Vector256.Sum(counted);
        Int128 total = ((Int128)Vector256.Sum(highs) << 32) + (ulong)Vector256.Sum(lows);
        ulong after = low + (ulong)total;
        high += (long)(total >> 64) + (after < low ? 1 : 0);
        low = after;
        for (int lane = 0; lane < 4; lane++)
        {
            least = Math.Min(least ^ (signed ? 0 : long.MinValue), small.GetElement(lane)) ^ (signed ? 0 : long.MinValue);
            greatest = Math.Max(greatest ^ (signed ? 0 : long.MinValue), large.GetElement(lane)) ^ (signed ? 0 : long.MinValue);
        }

        return i;
    }

    internal override void CloseBlock()
    {
    }

    /// <summary>
    /// Settles whether a number column is counted or carried: of at most <see cref="FewValues"/> values, counted, and
    /// carried by no other column's counts from then on; of more, carried, and not counted.
    /// </summary>
    internal void Settle()
    {
        if (_settled)
        {
            return;
        }

        _settled = true;
        if (!_dropped && _sheet.Counting && _sheet.Distinct <= FewValues)
        {
            _plan.Measures[_self].Live = false;
            return;
        }

        Drop();
    }

    /// <summary>
    /// What the counts and their sketches weigh in the object, reckoned from the entries alone, before either is ordered: the words
    /// of the records, and about a kibibyte a sketch and the registers of each wide column, where the end of the object keeps them
    /// (<see cref="Finish"/>). 0 for what is not kept.
    /// </summary>
    internal (long Counts, long Sketches) Weigh()
    {
        if (_dropped || !_sheet.Counting)
        {
            return (0, 0);
        }

        long rows = _sheet.Rows - _sheet.Nulls;
        long sketches = _sketches is not null && rows >= (long)SketchRows * _sheet.Distinct ? (long)_measures.Length * SketchSize : 0;
        long registers = 0;
        for (int w = 0; _distinct is not null && rows >= (long)AttachRows * _sheet.Distinct && w < _distinct.Length; w++)
        {
            registers += _plan.Wide[w].Live && _plan.Wide[w].Field != _field ? ColumnSheet.Registers : 0;
        }

        return ((long)_entries * _stride * sizeof(long), _entries * (sketches + registers));
    }

    /// <summary>The bytes of the blocks its entries and its registers lie in, its sketches aside.</summary>
    internal long HeldBytes =>
        ((long)_entryValue.Capacity * sizeof(int)) + ((long)_entryOf.Capacity * sizeof(int)) + ((long)_words.Capacity * sizeof(long)) + ((long)_rowEntries.Capacity * sizeof(int))
        + ((long)_rowIndexes.Capacity * sizeof(int)) + ((long)_batchEntries.Capacity * sizeof(int)) + RegisterBytes;

    /// <summary>The object keeps the counts without their sketches; without <paramref name="counts"/>, neither.</summary>
    internal void Leave(bool counts)
    {
        ReleaseRegisters();
        ReleaseSketches();
        if (!counts)
        {
            Drop();
        }
    }

    /// <summary>
    /// The counts' bytes and their sketches', once every row is in and every number settled, the sketches null when the
    /// column keeps none, the fields of the measures their records carry, and whether a budget left values out; null for a
    /// column that keeps no counts.
    /// </summary>
    /// <exception cref="VortexMemoryException">The writer's account refuses what the counts are ordered in.</exception>
    internal (byte[] Counts, byte[]? Sketches, int[] Measures, bool LeavesOut)? Finish()
    {
        // The arrays the counts are ordered in, some 24 bytes a value and an entry, counted in the writer's account while
        // they live.
        long ordering = (Math.Max((long)_sheet.Distinct, _entries) * FinishBytesPerValue) + ((long)_entries * sizeof(int));
        if (!_account.TryTake(ordering))
        {
            throw _account.Refused(ordering);
        }

        try
        {
            return FinishCore();
        }
        finally
        {
            _account.Give(ordering);
        }
    }

    /// <summary>The bytes <see cref="Finish"/> orders a value in: its number, its key's reference, its group and its start.</summary>
    private const int FinishBytesPerValue = 24;

    private (byte[] Counts, byte[]? Sketches, int[] Measures, bool LeavesOut)? FinishCore()
    {
        long valid = _sheet.Rows - _sheet.Nulls;
        int distinct = _sheet.Distinct;
        if (_dropped || !_sheet.Counting || distinct == 0 || distinct * (long)RepeatShare > valid
            || (_number && distinct > FewValues))
        {
            return null;
        }

        // A value whose bytes the sheet could not keep is left out with the others.
        byte[]?[] values = _sheet.ValuesByNumber();
        bool more = false;
        for (int id = 0; id < values.Length; id++)
        {
            if (values[id] is null && !IsLeftOut(id))
            {
                if (_leftOut is not { } held || held.Length < values.Length)
                {
                    bool[] grown = new bool[values.Length];
                    _leftOut?.CopyTo(grown, 0);
                    _leftOut = grown;
                }

                _leftOut[id] = more = true;
            }
        }

        if (more)
        {
            try
            {
                Merge();
            }
            catch (VortexMemoryException)
            {
                // No room for the entries merged beside those they come from, as for the entries themselves (Accumulate).
                Drop();
                return null;
            }
        }

        // The measures the records hold that the plan still carries, by their place in the records.
        List<int> carried = [];
        for (int k = 0; k < _measures.Length; k++)
        {
            if (_plan.Measures[_measures[k]].Live)
            {
                carried.Add(k);
            }
        }

        int[] fields = new int[carried.Count];
        MeasureKind[] kinds = new MeasureKind[carried.Count];
        for (int i = 0; i < carried.Count; i++)
        {
            (fields[i], kinds[i]) = (_plan.Measures[_measures[carried[i]]].Field, _kinds[carried[i]]);
        }

        // The entries in the counts' order: the nulls, the values left out, then the values by their bytes.
        int[] order = EntryOrder(values);

        int width = StateWords.Count(kinds);
        long[] words = new long[_entries * width];

        // The sketches and the registers, kept where the values hold enough rows each to pay for them.
        byte[]?[]? sketchBytes = _sketches is null || valid < (long)SketchRows * distinct ? null : new byte[]?[_entries * carried.Count];
        for (int c = 0; sketchBytes is not null && c < carried.Count; c++)
        {
            _sketches![carried[c]].Seal(_entries, _account);
        }

        // The wide columns whose distinct values every entry keeps.
        _plan.SettleWide(end: true);
        List<int> attached = [];
        for (int w = 0; _distinct is not null && valid >= (long)AttachRows * distinct && w < _distinct.Length; w++)
        {
            if (_plan.Wide[w].Live && _plan.Wide[w].Field != _field)
            {
                attached.Add(w);
            }
        }

        byte[]?[]? registers = attached.Count > 0 ? new byte[]?[_entries * attached.Count] : null;
        List<CountGroup> groups = [];
        for (int i = 0; i < order.Length; i++)
        {
            int entry = order[i];
            ReadOnlySpan<long> record = _words.AsSpan(entry * _stride, _stride);
            Span<long> state = words.AsSpan(i * width, width);
            state[0] = record[0];
            int at = 1;
            for (int a = 0; registers is not null && a < attached.Count; a++)
            {
                BlockOwner? held = _distinct![attached[a]];
                ReadOnlySpan<byte> ranks = held is not null && (long)(entry + 1) * ColumnSheet.Registers <= held.Length
                    ? held.WritableSpan.Slice(entry * ColumnSheet.Registers, ColumnSheet.Registers)
                    : default;
                registers[(i * attached.Count) + a] = ranks.IndexOfAnyExcept((byte)0) >= 0 ? HyperLogLog.Encode(ranks) : null;
            }

            for (int c = 0; c < carried.Count; c++)
            {
                if (sketchBytes is not null)
                {
                    sketchBytes[(i * carried.Count) + c] = SketchBytes(carried[c], entry);
                }

                int length = MeasureLayout.Words(kinds[c] == MeasureKind.Float);
                Span<long> into = state.Slice(at, length);
                record.Slice(_at[carried[c]], length).CopyTo(into);
                CloseState(into, kinds[c]);
                at += length;
            }

            // An entry a group: a value's rows, its nulls' or its values left out's, over the object.
            int value = _entryValue[entry];
            groups.Add(new CountGroup(
                value switch { NullValue => CountedValue.Null, OtherValues => CountedValue.Others, _ => CountedValue.Value },
                value >= 0 ? values[value] : null,
                i,
                1));
        }

        // The sketches, a region of their own beside the counts, when there is a measure to sketch or a column attached.
        bool sketched = sketchBytes is { Length: > 0 };
        ColumnCounts counts = new ColumnCounts(fields, kinds, [.. groups], words)
        {
            Sketched = sketched,
            AttachedFields = [.. attached.Select(w => _plan.Wide[w].Field)],
        };
        return (counts.ToBytes(), sketched || registers is not null
            ? new ColumnSketches(_entries, carried.Count, sketched ? sketchBytes : null, attached.Count, registers).ToBytes()
            : null, fields, _otherEntry >= 0);
    }

    /// <summary>
    /// The entries in the counts' order: the nulls, the values left out, then the values by their bytes. The values are
    /// sorted once, and the entries placed by their value's rank, in one pass.
    /// </summary>
    private int[] EntryOrder(byte[]?[] values)
    {
        // Each value's rank among those that hold an entry, in the order of their bytes; the nulls 0, the values left out 1.
        bool[] held = new bool[values.Length];
        int distinct = 0;
        for (int e = 0; e < _entries; e++)
        {
            if (_entryValue[e] >= 0 && !held[_entryValue[e]])
            {
                held[_entryValue[e]] = true;
                distinct++;
            }
        }

        int[] ids = new int[distinct];
        byte[][] keys = new byte[distinct][];
        for (int id = 0, next = 0; id < held.Length; id++)
        {
            if (held[id])
            {
                (ids[next], keys[next]) = (id, values[id]!);
                next++;
            }
        }

        Array.Sort(keys, ids, Comparer<byte[]>.Create(static (left, right) => left.AsSpan().SequenceCompareTo(right)));
        int[] group = new int[values.Length];
        for (int rank = 0; rank < ids.Length; rank++)
        {
            group[ids[rank]] = rank + 2;
        }

        // The entries by group, counted then placed: one a group.
        int[] starts = new int[distinct + 3];
        for (int e = 0; e < _entries; e++)
        {
            starts[GroupOf(e, group) + 1]++;
        }

        for (int g = 1; g < starts.Length; g++)
        {
            starts[g] += starts[g - 1];
        }

        int[] order = new int[_entries];
        for (int e = 0; e < _entries; e++)
        {
            order[starts[GroupOf(e, group)]++] = e;
        }

        return order;
    }

    /// <summary>Entry <paramref name="entry"/>'s group: 0 for the nulls, 1 for the values left out, its value's rank plus two otherwise.</summary>
    private int GroupOf(int entry, int[] group) => _entryValue[entry] switch
    {
        NullValue => 0,
        OtherValues => 1,
        int value => group[value],
    };

    /// <summary>The entry of value <paramref name="id"/>, -1 for a null, which the table of the values' entries lacks.</summary>
    private int NewEntryOf(int id)
    {
        if (id < 0)
        {
            return _nullEntry >= 0 ? _nullEntry : _nullEntry = NewEntry(NullValue);
        }

        if (id >= _entryOf.Length)
        {
            // Room for every value the sheet has numbered, fed the batch first.
            int held = _entryOf.Length;
            Blocks.Grow(Entries, ref _entryOf, Blocks.Grown(Math.Max(id + 1, _sheet.Numbered), held));
            _entryOf.AsSpan(held).Fill(-1);
        }

        Span<int> map = _entryOf;

        if (map[id] >= 0)
        {
            return map[id];
        }

        int entry = IsLeftOut(id)
            ? _otherEntry >= 0 ? _otherEntry : _otherEntry = NewEntry(OtherValues)
            : NewEntry(id);
        map[id] = entry;
        return entry;
    }

    private bool IsLeftOut(int id) => _leftOut is { } leftOut && id < leftOut.Length && leftOut[id];

    /// <summary>A new entry of value <paramref name="value"/>: no row, each measure's extremes at their start.</summary>
    private int NewEntry(int value)
    {
        int entry = _entries++;
        if (entry == _entryValue.Length)
        {
            // Room at once for an entry of every value the sheet has numbered, fed the batch first, and for the nulls' and
            // the values left out's, as far as the entries kept go: the records grew by doubling, copied each time.
            int size = Blocks.Grown(Math.Min(_sheet.Numbered + 2, _entryLimit + 2), entry);
            Blocks.Resize(Entries, ref _entryValue, size);
            Blocks.Resize(Entries, ref _words, size * _stride);
        }

        _entryValue[entry] = value;
        Open(_words.AsSpan(entry * _stride, _stride));
        return entry;
    }

    /// <summary>A record of no row: each measure's extremes at the ends they move from, a float's at the infinities.</summary>
    private void Open(Span<long> record)
    {
        record.Clear();
        for (int k = 0; k < _kinds.Length; k++)
        {
            OpenState(record[_at[k]..], _kinds[k]);
        }
    }

    /// <summary>
    /// Ends a measure's states of <paramref name="kind"/> as <see cref="StateWords"/> holds them: one that met no value
    /// cleared, not at the ends its extremes start from, and a float's extremes that met no number but a NaN, NaN.
    /// </summary>
    internal static void CloseState(Span<long> state, MeasureKind kind)
    {
        bool none = state[MeasureLayout.Values] == 0;
        if (none)
        {
            state.Clear();
        }

        if (kind == MeasureKind.Float && (none
            || (state[MeasureLayout.FloatLeast] == BitConverter.DoubleToInt64Bits(double.PositiveInfinity)
                && state[MeasureLayout.FloatGreatest] == BitConverter.DoubleToInt64Bits(double.NegativeInfinity))))
        {
            state[MeasureLayout.FloatLeast] = BitConverter.DoubleToInt64Bits(double.NaN);
            state[MeasureLayout.FloatGreatest] = BitConverter.DoubleToInt64Bits(double.NaN);
        }
    }

    /// <summary>Starts a measure's states of <paramref name="kind"/>, cleared: its extremes at the ends no value passes.</summary>
    internal static void OpenState(Span<long> state, MeasureKind kind)
    {
        switch (kind)
        {
            case MeasureKind.Float:
                state[MeasureLayout.FloatLeast] = BitConverter.DoubleToInt64Bits(double.PositiveInfinity);
                state[MeasureLayout.FloatGreatest] = BitConverter.DoubleToInt64Bits(double.NegativeInfinity);
                break;
            case MeasureKind.Signed:
                state[MeasureLayout.IntegerLeast] = long.MaxValue;
                state[MeasureLayout.IntegerGreatest] = long.MinValue;
                break;
            default:
                state[MeasureLayout.IntegerLeast] = -1L;
                state[MeasureLayout.IntegerGreatest] = 0L;
                break;
        }
    }

    /// <summary>
    /// Leaves out the values whose rows are fewest so far, until the entries of those kept fill half the budget: their
    /// entries merge into the entry of the values left out.
    /// </summary>
    private void LeaveOut()
    {
        long[] totals = new long[_sheet.Numbered];
        int[] entriesOf = new int[totals.Length];
        for (int e = 0; e < _entries; e++)
        {
            if (_entryValue[e] >= 0)
            {
                totals[_entryValue[e]] += _words[e * _stride];
                entriesOf[_entryValue[e]]++;
            }
        }

        int[] ids = new int[totals.Length];
        for (int id = 0; id < ids.Length; id++)
        {
            ids[id] = id;
        }

        Array.Sort(ids, (left, right) => totals[right] != totals[left] ? totals[right].CompareTo(totals[left]) : left.CompareTo(right));
        bool[] leftOut = new bool[ids.Length];
        _leftOut?.AsSpan(0, Math.Min(_leftOut.Length, leftOut.Length)).CopyTo(leftOut);
        long kept = 0;
        foreach (int id in ids)
        {
            if (leftOut[id] || entriesOf[id] == 0)
            {
                continue;
            }

            if (kept + entriesOf[id] > _entryLimit / 2)
            {
                leftOut[id] = true;
                continue;
            }

            kept += entriesOf[id];
        }

        _leftOut = leftOut;
        Merge();
    }

    /// <summary>Merges the entries of every value left out into the entry of the values left out, and renumbers the entries.</summary>
    private void Merge()
    {
        // Entries renumbered, the registers would follow them; a column of at most AttachCeiling values reaches the budget
        // only with the values left out, and lets them go.
        ReleaseRegisters();

        int total = _entries;
        Block<int> values = _entryValue;
        Block<long> words = _words;

        // The entry each entry moves onto, for its sketches to follow once the entries have moved. Each block counted in the
        // writer's account, and those rented given back when the account refuses the next.
        Block<int> to = Blocks.Rent<int>(Entries, Math.Max(total, 1));
        Block<int> entryValue = default;
        try
        {
            entryValue = Blocks.Rent<int>(Entries, values.Length);
            _words = Blocks.Rent<long>(Entries, words.Length);
        }
        catch (VortexMemoryException)
        {
            Blocks.Return(Entries, entryValue);
            Blocks.Return(Entries, to);
            throw;
        }

        _entryValue = entryValue;
        _entries = 0;
        _entryOf.AsSpan().Fill(-1);
        _nullEntry = -1;
        _otherEntry = -1;

        // Every entry again, in its order, a value left out's into the entry of the values left out.
        for (int e = 0; e < total; e++)
        {
            int value = values[e];
            ReadOnlySpan<long> record = words.AsSpan(e * _stride, _stride);
            if (value >= 0 && !IsLeftOut(value))
            {
                int entry = to[e] = NewEntry(value);
                _entryOf[value] = entry;
                record.CopyTo(_words.AsSpan(entry * _stride, _stride));
                continue;
            }

            if (value == NullValue)
            {
                int entry = to[e] = _nullEntry = NewEntry(NullValue);
                record.CopyTo(_words.AsSpan(entry * _stride, _stride));
                continue;
            }

            int into = to[e] = _otherEntry >= 0 ? _otherEntry : _otherEntry = NewEntry(OtherValues);
            StateWords.Merge(_words.AsSpan(into * _stride, _stride), record, _kinds);
        }

        foreach (EntrySketches sketches in _sketches ?? [])
        {
            sketches.Remap(to.AsSpan(0, total));
        }

        Blocks.Return(Entries, to);
        Blocks.Return(Entries, values);
        Blocks.Return(Entries, words);
    }

    private void Drop()
    {
        _dropped = true;
        ReleaseRegisters();
        ReleaseSketches();
        ReleaseEntries();
    }
}
