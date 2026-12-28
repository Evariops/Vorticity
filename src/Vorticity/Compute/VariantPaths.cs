using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Types;
using Vorticity.Types.Variants;

namespace Vorticity.Compute;

/// <summary>One step of a path into a variant: a whole key of an object, or an index of an array.</summary>
internal readonly struct VariantStep
{
    private VariantStep(string? key, byte[]? keyUtf8, int index)
    {
        Key = key;
        KeyUtf8 = keyUtf8;
        Index = index;
    }

    /// <summary>The key, dots included; null for an index.</summary>
    internal string? Key { get; }

    /// <summary>The key's UTF-8 bytes, encoded once.</summary>
    internal byte[]? KeyUtf8 { get; }

    /// <summary>The index of an array's element; meaningless for a key.</summary>
    internal int Index { get; }

    internal bool IsKey => Key is not null;

    internal static VariantStep Of(string key) => new(key ?? throw new ArgumentNullException(nameof(key)), Encoding.UTF8.GetBytes(key), -1);

    internal static VariantStep Of(int index) =>
        index >= 0 ? new(null, null, index) : throw new ArgumentOutOfRangeException(nameof(index), index, "An array's index is not negative.");

    /// <summary>The step as a path's text writes it: the key quoted whole, the index as a number.</summary>
    public override string ToString() => IsKey ? "[" + Quoted(Key!) + "]" : "[" + Index.ToString(System.Globalization.CultureInfo.InvariantCulture) + "]";

    /// <summary>A key between single quotes, a quote in it doubled, as the filter grammar quotes text.</summary>
    internal static string Quoted(string key) => "'" + key.Replace("'", "''", StringComparison.Ordinal) + "'";
}

/// <summary>What a path's value is read as.</summary>
internal enum VariantRead : byte
{
    /// <summary>An integer of any width, as stored.</summary>
    AsInt64,

    /// <summary>A float or a double, as stored.</summary>
    AsDouble,

    /// <summary>A string, as stored.</summary>
    AsString,

    /// <summary>A boolean, as stored.</summary>
    AsBool,

    /// <summary>A timestamp in UTC, as stored, in microseconds.</summary>
    AsTimestamp,

    /// <summary>Any number, a boolean or text converted to an integer.</summary>
    ToInt64,

    /// <summary>Any number, a boolean or text converted to a double.</summary>
    ToDouble,

    /// <summary>Whether the path is present: true or false, never null.</summary>
    Has,
}

/// <summary>The key of a variant column whose typed column a pushed predicate reads, and the class it reads it as.</summary>
internal sealed record PushedVariantKey(string Key, VariantRead Read);

/// <summary>
/// A path into a variant column read as a typed column: its keys and indices from the column's
/// value, and the type class it is read as. Its values are null where the path is absent, the
/// column's row is null, or the value is of another class.
/// </summary>
/// <remarks>
/// <para>
/// A field of the scan whose segments are the variant column's, so that the scan reads the column,
/// and whose values <see cref="FilterEvaluator.Resolve"/> extracts from it, a batch at a time. The
/// filters over it are fenced (<see cref="VariantFilterExpr"/>): no statistic of the variant column
/// describes a path's values, so nothing prunes on them.
/// </para>
/// <para>
/// The extraction parses no row it does not walk: the keys are looked up once per run of rows of
/// the same metadata, an object's field is found by halves when its dictionary is sorted, and a
/// string is a view of the variant's own bytes. A batch allocates its output and nothing else.
/// </para>
/// </remarks>
internal sealed class VariantFieldExpr : FieldExpr
{
    /// <summary>The arena of the extracted columns' dtypes, built once.</summary>
    private static readonly DTypeArena Types = new();

    private static readonly DType Int64Type = Types.Primitive(PType.I64, Nullability.Nullable);
    private static readonly DType DoubleType = Types.Primitive(PType.F64, Nullability.Nullable);
    private static readonly DType StringType = Types.Utf8(Nullability.Nullable);
    private static readonly DType BoolType = Types.Bool(Nullability.Nullable);
    private static readonly DType PresentType = Types.Bool(Nullability.NonNullable);
    private static readonly DType BitmapType = Types.Bool(Nullability.NonNullable);
    private static readonly DType TimestampType = VortexTypes.ToDType(Timestamps, Types);

    internal VariantFieldExpr(FieldExpr column, VariantStep[] steps, VariantRead read)
        : base(column.Segments ?? column.Path.Split('.'))
    {
        Column = column;
        Steps = steps;
        Read = read;
        Text = $"{column.Path}{string.Concat(steps)}.{read}()";
        TextUtf8 = Encoding.UTF8.GetBytes(Text);
    }

    /// <summary>The type a timestamp read is, a nullable instant in UTC microseconds.</summary>
    internal static VortexType Timestamps => VortexType.Timestamp(TimeUnit.Microseconds, "UTC").Nullable;

    /// <summary>The variant column.</summary>
    internal FieldExpr Column { get; }

    internal VariantStep[] Steps { get; }

    internal VariantRead Read { get; }

    /// <summary>
    /// The path as a plan writes it: its column, its keys quoted whole, and what it is read as. A batch of states
    /// carries the path's values under this name (see <see cref="FilterEvaluator"/>).
    /// </summary>
    internal string Text { get; }

    /// <summary>The UTF-8 bytes of <see cref="Text"/>, encoded once.</summary>
    internal byte[] TextUtf8 { get; }

    /// <summary>
    /// The class a synopsis counts the values this path reads in, when it reads one top-level key of a top-level
    /// column, strictly; null otherwise. <c>AsDouble</c> reads floats too, which the double class leaves out, so a
    /// path of doubles answers it only in an object that holds no float there.
    /// </summary>
    internal VariantClass? CountedClass =>
        Steps is [{ IsKey: true }] && Column is ColumnFieldExpr && !Column.Path.Contains('.', StringComparison.Ordinal)
            ? Read switch
            {
                VariantRead.AsInt64 => VariantClass.Integer,
                VariantRead.AsDouble => VariantClass.Double,
                VariantRead.AsString => VariantClass.String,
                VariantRead.AsBool => VariantClass.Boolean,
                _ => null,
            }
            : null;

    /// <remarks>Made once: the expression does not change, and each zone's decision asked it again.</remarks>
    internal override string Key => _key ??= $"{Column.Key}{string.Concat(Steps)}.{Read}()";

    private string? _key;

    /// <summary>What separates the keys of a nested path in the name its indexes take (<see cref="KeyName"/>).</summary>
    internal const char NestedKeys = '\u001f';

    /// <summary>
    /// The name the indexes of the shredded path take in a file: its one key, or the keys it steps through joined by
    /// <see cref="NestedKeys"/>, as <c>http</c> then <c>method</c>; null for a path that steps through a list or a key that
    /// holds the separator.
    /// </summary>
    internal string? KeyName => KeyNameOf(Steps);

    /// <summary>The name <see cref="KeyName"/> gives the keys <paramref name="steps"/> step through; null for an index step or a key holding the separator.</summary>
    internal static string? KeyNameOf(ReadOnlySpan<VariantStep> steps)
    {
        if (steps.IsEmpty)
        {
            return null;
        }

        foreach (VariantStep step in steps)
        {
            if (!step.IsKey || step.Key!.Contains(NestedKeys, StringComparison.Ordinal))
            {
                return null;
            }
        }

        return steps.Length == 1 ? steps[0].Key : string.Join(NestedKeys, Array.ConvertAll(steps.ToArray(), static step => step.Key!));
    }

    /// <summary>The steps of the keys a name <see cref="KeyName"/> gave joins.</summary>
    internal static VariantStep[] StepsOf(string name) => Array.ConvertAll(name.Split(NestedKeys), VariantStep.Of);

    /// <summary>The type the values are read as.</summary>
    internal static VortexType TypeOf(VariantRead read) => read switch
    {
        VariantRead.AsInt64 or VariantRead.ToInt64 => VortexType.Int64.Nullable,
        VariantRead.AsDouble or VariantRead.ToDouble => VortexType.Float64.Nullable,
        VariantRead.AsString => VortexType.Utf8.Nullable,
        VariantRead.AsBool => VortexType.Bool.Nullable,
        VariantRead.AsTimestamp => Timestamps,
        _ => VortexType.Bool,
    };

    /// <summary>The same path over another reference to the column: its name in an object of a dataset.</summary>
    internal VariantFieldExpr Over(FieldExpr column) => new(column, Steps, Read);

    /// <summary>The path's values over the variant column's node, a node of their type in the same arena.</summary>
    /// <exception cref="VortexFormatException">The node is not a variant's, or a row is malformed.</exception>
    internal int Apply(CanonicalArena arena, int node)
    {
        CanonicalNode variant = arena.GetNode(node);
        if (variant.Kind == CanonicalKind.Struct && variant.FieldCount == 3)
        {
            return ApplyKeyed(arena, variant);
        }

        if (variant.Kind != CanonicalKind.Struct || variant.FieldCount != 2)
        {
            throw new VortexFormatException($"'{Column.Path}' decoded as {variant.Kind}, not as a variant's struct of its metadata and its value.");
        }

        int rows = variant.Length;
        int metadataIndex = EncodedForms.Canonical(arena, variant.GetFieldIndex(0));
        int valueIndex = EncodedForms.Canonical(arena, variant.GetFieldIndex(1));
        CanonicalNode metadata = arena.GetNode(metadataIndex);
        CanonicalNode values = arena.GetNode(valueIndex);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        ReadOnlySpan<ulong> valueValid = ArenaWords.Validity(arena, valueIndex);
        ReadOnlySpan<byte> metadataViews = metadata.Views.Span;
        ReadOnlySpan<byte> valueViews = values.Views.Span;

        Output output = new(arena, Read, rows);
        Span<int> ids = Steps.Length <= 16 ? stackalloc int[Steps.Length] : new int[Steps.Length];
        ReadOnlySpan<byte> lastMetadata = default;
        bool resolved = false;
        bool sorted = false;
        // A row the path does not reach is left as the output starts it: null, or false for a presence.
        for (int row = 0; row < rows; row++)
        {
            if (!Valid(valid, row) || !Valid(valueValid, row))
            {
                continue;
            }

            ReadOnlySpan<byte> rowMetadata = Bytes(in metadata, metadataViews, row);
            if (!resolved || !Same(rowMetadata, lastMetadata))
            {
                sorted = Resolve(rowMetadata, ids);
                lastMetadata = rowMetadata;
                resolved = true;
            }

            ReadOnlySpan<byte> rowValue = Bytes(in values, valueViews, row);
            if (!Walk(rowValue, ids, sorted, out ReadOnlySpan<byte> found))
            {
                continue;
            }

            output.Write(row, found, valueViews, rowValue);
        }

        return output.Finish(arena, values);
    }

    /// <summary>
    /// The path's values over a variant read through its shredded keys alone (<see cref="Indexes.VariantKeyReads"/>):
    /// a struct of a group per key, each the key's values of other classes and its typed column. The
    /// class a typed column holds lies nowhere else, so reading that class is the typed column itself,
    /// its buffers shared; any other read takes the values of other classes, and the typed column's
    /// rows where a conversion or a presence asks for them. No variant is rebuilt.
    /// </summary>
    private int ApplyKeyed(CanonicalArena arena, CanonicalNode variant)
    {
        CanonicalNode tree = arena.GetNode(variant.GetFieldIndex(2));
        int field = Steps is [{ IsKey: true } step] ? tree.DType.IndexOfField(step.Key!) : -1;
        if (field < 0)
        {
            throw new VortexFormatException($"'{Column.Path}' was read through keys that do not hold {Text}.");
        }

        CanonicalNode group = arena.GetNode(tree.GetFieldIndex(field));
        int rows = group.Length;
        int typedIndex = EncodedForms.Canonical(arena, group.GetFieldIndex(2));
        int valueIndex = EncodedForms.Canonical(arena, group.GetFieldIndex(1));
        CanonicalNode typed = arena.GetNode(typedIndex);
        CanonicalNode values = arena.GetNode(valueIndex);
        if (Shared(arena, typed) is int shared)
        {
            return shared;
        }

        bool hasValues = values.Validity.Kind != ValidityKind.AllInvalid;
        if (!hasValues && Converted(arena, typed) is int converted)
        {
            return converted;
        }

        // A typed column of another class than the one read holds no value the read takes: its rows are those without a
        // value of another class, and are passed over without being read. A group by a path of texts read as an integer, a
        // boolean and a double beside its text encoded each text three times to find so.
        bool typedAny = typed.Validity.Kind != ValidityKind.AllInvalid && !IsPassedOver(Read, in typed);
        if (!hasValues && !typedAny && Read is not (VariantRead.Has or VariantRead.AsBool))
        {
            VortexBuffer zeros = default;
            return Output.Absent(arena, Read, rows, [], ref zeros);
        }

        ReadOnlySpan<ulong> valueValid = hasValues ? ArenaWords.Validity(arena, valueIndex) : default;
        ReadOnlySpan<ulong> typedValid = typedAny ? ArenaWords.Validity(arena, typedIndex) : default;
        ReadOnlySpan<byte> valueViews = hasValues ? values.Views.Span : default;
        Output output = new(arena, Read, rows);
        Span<byte> scratch = stackalloc byte[ShortString + 1];
        bool texts = typed.Kind == CanonicalKind.VarBinView;
        ViewValues typedTexts = typedAny && texts ? new ViewValues(typed) : default;
        for (int first = 0; first < rows; first += 64)
        {
            int count = Math.Min(rows - first, 64);
            ulong within = count == 64 ? ulong.MaxValue : (1UL << count) - 1;
            ulong inValues = !hasValues ? 0 : (valueValid.IsEmpty ? ulong.MaxValue : valueValid[first >> 6]) & within;
            ulong inTyped = !typedAny ? 0 : (typedValid.IsEmpty ? ulong.MaxValue : typedValid[first >> 6]) & within & ~inValues;
            for (ulong left = inValues; left != 0; left &= left - 1)
            {
                int row = first + BitOperations.TrailingZeroCount(left);
                ReadOnlySpan<byte> value = Bytes(in values, valueViews, row);
                output.Write(row, value, valueViews, value);
            }

            for (ulong left = inTyped; left != 0; left &= left - 1)
            {
                int row = first + BitOperations.TrailingZeroCount(left);

                // A presence reads no value; a conversion reads the typed row as the value it stands for.
                if (Read == VariantRead.Has)
                {
                    output.Write(row, default, default, default);
                }
                else if (texts ? ShortText(typedTexts.At(row), scratch, out ReadOnlySpan<byte> encoded) : Typed(arena, typedIndex, row, scratch, out encoded))
                {
                    output.Write(row, encoded, default, default);
                }
            }
        }

        return output.Finish(arena, values);
    }

    /// <summary>
    /// Whether a read of <paramref name="read"/> takes no value of the typed column <paramref name="typed"/>: a read of one
    /// class, over a column of texts, integers, doubles or booleans that is not of that class.
    /// </summary>
    private static bool IsPassedOver(VariantRead read, in CanonicalNode typed)
    {
        VariantRead? held = typed.Kind switch
        {
            CanonicalKind.VarBinView when typed.DType.Kind == DTypeKind.Utf8 => VariantRead.AsString,
            CanonicalKind.Primitive when typed.PType == PType.I64 => VariantRead.AsInt64,
            CanonicalKind.Primitive when typed.PType == PType.F64 => VariantRead.AsDouble,
            CanonicalKind.Bool => VariantRead.AsBool,
            _ => null,
        };
        return held is { } own && own != read
            && read is VariantRead.AsString or VariantRead.AsInt64 or VariantRead.AsDouble or VariantRead.AsBool or VariantRead.AsTimestamp;
    }

    /// <summary>
    /// The typed column itself, read as it is, when the read is of the class it holds and every value
    /// of that class lies in it: its buffers shared under the read's dtype. Null otherwise.
    /// </summary>
    private int? Shared(CanonicalArena arena, in CanonicalNode typed)
    {
        bool integers = typed.Kind == CanonicalKind.Primitive && typed.PType == PType.I64;
        switch (Read)
        {
            case VariantRead.AsInt64 when integers:
                return arena.AddPrimitive(Int64Type, typed.Length, typed.Validity, PType.I64, typed.Values);
            case VariantRead.AsString when typed.Kind == CanonicalKind.VarBinView && typed.DType.Kind == DTypeKind.Utf8:
            {
                int count = typed.DataBufferCount;
                Span<VortexBuffer> stack = stackalloc VortexBuffer[16];
                using Scratch<VortexBuffer> buffers = new(count, stack);
                for (int i = 0; i < count; i++)
                {
                    buffers.Span[i] = typed.GetDataBuffer(i);
                }

                return arena.AddVarBinView(StringType, typed.Length, typed.Validity, typed.Views, buffers.Span);
            }

            case VariantRead.AsBool when typed.Kind == CanonicalKind.Bool:
                return arena.AddBool(BoolType, typed.Length, typed.Validity, typed.Bits, typed.BitOffset);
            default:
                return null;
        }
    }

    /// <summary>
    /// The typed column read as a whole with a conversion, where no row holds a value of another class: a conversion of
    /// integers to integers, or of doubles to doubles, the column itself, its buffers shared; of integers to doubles, each
    /// the double nearest, a column made at once. Each row read, encoded as the variant it stands for and decoded took
    /// tens of nanoseconds. Null for any other read, or another typed column.
    /// </summary>
    private int? Converted(CanonicalArena arena, in CanonicalNode typed)
    {
        if (typed.Kind != CanonicalKind.Primitive)
        {
            return null;
        }

        switch (Read)
        {
            case VariantRead.ToInt64 when typed.PType == PType.I64:
                return arena.AddPrimitive(Int64Type, typed.Length, typed.Validity, PType.I64, typed.Values);
            case VariantRead.ToDouble or VariantRead.AsDouble when typed.PType == PType.F64:
                return arena.AddPrimitive(DoubleType, typed.Length, typed.Validity, PType.F64, typed.Values);
            case VariantRead.ToDouble when typed.PType == PType.I64:
            {
                int rows = typed.Length;
                VortexBuffer doubles = arena.AllocateUninitialized(Math.Max(rows * sizeof(double), sizeof(double)), 64, out Span<byte> into);
                ReadOnlySpan<long> integers = MemoryMarshal.Cast<byte, long>(typed.Values.Span)[..rows];
                Span<double> numbers = MemoryMarshal.Cast<byte, double>(into)[..rows];
                for (int row = 0; row < rows; row++)
                {
                    numbers[row] = integers[row];
                }

                return arena.AddPrimitive(DoubleType, rows, typed.Validity, PType.F64, doubles);
            }

            default:
                return null;
        }
    }

    /// <summary>The longest text the encoding writes as a short string, its length in its header.</summary>
    private const int ShortString = 63;

    /// <summary>
    /// Row <paramref name="row"/> of the typed column as the variant value it stands for, in
    /// <paramref name="scratch"/>: what a conversion reads of it. False for a text longer than a short
    /// string, which no conversion to a number takes.
    /// </summary>
    private static bool Typed(CanonicalArena arena, int typed, int row, Span<byte> scratch, out ReadOnlySpan<byte> encoded)
    {
        encoded = default;
        if (!LiteralReader.TryRead(arena, typed, row, out FilterLiteral literal))
        {
            return false;
        }

        switch (literal.Kind)
        {
            case FilterLiteralKind.Signed:
                scratch[0] = ParquetVariant.Primitive(6);
                BinaryPrimitives.WriteInt64LittleEndian(scratch[1..], literal.SignedValue);
                encoded = scratch[..9];
                return true;
            case FilterLiteralKind.Float:
                scratch[0] = ParquetVariant.Primitive(7);
                BinaryPrimitives.WriteDoubleLittleEndian(scratch[1..], literal.FloatValue);
                encoded = scratch[..9];
                return true;
            case FilterLiteralKind.Bool:
                scratch[0] = ParquetVariant.Primitive(literal.BoolValue ? 1 : 2);
                encoded = scratch[..1];
                return true;
            case FilterLiteralKind.Bytes:
                return ShortText(literal.BytesValue, scratch, out encoded);
            default:
                return false;
        }
    }

    /// <summary>
    /// The text <paramref name="text"/> as the short string it stands for, in <paramref name="scratch"/>; false for a text
    /// longer than one, which no conversion to a number takes.
    /// </summary>
    private static bool ShortText(ReadOnlySpan<byte> text, Span<byte> scratch, out ReadOnlySpan<byte> encoded)
    {
        if (text.Length > ShortString)
        {
            encoded = default;
            return false;
        }

        scratch[0] = (byte)((text.Length << 2) | ParquetVariant.BasicShortString);
        text.CopyTo(scratch[1..]);
        encoded = scratch[..(1 + text.Length)];
        return true;
    }

    /// <summary>
    /// The values of the paths of <paramref name="reads"/>, each a key of the top-level object of the same variant column read
    /// in its class, over the column's node <paramref name="node"/>, a node each into <paramref name="into"/>: what
    /// <see cref="Apply"/> gives each, in two passes whatever their number. The first reads a row's dictionary once, where it
    /// differs from the row's before, maps its ids to the keys asked by their bytes, and notes each field of the row's object
    /// a key asks for, where it lies in the row's value; the second writes each path's column from its key's notes alone. A
    /// path at a time read every row's dictionary again and looked its key up in it: a writer that indexes the hundreds of
    /// keys a log's attributes shred spent most of its time there.
    /// </summary>
    /// <exception cref="VortexFormatException">The node is not a variant's, or a row is malformed.</exception>
    internal static void ApplyKeys(CanonicalArena arena, int node, KeyReads reads, Span<int> into)
    {
        VariantFieldExpr[] paths = reads.Paths;
        if (!reads.Read(arena, node))
        {
            for (int i = 0; i < paths.Length; i++)
            {
                into[i] = paths[i].Apply(arena, node);
            }

            return;
        }

        try
        {
            VortexBuffer absent = default;
            for (int i = 0; i < paths.Length; i++)
            {
                into[i] = reads.Write(arena, i, ref absent);
            }
        }
        finally
        {
            reads.Release();
        }
    }

    /// <summary>
    /// The first pass of <see cref="ApplyKeys"/> over the variant column's node <paramref name="node"/>, kept in
    /// <paramref name="reads"/> for the second (<see cref="KeyReads.Read"/>): each key's notes, and the row each row repeats.
    /// </summary>
    /// <exception cref="VortexFormatException">A row is malformed.</exception>
    private static void ReadKeys(CanonicalArena arena, int node, KeyReads reads)
    {
        CanonicalNode variant = arena.GetNode(node);
        int rows = variant.Length;
        int valueIndex = EncodedForms.Canonical(arena, variant.GetFieldIndex(1));
        int metadataIndex = EncodedForms.Canonical(arena, variant.GetFieldIndex(0));
        CanonicalNode metadata = arena.GetNode(metadataIndex);
        CanonicalNode values = arena.GetNode(valueIndex);
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        ReadOnlySpan<ulong> valueValid = ArenaWords.Validity(arena, valueIndex);
        ReadOnlySpan<byte> metadataViews = metadata.Views.Span;
        ReadOnlySpan<byte> valueViews = values.Views.Span;

        int[] head = reads.Heads;
        head.AsSpan().Fill(-1);
        Block<Note> notes = Blocks.Rent<Note>(Math.Max(rows, 16));
        Block<int> keyOfId = Blocks.Rent<int>(64);

        // The row each row repeats the value of, under the same metadata, the first of their run; itself for a row read.
        // Rented once a row repeats the one before: a metric's series holds the same attributes row after row, which were
        // read again each, a fifth of a merge of metric records (2026-11-16).
        Block<int> origin = default;
        int noted = 0;
        bool read = false;
        try
        {
            ReadOnlySpan<byte> lastMetadata = default;
            bool resolved = false;
            int ids = 0;
            int previous = -1;
            ReadOnlySpan<byte> previousValue = default;

            // A row whose value and metadata views are the row before's, which was read under the metadata resolved, repeats
            // its bytes: taken as a repeat without reading them. A block's rows view a value that repeats the row before's
            // once, and the bytes of each repeat compared with the row before's were most of a consolidation of metric
            // records' key reads (2026-11-18).
            ReadOnlySpan<Int128> rowViews = MemoryMarshal.Cast<byte, Int128>(valueViews);
            ReadOnlySpan<Int128> rowMetadataViews = MemoryMarshal.Cast<byte, Int128>(metadataViews);
            for (int row = 0; row < rows; row++)
            {
                if (!Valid(valid, row) || !Valid(valueValid, row))
                {
                    continue;
                }

                if (previous >= 0 && previous == row - 1
                    && rowViews[row] == rowViews[previous] && rowMetadataViews[row] == rowMetadataViews[previous])
                {
                    if (origin.IsEmpty)
                    {
                        origin = Blocks.Rent<int>(rows);
                        origin.AsSpan(0, rows).Fill(-1);
                    }

                    origin[row] = origin[previous] >= 0 ? origin[previous] : previous;
                    previous = row;
                    continue;
                }

                ReadOnlySpan<byte> rowMetadata = Bytes(in metadata, metadataViews, row);
                if (!resolved || !Same(rowMetadata, lastMetadata))
                {
                    VariantDictionary dictionary = VariantDictionary.Read(rowMetadata);
                    ids = dictionary.Count;
                    if (ids > keyOfId.Length)
                    {
                        // Emptied before the rent, which may fail: the block would be given back a second time.
                        Blocks.Return(keyOfId);
                        keyOfId = default;
                        keyOfId = Blocks.Rent<int>(ids);
                    }

                    for (int id = 0; id < ids; id++)
                    {
                        keyOfId[id] = reads.Lookup(dictionary[id]);
                    }

                    lastMetadata = rowMetadata;
                    resolved = true;
                    previous = -1;
                }

                ReadOnlySpan<byte> rowValue = Bytes(in values, valueViews, row);
                if (previous >= 0 && rowValue.SequenceEqual(previousValue))
                {
                    if (origin.IsEmpty)
                    {
                        origin = Blocks.Rent<int>(rows);
                        origin.AsSpan(0, rows).Fill(-1);
                    }

                    origin[row] = origin[previous] >= 0 ? origin[previous] : previous;
                    previous = row;
                    continue;
                }

                previous = row;
                previousValue = rowValue;
                if (rowValue.IsEmpty || (rowValue[0] & 0x03) != ParquetVariant.BasicObject)
                {
                    continue;
                }

                VariantNested fields = VariantNested.Read(rowValue);
                for (int f = 0; f < fields.Count; f++)
                {
                    int id = fields.IdAt(f);
                    if ((uint)id >= (uint)ids || keyOfId[id] is not (>= 0 and int key))
                    {
                        continue;
                    }

                    ReadOnlySpan<byte> field = fields.ValueAt(f);
                    if (field.IsEmpty)
                    {
                        continue;
                    }

                    if (noted == notes.Length)
                    {
                        Blocks.Grow(ref notes, notes.Length * 2);
                    }

                    int offset = (int)Unsafe.ByteOffset(ref MemoryMarshal.GetReference(rowValue), ref MemoryMarshal.GetReference(field));
                    notes[noted] = new Note(row, offset, field.Length, head[key]);
                    head[key] = noted++;
                }
            }

            reads.Hold(arena, valueIndex, rows, notes, origin);
            read = true;
        }
        finally
        {
            Blocks.Return(keyOfId);
            if (!read)
            {
                Blocks.Return(notes);
                if (!origin.IsEmpty)
                {
                    Blocks.Return(origin);
                }
            }
        }
    }

    /// <summary>
    /// The second pass of <see cref="ApplyKeys"/> for path <paramref name="path"/> of <paramref name="reads"/>: its column over
    /// the rows the first read, written into <paramref name="into"/> from its key's notes alone.
    /// </summary>
    private static int WriteKey(KeyReads reads, CanonicalArena into, int path, ref VortexBuffer absent)
    {
        CanonicalNode values = reads.Arena!.GetNode(reads.ValueIndex);
        ReadOnlySpan<byte> valueViews = values.Views.Span;
        int rows = reads.Rows;
        Block<Note> notes = reads.Notes;
        VariantRead read = reads.Paths[path].Read;

        // A key no row holds, and so none that repeats one: its column takes no slots of its own.
        if (reads.Heads[reads.KeyOf[path]] < 0 && read is not (VariantRead.Has or VariantRead.AsBool))
        {
            return Output.Absent(into, read, rows, in values, ref absent);
        }

        Output output = new(into, read, rows);
        for (int n = reads.Heads[reads.KeyOf[path]]; n >= 0; n = notes[n].Next)
        {
            Note note = notes[n];
            ReadOnlySpan<byte> rowValue = Bytes(in values, valueViews, note.Row);
            output.Write(note.Row, rowValue.Slice(note.Offset, note.Length), valueViews, rowValue);
        }

        // A row that repeats another takes its slot: a number, a bit, or a view of the same text where it lies; the rows that
        // follow each other repeating the same row take it together, a series' run of a consolidation's inputs at once rather
        // than a row and a key at a time.
        Block<int> origin = reads.Origin;
        if (!origin.IsEmpty)
        {
            for (int row = 0; row < rows;)
            {
                int from = origin[row];
                if (from < 0)
                {
                    row++;
                    continue;
                }

                int end = row + 1;
                while (end < rows && origin[end] == from)
                {
                    end++;
                }

                output.Repeat(row, end - row, from);
                row = end;
            }
        }

        return output.Finish(into, values);
    }

    /// <summary>A field of a row's object a key asks for: its row, where it lies in the row's value, and the key's note before.</summary>
    internal readonly record struct Note(int Row, int Offset, int Length, int Next);

    /// <summary>
    /// Paths that each read a key of the top-level object of the same variant column in its class, made ready once for
    /// <see cref="ApplyKeys"/>: each key once, in a table by its bytes, and the key of each path. Its first pass over a batch
    /// (<see cref="Read"/>) runs on one thread, and keeps the notes of each key; the paths' columns are then written from them
    /// (<see cref="Write"/>), on as many threads as there are paths, each path into an arena of its own, until
    /// <see cref="Release"/> ends the pass.
    /// </summary>
    internal sealed class KeyReads
    {
        // The keys by their numbers, and their numbers by the hash of their bytes, open addressing.
        private readonly byte[][] _keys;
        private readonly int[] _table;

        /// <summary>The arena of the pass's rows, between <see cref="Read"/> and <see cref="Release"/>; null otherwise.</summary>
        internal CanonicalArena? Arena { get; private set; }

        /// <summary>The value column of the pass's rows, in <see cref="Arena"/>.</summary>
        internal int ValueIndex { get; private set; }

        /// <summary>The pass's rows.</summary>
        internal int Rows { get; private set; }

        /// <summary>Each key's fields the pass noted, chained from <see cref="Heads"/>.</summary>
        internal Block<Note> Notes { get; private set; }

        /// <summary>The row each row repeats the value of, the first of their run, -1 for a row read; empty when none repeats.</summary>
        internal Block<int> Origin { get; private set; }

        /// <summary>
        /// The first pass over the variant column's node <paramref name="node"/> of <paramref name="arena"/>, which every path's
        /// column is then written from (<see cref="Write"/>); false, and nothing read, when the paths are fewer than two or the
        /// node is no struct of a metadata and a value, each path then read alone (<see cref="Apply"/>).
        /// </summary>
        /// <exception cref="VortexFormatException">A row is malformed.</exception>
        internal bool Read(CanonicalArena arena, int node)
        {
            CanonicalNode variant = arena.GetNode(node);
            if (Paths.Length < 2 || variant.Kind != CanonicalKind.Struct || variant.FieldCount != 2)
            {
                return false;
            }

            Release();
            ReadKeys(arena, node, this);
            return true;
        }

        /// <summary>
        /// The column of path <paramref name="path"/> over the rows <see cref="Read"/> read, written into <paramref name="into"/>:
        /// what <see cref="Apply"/> gives it. The pass's arena is read and not written, so that paths apart are written at
        /// once, each into an arena of its own.
        /// </summary>
        /// <param name="into">The arena the column is written into.</param>
        /// <param name="path">The path.</param>
        /// <param name="absent">
        /// The cleared slots the columns of the keys no row holds share, of <paramref name="into"/>: empty before the first
        /// path written into it, then kept by the caller from one path to the next while the arena keeps its buffers.
        /// </param>
        internal int Write(CanonicalArena into, int path, ref VortexBuffer absent) => WriteKey(this, into, path, ref absent);

        /// <summary>Ends the pass <see cref="Read"/> began, its notes given back.</summary>
        internal void Release()
        {
            if (Arena is null)
            {
                return;
            }

            Blocks.Return(Notes);
            if (!Origin.IsEmpty)
            {
                Blocks.Return(Origin);
            }

            (Arena, Notes, Origin) = (null, default, default);
        }

        /// <summary>Keeps what the first pass read over the <paramref name="rows"/> of <paramref name="arena"/>, for <see cref="Write"/>.</summary>
        internal void Hold(CanonicalArena arena, int valueIndex, int rows, Block<Note> notes, Block<int> origin) =>
            (Arena, ValueIndex, Rows, Notes, Origin) = (arena, valueIndex, rows, notes, origin);

        /// <summary>
        /// The same paths, for a pass of its own beside this one's: the keys and their table shared, which no pass writes,
        /// and each key's last note the new pass's own.
        /// </summary>
        internal KeyReads Fork() => new KeyReads(this);

        private KeyReads(KeyReads shape)
        {
            _keys = shape._keys;
            _table = shape._table;
            Paths = shape.Paths;
            KeyOf = shape.KeyOf;
            Heads = new int[shape.Heads.Length];
        }

        internal KeyReads(VariantFieldExpr[] paths)
        {
            Paths = paths;
            KeyOf = new int[paths.Length];
            _keys = new byte[paths.Length][];
            _table = new int[(int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(paths.Length * 2, 2))];
            _table.AsSpan().Fill(-1);
            int count = 0;
            for (int i = 0; i < paths.Length; i++)
            {
                byte[] key = paths[i].Steps[0].KeyUtf8!;
                int found = Lookup(key);
                if (found < 0)
                {
                    found = count++;
                    _keys[found] = key;
                    Insert(found);
                }

                KeyOf[i] = found;
            }

            Heads = new int[count];
        }

        /// <summary>The paths, in the order <see cref="ApplyKeys"/> reads them into.</summary>
        internal VariantFieldExpr[] Paths { get; }

        /// <summary>The number of each path's key, the keys numbered in the order they first come.</summary>
        internal int[] KeyOf { get; }

        /// <summary>For each key, its last note in the pass over a batch, -1 for none.</summary>
        internal int[] Heads { get; }

        /// <summary>The number of key <paramref name="key"/>, -1 when no path reads it.</summary>
        internal int Lookup(ReadOnlySpan<byte> key)
        {
            int mask = _table.Length - 1;
            for (int at = (int)System.IO.Hashing.XxHash3.HashToUInt64(key) & mask; ; at = (at + 1) & mask)
            {
                int held = _table[at];
                if (held < 0 || _keys[held].AsSpan().SequenceEqual(key))
                {
                    return held;
                }
            }
        }

        private void Insert(int key)
        {
            int mask = _table.Length - 1;
            int at = (int)System.IO.Hashing.XxHash3.HashToUInt64(_keys[key]) & mask;
            while (_table[at] >= 0)
            {
                at = (at + 1) & mask;
            }

            _table[at] = key;
        }
    }

    /// <summary>The ids of the path's keys in <paramref name="metadata"/>'s dictionary, -1 for a key it lacks; whether the dictionary is sorted.</summary>
    private bool Resolve(ReadOnlySpan<byte> metadata, Span<int> ids)
    {
        VariantDictionary dictionary = VariantDictionary.Read(metadata);
        for (int i = 0; i < Steps.Length; i++)
        {
            ids[i] = Steps[i].IsKey ? dictionary.Find(Steps[i].KeyUtf8) : -1;
        }

        return dictionary.Sorted;
    }

    /// <summary>The value at the end of the path in <paramref name="value"/>, or false where a step finds nothing.</summary>
    private bool Walk(ReadOnlySpan<byte> value, ReadOnlySpan<int> ids, bool sorted, out ReadOnlySpan<byte> found)
    {
        found = value;
        for (int i = 0; i < Steps.Length; i++)
        {
            if (found.IsEmpty)
            {
                return false;
            }

            int basic = found[0] & 0x03;
            if (Steps[i].IsKey)
            {
                if (ids[i] < 0 || basic != ParquetVariant.BasicObject || !Field(VariantNested.Read(found), ids[i], sorted, out found))
                {
                    return false;
                }
            }
            else
            {
                if (basic != ParquetVariant.BasicArray)
                {
                    return false;
                }

                VariantNested array = VariantNested.Read(found);
                if (Steps[i].Index >= array.Count)
                {
                    return false;
                }

                found = array.ValueAt(Steps[i].Index);
            }
        }

        return !found.IsEmpty;
    }

    /// <summary>
    /// The field of id <paramref name="id"/>: by halves under a sorted dictionary, whose ids follow
    /// the keys' order an object's fields are written in, one by one otherwise.
    /// </summary>
    private static bool Field(VariantNested nested, int id, bool sorted, out ReadOnlySpan<byte> field)
    {
        if (!sorted || nested.Count <= 8)
        {
            return VariantEncoding.TryField(nested, id, out field);
        }

        int low = 0;
        int high = nested.Count - 1;
        while (low <= high)
        {
            int middle = (int)((uint)(low + high) >> 1);
            int at = nested.IdAt(middle);
            if (at == id)
            {
                field = nested.ValueAt(middle);
                return true;
            }

            if (at < id)
            {
                low = middle + 1;
            }
            else
            {
                high = middle - 1;
            }
        }

        field = default;
        return false;
    }

    /// <summary>Whether two metadata spans are the same bytes: the same place first, which rows of a dictionary are.</summary>
    private static bool Same(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) =>
        a.Length == b.Length && (Unsafe.AreSame(ref MemoryMarshal.GetReference(a), ref MemoryMarshal.GetReference(b)) || a.SequenceEqual(b));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Valid(ReadOnlySpan<ulong> words, int row) => words.IsEmpty || ((words[row >> 6] >> (row & 63)) & 1UL) != 0;

    /// <summary>The bytes of row <paramref name="row"/> of a canonical binary node.</summary>
    private static ReadOnlySpan<byte> Bytes(scoped in CanonicalNode record, ReadOnlySpan<byte> views, int row)
    {
        ReadOnlySpan<byte> view = views.Slice(row * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(view);
        if (size <= CanonicalSupport.MaxInlineViewLength)
        {
            return view.Slice(4, (int)size);
        }

        int buffer = (int)BinaryPrimitives.ReadUInt32LittleEndian(view[8..12]);
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(view[12..16]);
        VortexBuffer data = record.GetDataBuffer(buffer);
        if ((ulong)offset + size > (ulong)(uint)data.Length)
        {
            throw new VortexFormatException($"A variant's row {row} spans [{offset}, {(ulong)offset + size}) of a data buffer of {data.Length} bytes.");
        }

        return data.Span.Slice((int)offset, (int)size);
    }

    /// <summary>The column a path's values are written into: values, a validity bit per row, and for text views of the variant's bytes.</summary>
    internal ref struct Output
    {
        private readonly VariantRead _read;
        private readonly int _rows;
        private readonly VortexBuffer _values;
        private readonly Span<byte> _into;
        private readonly VortexBuffer _validity;
        private readonly Span<byte> _validBits;
        private int _present;

        internal Output(CanonicalArena arena, VariantRead read, int rows)
        {
            _read = read;
            _rows = rows;
            _width = read switch
            {
                VariantRead.AsString => CanonicalSupport.ViewSize,
                VariantRead.AsBool or VariantRead.Has => 0,
                _ => sizeof(long),
            };

            // The bits cleared once, here: Allocate clears too, and a path of a few rows in ten took its column cleared twice, a
            // tenth of a merge of log records that shreds a hundred keys. A column of numbers or views is not: each row present
            // writes its slot whole, and the rows absent are cleared at the end (Finish), none for a key every row holds, where
            // clearing every key's column of a batch took a fifteenth of a merge of metric records at fourteen lanes (2026-11-16).
            if (_width == 0)
            {
                _values = arena.AllocateUninitialized(Math.Max(CanonicalSupport.BitmapByteCount(rows), 1), 1, out _into);
                _into.Clear();
            }
            else
            {
                _values = arena.AllocateUninitialized(Math.Max(rows * _width, _width), 64, out _into);
            }

            _validity = arena.AllocateUninitialized(Math.Max(CanonicalSupport.BitmapByteCount(rows), 1), 1, out _validBits);
            _validBits.Clear();
        }

        // The bytes of a row's slot: a view's, a number's, or none for bits.
        private readonly int _width;

        /// <summary>Writes the value <paramref name="found"/> at <paramref name="row"/>, when it is of the class read.</summary>
        internal void Write(int row, scoped ReadOnlySpan<byte> found, scoped ReadOnlySpan<byte> valueViews, scoped ReadOnlySpan<byte> rowValue)
        {
            if (_read == VariantRead.Has)
            {
                Set(_into, row);
                Present(row);
                return;
            }

            if (Plain(row, found, valueViews, rowValue))
            {
                return;
            }

            VariantScalar scalar = VariantScalar.Read(found);
            switch (_read)
            {
                case VariantRead.AsInt64 when scalar.IsInteger:
                    BinaryPrimitives.WriteInt64LittleEndian(_into[(row * 8)..], (long)scalar.Integer);
                    break;
                case VariantRead.AsDouble when scalar.Kind is VariantKind.Float or VariantKind.Double:
                    BinaryPrimitives.WriteDoubleLittleEndian(_into[(row * 8)..], scalar.Number);
                    break;
                case VariantRead.AsTimestamp when scalar.Kind == VariantKind.Timestamp:
                    BinaryPrimitives.WriteInt64LittleEndian(_into[(row * 8)..], scalar.Microseconds);
                    break;
                case VariantRead.AsBool when scalar.Kind == VariantKind.Bool:
                    if (scalar.Integer != 0)
                    {
                        Set(_into, row);
                    }

                    break;
                case VariantRead.ToInt64 when scalar.TryToInt64(out long integer):
                    BinaryPrimitives.WriteInt64LittleEndian(_into[(row * 8)..], integer);
                    break;
                case VariantRead.ToDouble when scalar.TryToDouble(out double number):
                    BinaryPrimitives.WriteDoubleLittleEndian(_into[(row * 8)..], number);
                    break;
                case VariantRead.AsString when scalar.Kind == VariantKind.String:
                    View(row, scalar.Bytes, valueViews, rowValue);
                    break;
                default:
                    return;
            }

            Present(row);
        }

        /// <summary>
        /// Takes <paramref name="found"/> at <paramref name="row"/> from its header as it lies, when it is a short text, an
        /// integer, a double, a float, a boolean or the null whose bytes are all there and the read takes a value in its
        /// class without converting it: written when it is of that class, passed over when it is not. False for any other
        /// value and any other read, which <see cref="VariantScalar"/> reads whole.
        /// </summary>
        /// <remarks>
        /// The attributes of log records are short texts and numbers, some four hundred keys a column: read whole, each into
        /// a scalar of every type's fields, they took a quarter of what writing the keys' columns cost (2026-11-19).
        /// </remarks>
        private bool Plain(int row, scoped ReadOnlySpan<byte> found, scoped ReadOnlySpan<byte> valueViews, scoped ReadOnlySpan<byte> rowValue)
        {
            if (_read is not (VariantRead.AsString or VariantRead.AsInt64 or VariantRead.AsDouble or VariantRead.AsBool or VariantRead.AsTimestamp)
                || found.IsEmpty)
            {
                return false;
            }

            byte header = found[0];
            int type = header >> 2;
            switch (header & 0x03)
            {
                case ParquetVariant.BasicShortString:
                    if (found.Length <= type)
                    {
                        return false;
                    }

                    if (_read == VariantRead.AsString)
                    {
                        View(row, found.Slice(1, type), valueViews, rowValue);
                        Present(row);
                    }

                    return true;

                case ParquetVariant.BasicObject:
                case ParquetVariant.BasicArray:
                    return false;
            }

            switch (type)
            {
                case 0:
                    return true;
                case 1:
                case 2:
                    if (_read == VariantRead.AsBool)
                    {
                        if (type == 1)
                        {
                            Set(_into, row);
                        }

                        Present(row);
                    }

                    return true;
                case 3 when found.Length >= 2:
                    return Integer(row, (sbyte)found[1]);
                case 4 when found.Length >= 3:
                    return Integer(row, BinaryPrimitives.ReadInt16LittleEndian(found[1..]));
                case 5 when found.Length >= 5:
                    return Integer(row, BinaryPrimitives.ReadInt32LittleEndian(found[1..]));
                case 6 when found.Length >= 9:
                    return Integer(row, BinaryPrimitives.ReadInt64LittleEndian(found[1..]));
                case 7 when found.Length >= 9:
                    return Number(row, BinaryPrimitives.ReadDoubleLittleEndian(found[1..]));
                case 14 when found.Length >= 5:
                    return Number(row, BinaryPrimitives.ReadSingleLittleEndian(found[1..]));
                default:
                    return false;
            }
        }

        /// <summary>An integer at <paramref name="row"/>, written when integers are read; true either way, the value taken.</summary>
        private bool Integer(int row, long value)
        {
            if (_read == VariantRead.AsInt64)
            {
                BinaryPrimitives.WriteInt64LittleEndian(_into[(row * 8)..], value);
                Present(row);
            }

            return true;
        }

        /// <summary>A double or a float at <paramref name="row"/>, written when doubles are read; true either way, the value taken.</summary>
        private bool Number(int row, double value)
        {
            if (_read == VariantRead.AsDouble)
            {
                BinaryPrimitives.WriteDoubleLittleEndian(_into[(row * 8)..], value);
                Present(row);
            }

            return true;
        }

        /// <summary>The view of a string: inline when it fits, otherwise into the data buffer the variant's value lies in.</summary>
        private readonly void View(int row, scoped ReadOnlySpan<byte> text, scoped ReadOnlySpan<byte> valueViews, scoped ReadOnlySpan<byte> rowValue)
        {
            Span<byte> view = _into.Slice(row * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize);
            if (text.Length <= CanonicalSupport.MaxInlineViewLength)
            {
                // The bytes past a short text are zero, which the slot, not cleared beforehand, does not hold.
                view.Clear();
                CanonicalSupport.WriteInlineView(view, text);
                return;
            }

            // Longer than twelve bytes, so its value is too, and lies in a data buffer at an offset.
            ReadOnlySpan<byte> source = valueViews.Slice(row * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize);
            int buffer = (int)BinaryPrimitives.ReadUInt32LittleEndian(source[8..12]);
            int offset = (int)BinaryPrimitives.ReadUInt32LittleEndian(source[12..16]);
            int within = (int)Unsafe.ByteOffset(ref MemoryMarshal.GetReference(rowValue), ref MemoryMarshal.GetReference(text));
            CanonicalSupport.WriteReferenceView(view, text.Length, text, buffer, offset + within);
        }

        /// <summary>
        /// Writes at <paramref name="row"/> what was written at <paramref name="from"/>, a row whose value it repeats: the same
        /// number, the same bit, or a view of the same text where it lies, which a view may name from any row.
        /// </summary>
        internal void Repeat(int row, int from)
        {
            if (!Get(_validBits, from))
            {
                return;
            }

            switch (_read)
            {
                case VariantRead.Has or VariantRead.AsBool:
                    if (Get(_into, from))
                    {
                        Set(_into, row);
                    }

                    break;
                case VariantRead.AsString:
                    _into.Slice(from * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize).CopyTo(_into.Slice(row * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize));
                    break;
                default:
                    _into.Slice(from * sizeof(long), sizeof(long)).CopyTo(_into.Slice(row * sizeof(long), sizeof(long)));
                    break;
            }

            Present(row);
        }

        /// <summary>
        /// Takes at the <paramref name="count"/> rows from <paramref name="row"/> on, which repeat row
        /// <paramref name="from"/>, that row's slot, as <see cref="Repeat(int, int)"/> takes it a row at a time: the slots
        /// filled at once, the bits set by the byte.
        /// </summary>
        internal void Repeat(int row, int count, int from)
        {
            if (!Get(_validBits, from))
            {
                return;
            }

            switch (_read)
            {
                case VariantRead.Has or VariantRead.AsBool:
                    if (Get(_into, from))
                    {
                        SetRange(_into, row, count);
                    }

                    break;
                case VariantRead.AsString:
                    MemoryMarshal.Cast<byte, Int128>(_into.Slice(row * CanonicalSupport.ViewSize, count * CanonicalSupport.ViewSize))
                        .Fill(MemoryMarshal.Read<Int128>(_into.Slice(from * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize)));
                    break;
                default:
                    MemoryMarshal.Cast<byte, long>(_into.Slice(row * sizeof(long), count * sizeof(long)))
                        .Fill(MemoryMarshal.Read<long>(_into.Slice(from * sizeof(long), sizeof(long))));
                    break;
            }

            SetRange(_validBits, row, count);
            _present += count;
        }

        private void Present(int row)
        {
            Set(_validBits, row);
            _present++;
        }

        /// <summary>Sets the <paramref name="count"/> bits from <paramref name="row"/> on: the whole bytes among them at once.</summary>
        private static void SetRange(Span<byte> bits, int row, int count)
        {
            int end = row + count;
            while (row < end && (row & 7) != 0)
            {
                Set(bits, row++);
            }

            int whole = (end - row) >> 3;
            bits.Slice(row >> 3, whole).Fill(0xFF);
            row += whole << 3;
            while (row < end)
            {
                Set(bits, row++);
            }
        }

        private static void Set(Span<byte> bits, int row) => bits[row >> 3] |= (byte)(1 << (row & 7));

        private static bool Get(ReadOnlySpan<byte> bits, int row) => (bits[row >> 3] & (1 << (row & 7))) != 0;

        /// <summary>
        /// The first row from <paramref name="row"/> on whose bit is <paramref name="set"/>, <paramref name="end"/> for none: the
        /// bits read sixty-four at a time, those past the bitmap's last byte read as clear.
        /// </summary>
        private static int Next(ReadOnlySpan<byte> bits, int row, int end, bool set)
        {
            ulong flip = set ? 0UL : ulong.MaxValue;
            while (row < end)
            {
                int at = row >> 3;
                ulong word;
                if (bits.Length - at >= sizeof(ulong))
                {
                    word = BinaryPrimitives.ReadUInt64LittleEndian(bits[at..]);
                }
                else
                {
                    word = 0;
                    for (int i = 0; at + i < bits.Length; i++)
                    {
                        word |= (ulong)bits[at + i] << (8 * i);
                    }
                }

                // A bit set where the row's is the one looked for; past the rows, a clear bit looked for is found at
                // or past the end, which the end bounds.
                word = (word ^ flip) >> (row & 7);
                if (word != 0)
                {
                    return Math.Min(row + BitOperations.TrailingZeroCount(word), end);
                }

                row = (at + sizeof(ulong)) << 3;
            }

            return end;
        }

        /// <summary>Writes the number <paramref name="value"/> at each of the <paramref name="times"/> rows from <paramref name="row"/> on, of a column of integers or of timestamps.</summary>
        internal void Put(int row, long value, int times)
        {
            MemoryMarshal.Cast<byte, long>(_into.Slice(row * sizeof(long), times * sizeof(long))).Fill(value);
            Present(row, times);
        }

        /// <summary>Writes the number <paramref name="value"/> at each of the <paramref name="times"/> rows from <paramref name="row"/> on, of a column of doubles.</summary>
        internal void Put(int row, double value, int times)
        {
            MemoryMarshal.Cast<byte, double>(_into.Slice(row * sizeof(double), times * sizeof(double))).Fill(value);
            Present(row, times);
        }

        /// <summary>Writes <paramref name="value"/> at each of the <paramref name="times"/> rows from <paramref name="row"/> on, of a column of booleans.</summary>
        internal void Put(int row, bool value, int times)
        {
            if (value)
            {
                SetRange(_into, row, times);
            }

            Present(row, times);
        }

        /// <summary>
        /// Writes <paramref name="view"/> at each of the <paramref name="times"/> rows from <paramref name="row"/> on, of a
        /// column of texts: a text's view, inline or into a data buffer the column is finished over
        /// (<see cref="Finish(CanonicalArena, ReadOnlySpan{VortexBuffer})"/>).
        /// </summary>
        internal void Put(int row, Int128 view, int times)
        {
            MemoryMarshal.Cast<byte, Int128>(_into.Slice(row * CanonicalSupport.ViewSize, times * CanonicalSupport.ViewSize)).Fill(view);
            Present(row, times);
        }

        private void Present(int row, int times)
        {
            if (times == 1)
            {
                Present(row);
                return;
            }

            SetRange(_validBits, row, times);
            _present += times;
        }

        /// <summary>The node of the column written, its texts' views naming the data buffers of <paramref name="values"/>, the variant's values they lie in.</summary>
        internal readonly int Finish(CanonicalArena arena, in CanonicalNode values)
        {
            // The views name the value column's data buffers by index, so they are its own: copied here, the arena's list of
            // them moving as the node is added.
            int count = _read == VariantRead.AsString ? values.DataBufferCount : 0;
            Span<VortexBuffer> stack = stackalloc VortexBuffer[16];
            using Scratch<VortexBuffer> buffers = new(count, stack);
            for (int i = 0; i < count; i++)
            {
                buffers.Span[i] = values.GetDataBuffer(i);
            }

            return Finish(arena, buffers.Span);
        }

        /// <summary>The node of the column written, a column of texts over the data buffers <paramref name="buffers"/>, which its views name by index.</summary>
        internal readonly int Finish(CanonicalArena arena, ReadOnlySpan<VortexBuffer> buffers)
        {
            if (_read == VariantRead.Has)
            {
                return arena.AddBool(PresentType, _rows, Validity.NonNullable, _values, 0);
            }

            // The rows present are the bits set, not the writes counted: an object that holds a key twice writes its row twice,
            // which would count a row absent elsewhere as present, and leave its slot holding what the pool's block held.
            int present = _present >= _rows ? Arrays.Decoders.Canonical.BitmapKernels.CountSet(_validBits, 0, _rows) : _present;

            // The slots of the rows absent cleared, as the column was before its rows were written: a run of them at once,
            // found sixty-four rows at a time. A row at a time, a call each, took a seventh of a merge of log records, whose
            // attributes shred hundreds of keys each held by a few rows in ten (2026-11-16).
            if (_width > 0 && present < _rows)
            {
                ReadOnlySpan<byte> bits = _validBits;
                for (int row = Next(bits, 0, _rows, set: false); row < _rows;)
                {
                    int end = Next(bits, row, _rows, set: true);
                    _into.Slice(row * _width, (end - row) * _width).Clear();
                    row = end < _rows ? Next(bits, end, _rows, set: false) : _rows;
                }
            }

            Validity validity = present == _rows ? Validity.AllValid
                : present == 0 ? Validity.AllInvalid
                : Validity.Bitmap(arena.AddBool(BitmapType, _rows, Validity.NonNullable, _validity, 0));
            return Node(arena, _read, _rows, validity, _values, buffers);
        }

        /// <summary>
        /// The node of a column of <paramref name="rows"/> rows read as <paramref name="read"/>, its slots or bits in
        /// <paramref name="slots"/>, a column of texts over the data buffers <paramref name="buffers"/>.
        /// </summary>
        private static int Node(CanonicalArena arena, VariantRead read, int rows, Validity validity, VortexBuffer slots, ReadOnlySpan<VortexBuffer> buffers)
        {
            switch (read)
            {
                case VariantRead.AsBool:
                    return arena.AddBool(BoolType, rows, validity, slots, 0);
                case VariantRead.AsString:
                    return arena.AddVarBinView(StringType, rows, validity, slots, buffers);
                case VariantRead.AsDouble:
                case VariantRead.ToDouble:
                    return arena.AddPrimitive(DoubleType, rows, validity, PType.F64, slots);
                case VariantRead.AsTimestamp:
                    return arena.AddExtension(TimestampType, rows, arena.AddPrimitive(TimestampType.StorageType, rows, validity, PType.I64, slots));
                default:
                    return arena.AddPrimitive(Int64Type, rows, validity, PType.I64, slots);
            }
        }

        /// <summary>
        /// The column of a key no row holds, read as numbers or texts: every row null, its slots the first bytes of
        /// <paramref name="zeros"/>, the cleared slots every such key written into <paramref name="arena"/> shares, made at
        /// the first.
        /// </summary>
        /// <remarks>
        /// A block of log records holds the keys of the service it comes from, a few dozen of the four hundred its column
        /// shreds. Each of the others took a column of its own, cleared whole, 128 KB a key of texts and a block
        /// (2026-11-19).
        /// </remarks>
        internal static int Absent(CanonicalArena arena, VariantRead read, int rows, in CanonicalNode values, ref VortexBuffer zeros)
        {
            int count = read == VariantRead.AsString ? values.DataBufferCount : 0;
            Span<VortexBuffer> stack = stackalloc VortexBuffer[16];
            using Scratch<VortexBuffer> buffers = new(count, stack);
            for (int i = 0; i < count; i++)
            {
                buffers.Span[i] = values.GetDataBuffer(i);
            }

            return Absent(arena, read, rows, buffers.Span, ref zeros);
        }

        /// <summary><see cref="Absent(CanonicalArena, VariantRead, int, in CanonicalNode, ref VortexBuffer)"/> over the data buffers <paramref name="buffers"/>, none for a column that names none.</summary>
        internal static int Absent(CanonicalArena arena, VariantRead read, int rows, ReadOnlySpan<VortexBuffer> buffers, ref VortexBuffer zeros)
        {
            int width = read == VariantRead.AsString ? CanonicalSupport.ViewSize : sizeof(long);
            int most = Math.Max(rows, 1) * CanonicalSupport.ViewSize;
            if (zeros.Length < most)
            {
                zeros = arena.Allocate(most, 64, out _);
            }

            return Node(arena, read, rows, Validity.AllInvalid, zeros.Slice(0, Math.Max(rows * width, width)), buffers);
        }
    }
}

/// <summary>
/// A filter over paths of variant columns: the predicate itself, behind a node no pruner knows, so
/// that each answers it as one it cannot rule on and keeps every row for the evaluator.
/// </summary>
/// <remarks>
/// The variant column's statistics describe the column, not a path in it: its null count says
/// nothing of whether a path is absent, and a zone map has no bound of a path's values. A walk that
/// reads the filter's columns or evaluates it looks through the fence; one that prunes does not.
/// </remarks>
internal sealed class VariantFilterExpr : VortexExpr
{
    private VariantFilterExpr(VortexExpr inner) => Inner = inner;

    /// <summary>The predicate over the paths.</summary>
    internal VortexExpr Inner { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.VariantPath;

    /// <inheritdoc/>
    internal override int Height => Inner.Height + 1;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) => Inner.CollectFields(paths);

    /// <summary><paramref name="predicate"/> behind a fence when one of its columns is a variant's path; itself otherwise.</summary>
    internal static VortexExpr Of(VortexExpr predicate) => predicate switch
    {
        ComparisonExpr { Field: VariantFieldExpr } => new VariantFilterExpr(predicate),
        NullCheckExpr { Field: VariantFieldExpr } => new VariantFilterExpr(predicate),
        InExpr { Field: VariantFieldExpr } => new VariantFilterExpr(predicate),
        TypedInExpr { Field: VariantFieldExpr } => new VariantFilterExpr(predicate),
        StringMatchExpr { Field: VariantFieldExpr } => new VariantFilterExpr(predicate),
        ColumnComparisonExpr columns when columns.Left is VariantFieldExpr || columns.Right is VariantFieldExpr => new VariantFilterExpr(predicate),
        _ => predicate,
    };

    /// <summary>The same filter with its inner predicate rewritten.</summary>
    internal VariantFilterExpr With(VortexExpr inner) =>
        ReferenceEquals(inner, Inner) ? this : inner as VariantFilterExpr ?? new VariantFilterExpr(inner);
}
