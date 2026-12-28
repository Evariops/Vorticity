using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Compute;

/// <summary>
/// A column read through a function of its values, <c>r.At.Truncate(CalendarUnit.Day)</c>: resolved
/// as the column, the function then applied where the block lies. It reads the column's path, so
/// projections and passes read the column; its key, which carries the function, keeps it apart from
/// the column itself.
/// </summary>
internal sealed class FunctionFieldExpr : FieldExpr
{
    internal FunctionFieldExpr(FieldExpr column, ValueFunction function)
        : base(column.Segments ?? column.Path.Split('.'))
    {
        Column = column;
        Function = function;
    }

    /// <summary>The column, or the function of it this one applies to.</summary>
    internal FieldExpr Column { get; }

    internal ValueFunction Function { get; }

    /// <remarks>Made once: the expression does not change, and each zone's decision asked it again.</remarks>
    internal override string Key => _key ??= $"{Column.Key}.{Function.Text}";

    private string? _key;

    /// <summary>The values of the column's node through every function, the innermost first.</summary>
    internal int Apply(CanonicalArena arena, int node) =>
        Function.Apply(arena, Column is FunctionFieldExpr inner ? inner.Apply(arena, node) : node);

    /// <summary>The same functions over another reference to the column: its name in an object of a dataset.</summary>
    internal FunctionFieldExpr Over(FieldExpr column) =>
        new FunctionFieldExpr(Column is FunctionFieldExpr inner ? inner.Over(column) : column, Function);

    /// <summary>
    /// <paramref name="filter"/> as a scan plans and evaluates it: each comparison of a function of
    /// an integer storage with a literal as the range of the column's values it stands for, and each
    /// null check of a function as its column's, so that every structure of the column -- zone maps,
    /// statistics, sorted runs, indexes -- prunes, counts and locates for it. The filter itself when
    /// it has none.
    /// </summary>
    /// <remarks>
    /// Rewritten where the scan takes it, not where the predicate is written: a filter on groups
    /// recognizes a component of the key by its field, the function.
    /// </remarks>
    internal static VortexExpr Ranges(VortexExpr filter)
    {
        switch (filter)
        {
            case ComparisonExpr { Field: FunctionFieldExpr function } comparison:
                return function.Preimage(comparison.Op, comparison.Value) ?? filter;
            case NullCheckExpr { Field: FunctionFieldExpr } check:
                return new NullCheckExpr(Stored(check.Field), check.IsNull);
            case NotExpr not:
            {
                VortexExpr operand = Ranges(not.Operand);
                return ReferenceEquals(operand, not.Operand) ? filter : Expr.Not(operand);
            }

            case LogicalExpr logical:
            {
                VortexExpr left = Ranges(logical.Left);
                VortexExpr right = Ranges(logical.Right);
                return ReferenceEquals(left, logical.Left) && ReferenceEquals(right, logical.Right)
                    ? filter
                    : Expr.Logical(logical.IsAnd, left, right);
            }

            default:
                return filter;
        }
    }

    /// <summary><paramref name="field"/> compared with <paramref name="literal"/>, through its functions.</summary>
    private static VortexExpr Compare(FieldExpr field, ComparisonOp op, FilterLiteral literal) =>
        field is FunctionFieldExpr function && function.Preimage(op, literal) is { } range
            ? range
            : new ComparisonExpr(field, op, literal);

    /// <summary>The column <paramref name="field"/> reads through every function, null on the same rows.</summary>
    private static FieldExpr Stored(FieldExpr field) => field is FunctionFieldExpr function ? Stored(function.Column) : field;

    /// <summary>
    /// The comparison of the function's values with <paramref name="literal"/> as a range of its
    /// column's. Non-decreasing, the function reaches the value from the least one whose image
    /// does, and passes it from the least whose image reaches the next integer; a null row is
    /// unknown to the range as to the comparison, so they agree in three values, under a negation
    /// too. Null when the literal or the storage is not an integer.
    /// </summary>
    private VortexExpr? Preimage(ComparisonOp op, FilterLiteral literal)
    {
        if (Function.Storage.IsFloat() || !ValueFunction.TryInteger(literal, out Int128 value))
        {
            return null;
        }

        bool reaches = Function.TryLeast(value, out Int128 from);
        bool passes = Function.TryLeast(value + 1, out Int128 past);

        // No value's image is the literal itself when the two start at the same place.
        bool hit = reaches && !(passes && past == from);
        return op switch
        {
            ComparisonOp.GreaterOrEqual => reaches ? AtLeast(from) : Nothing(),
            ComparisonOp.Greater => passes ? AtLeast(past) : Nothing(),
            ComparisonOp.Less => reaches ? Below(from) : Everything(),
            ComparisonOp.LessOrEqual => passes ? Below(past) : Everything(),
            ComparisonOp.Equal => !hit ? Nothing() : passes ? Expr.And(AtLeast(from), Below(past)) : AtLeast(from),
            _ => !hit ? Everything() : passes ? Expr.Or(Below(from), AtLeast(past)) : Below(from),
        };
    }

    private VortexExpr AtLeast(Int128 value) => Compare(Column, ComparisonOp.GreaterOrEqual, Function.Literal(value));

    private VortexExpr Below(Int128 value) => Compare(Column, ComparisonOp.Less, Function.Literal(value));

    /// <summary>True on every value of the column and unknown on a null: at least the storage's least value.</summary>
    private VortexExpr Everything() => AtLeast(ValueFunction.Integers(Function.Storage).Min);

    /// <summary>False on every value of the column and unknown on a null.</summary>
    private VortexExpr Nothing() => Below(ValueFunction.Integers(Function.Storage).Min);
}

/// <summary>
/// A non-decreasing function of a column's values, evaluated on the storage's numbers: once per
/// constant and per run, per value elsewhere. Being non-decreasing, it maps a block's bounds to the
/// bounds of its values, which is what pruning reads, and the values whose image reaches a literal
/// are those from the least one whose image does, which is how a comparison of its values becomes
/// a range of the column's; a null stays null and a NaN stays NaN.
/// </summary>
/// <remarks>
/// Over integers, the function is a floor: it never sends a value above itself, and where the
/// floor lies below the storage's least value it sends that value, so that the kernel, a bound and
/// a literal see one function, non-decreasing over the whole storage.
/// </remarks>
internal abstract class ValueFunction
{
    /// <summary>The function as written, which a plan shows and an identity compares: <c>Truncate(Day)</c>.</summary>
    internal abstract string Text { get; }

    /// <summary>The storage the function reads and makes, the column's.</summary>
    internal abstract PType Storage { get; }

    /// <summary>
    /// How far below a value its image lies at most where the function does not saturate: the
    /// width of a bucket, the length of a calendar unit. Where the search for a preimage looks first.
    /// </summary>
    protected abstract Int128 Reach { get; }

    /// <summary>
    /// For a floor to a fixed width, the start of the bucket after the one that starts at <paramref name="image"/>, an
    /// image of the function: where <see cref="TryLeast"/> finds the least value of a bucket's successor without a
    /// search, which cost a question of a route's errors by hour 17 % of its time (2026-11-02). False for buckets whose
    /// widths vary (a month, a zone's hours) or an image the storage's least value saturates, which a search finds.
    /// </summary>
    protected virtual bool TryNext(Int128 image, out Int128 next)
    {
        next = default;
        return false;
    }

    /// <summary>The function of one value of an integer storage, within it.</summary>
    protected abstract Int128 Image(Int128 value);

    /// <summary>The function of one value of a float storage.</summary>
    protected virtual double Image(double value) => throw new NotSupportedException($"{Text} reads integers.");

    /// <summary>The function of one value, a bound or a literal, in the storage's terms; false where it does not apply to a literal of that kind.</summary>
    /// <remarks>An integer beyond the storage is taken as the storage's nearest value, whose image is the least or the greatest the function makes.</remarks>
    internal bool TryMap(FilterLiteral value, out FilterLiteral mapped)
    {
        if (Storage.IsFloat())
        {
            mapped = value.Kind == FilterLiteralKind.Float ? FilterLiteral.From(Image(value.FloatValue)) : default;
            return value.Kind == FilterLiteralKind.Float;
        }

        if (!TryInteger(value, out Int128 integer))
        {
            mapped = default;
            return false;
        }

        (Int128 min, Int128 max) = Integers(Storage);
        mapped = Literal(Image(Int128.Clamp(integer, min, max)));
        return true;
    }

    /// <summary>
    /// The least value of the storage whose image is at least <paramref name="value"/>: where the
    /// rows of <c>f(x) ≥ value</c> begin, every value before it having an image below. A floor sends
    /// nothing below <paramref name="value"/> that far, so the search starts there, bisects the next
    /// <see cref="Reach"/> and the rest of the storage only when that holds no such value. A floor to
    /// a fixed width (<see cref="TryNext"/>) needs no search: the start of the next bucket.
    /// </summary>
    /// <returns>False when no value of the storage has such an image, or the storage is a float's.</returns>
    internal bool TryLeast(Int128 value, out Int128 least)
    {
        least = default;
        if (Storage.IsFloat())
        {
            return false;
        }

        (Int128 min, Int128 max) = Integers(Storage);
        if (value > max)
        {
            return false;
        }

        Int128 low = Int128.Max(value, min);
        Int128 image = Image(low);
        if (image >= value)
        {
            least = low;
            return true;
        }

        // The value lies inside the bucket that starts at its image, every value before the next bucket's start
        // sent to that image or below.
        if (TryNext(image, out Int128 next))
        {
            if (next > max)
            {
                return false;
            }

            least = next;
            return true;
        }

        Int128 high = low + Int128.Min(Reach, max - low);
        if (Image(high) < value)
        {
            if (high == max || Image(max) < value)
            {
                return false;
            }

            low = high;
            high = max;
        }

        // The image of `low` lies below the value and that of `high` reaches it.
        while (high - low > 1)
        {
            Int128 middle = low + ((high - low) >> 1);
            if (Image(middle) >= value)
            {
                high = middle;
            }
            else
            {
                low = middle;
            }
        }

        least = high;
        return true;
    }

    /// <summary>An integer literal as one, whichever its sign; false for any other kind.</summary>
    internal static bool TryInteger(FilterLiteral value, out Int128 integer)
    {
        integer = value.Kind switch
        {
            FilterLiteralKind.Signed => value.SignedValue,
            FilterLiteralKind.Unsigned => value.UnsignedValue,
            _ => default,
        };
        return value.Kind is FilterLiteralKind.Signed or FilterLiteralKind.Unsigned;
    }

    /// <summary>A value of the storage as the literal its bounds are read as: signed or unsigned.</summary>
    internal FilterLiteral Literal(Int128 value) =>
        Storage.IsSignedInteger() ? FilterLiteral.From((long)value) : FilterLiteral.From((ulong)value);

    /// <summary>The least and the greatest value of an integer storage.</summary>
    internal static (Int128 Min, Int128 Max) Integers(PType ptype) => ptype switch
    {
        PType.I8 => (sbyte.MinValue, sbyte.MaxValue),
        PType.I16 => (short.MinValue, short.MaxValue),
        PType.I32 => (int.MinValue, int.MaxValue),
        PType.I64 => (long.MinValue, long.MaxValue),
        PType.U8 => (byte.MinValue, byte.MaxValue),
        PType.U16 => (ushort.MinValue, ushort.MaxValue),
        PType.U32 => (uint.MinValue, uint.MaxValue),
        _ => (ulong.MinValue, ulong.MaxValue),
    };

    /// <summary>
    /// The rows a run of one image holds at least, on average, for a block's images to be given as runs. The maximum of a
    /// column by the minute, 46 rows a run, took 3.7 ns a row by runs and 8.0 by rows.
    /// </summary>
    private const int RowsARun = 32;

    /// <summary>The stretches a block's first rows may break into, however few rows each has: rows about to settle into order.</summary>
    private const int FirstStretches = 8;

    /// <summary>
    /// The function's values over a column's node: a node of the same type, in the same arena. Values in order hold one
    /// image for thousands of rows, whose node is then a constant's or a run-end one, which a grouping, an aggregate and a
    /// comparison read a run at a time.
    /// </summary>
    /// <exception cref="NotSupportedException">The block is of a form no function reads.</exception>
    internal int Apply(CanonicalArena arena, int node) => Apply(arena, node, inRuns: true);

    /// <summary>
    /// <see cref="Apply(CanonicalArena, int)"/>, the images given as runs only when <paramref name="inRuns"/> says they may be:
    /// not those of a run-end node's values, which hold no encoded node.
    /// </summary>
    private int Apply(CanonicalArena arena, int node, bool inRuns)
    {
        CanonicalNode column = arena.GetNode(node);
        switch (column.Kind)
        {
            case CanonicalKind.Extension:
                return arena.AddExtension(column.DType, column.Length, Apply(arena, column.StorageIndex, inRuns));
            case CanonicalKind.Primitive:
            {
                int runs = inRuns ? Runs(arena, in column) : -1;
                if (runs >= 0)
                {
                    return runs;
                }

                VortexBuffer values = arena.AllocateUninitialized(column.Length * column.PType.ByteWidth(), 64, out Span<byte> into);
                Map(column.PType, column.Values.Span, into);
                return arena.AddPrimitive(column.DType, column.Length, column.Validity, column.PType, values);
            }

            case CanonicalKind.Constant:
            {
                ReadOnlySpan<byte> element = column.ConstantElement;
                Span<byte> mapped = stackalloc byte[16];
                Map(column.DType.PType, element, mapped[..element.Length]);
                return arena.AddConstant(column.DType, column.Length, column.Validity, mapped[..element.Length]);
            }

            case CanonicalKind.RunEnd:
                return arena.AddRunEnd(
                    column.DType, column.Length, column.Validity, arena.RecordRef(node).BufferA, Apply(arena, column.EncodedValuesIndex, inRuns: false));
            case CanonicalKind.Dictionary:
                // Values mapped need not stay distinct, which a dictionary's are: its rows are read decoded.
                return Apply(arena, arena.Decoded(node), inRuns);
            default:
                throw new NotSupportedException($"{Text} reads numbers and times, not a {column.Kind} block.");
        }
    }

    /// <summary>The node of the runs of one image a block with no null breaks into; negative when they are too many, or not told.</summary>
    private int Runs(CanonicalArena arena, scoped in CanonicalNode column)
    {
        if (!column.Validity.IsAllValid || column.PType != Storage)
        {
            return -1;
        }

        return column.PType switch
        {
            PType.I64 => Runs<long>(arena, in column),
            PType.I32 => Runs<int>(arena, in column),
            _ => -1,
        };
    }

    private int Runs<T>(CanonicalArena arena, scoped in CanonicalNode column)
        where T : unmanaged, IBinaryInteger<T>
    {
        int length = column.Length;
        int most = length / RowsARun;
        if (most == 0)
        {
            return -1;
        }

        ReadOnlySpan<T> from = MemoryMarshal.Cast<byte, T>(column.Values.Span)[..length];
        Block<T> images = Blocks.Rent<T>(most);
        Block<uint> ends = Blocks.Rent<uint>(most);
        try
        {
            ZoneCursor cursor = default;
            int runs = 0;
            int stretches = 0;
            for (int row = 0; row < length; stretches++)
            {
                if (stretches == most || stretches > (row / RowsARun) + FirstStretches
                    || !TryStretch(long.CreateTruncating(from[row]), ref cursor, out long image, out long first, out long last))
                {
                    return -1;
                }

                int past = from[row..].IndexOfAnyExceptInRange(T.CreateTruncating(first), T.CreateTruncating(last));
                row = past < 0 ? length : row + past;

                // Two stretches of one image side by side, a change of a zone's offset between them, are one run.
                T value = T.CreateTruncating(image);
                runs += runs > 0 && images[runs - 1] == value ? 0 : 1;
                images[runs - 1] = value;
                ends[runs - 1] = (uint)row;
            }

            ReadOnlySpan<byte> values = MemoryMarshal.AsBytes(images.AsSpan(0, runs));
            if (runs == 1)
            {
                return arena.AddConstant(column.DType, length, column.Validity, values);
            }

            VortexBuffer heads = arena.AllocateUninitialized(values.Length, 64, out Span<byte> intoHeads);
            values.CopyTo(intoHeads);
            VortexBuffer stops = arena.AllocateUninitialized(runs * sizeof(uint), 64, out Span<byte> intoStops);
            MemoryMarshal.AsBytes(ends.AsSpan(0, runs)).CopyTo(intoStops);
            return arena.AddRunEnd(
                column.DType, length, column.Validity, stops, arena.AddPrimitive(column.DType, runs, column.Validity, column.PType, heads));
        }
        finally
        {
            Blocks.Return(ends);
            Blocks.Return(images);
        }
    }

    /// <summary>
    /// The values around <paramref name="value"/> that have its image, from <paramref name="first"/> to
    /// <paramref name="last"/>, both among them and both of the storage; false when the function does not tell them.
    /// </summary>
    /// <remarks>They need not be all of them: a stretch that stops short of a bucket's end is followed by another.</remarks>
    protected virtual bool TryStretch(long value, ref ZoneCursor cursor, out long image, out long first, out long last)
    {
        image = first = last = value;
        return false;
    }

    /// <summary>Maps values of <paramref name="ptype"/> from <paramref name="source"/> into <paramref name="destination"/>, as many.</summary>
    protected abstract void Map(PType ptype, ReadOnlySpan<byte> source, Span<byte> destination);
}

/// <summary>
/// An instant, an <c>i64</c> in its unit since the epoch, truncated to the start of a calendar unit:
/// as stored, or on a zone's calendar, where a value takes its interval's offset, an integer
/// truncation and the offset of the start back. The autumn's repeated hour is two hours with two
/// offsets, so two buckets of an hour; a day holds both.
/// </summary>
/// <remarks>
/// A zone's calendar holds between the years a <see cref="DateTime"/> holds: an instant before them
/// takes the storage's least value, one after them the start of the last unit they hold, which
/// keeps the function a floor over the whole storage.
/// </remarks>
internal sealed class InstantTruncate : ValueFunction
{
    private readonly CalendarUnit _unit;
    private readonly long _second;
    private readonly long _day;

    /// <summary>The least day whose start the storage holds.</summary>
    private readonly long _firstDay;

    private readonly ZoneOffsets? _zone;

    /// <summary>A bucket's longest stretch, a unit and an hour, past which an instant lies in the next bucket.</summary>
    private readonly long _longest;

    /// <summary>The instants of the zone's calendar: from the first year a <see cref="DateTime"/> holds to its last.</summary>
    private readonly long _from;
    private readonly long _until;

    internal InstantTruncate(CalendarUnit unit, TimeUnit storage, TimeZoneInfo? zone)
    {
        _unit = unit;
        _second = Civil.PerSecond(storage);
        _day = 86_400 * _second;
        _firstDay = long.MinValue / _day;
        _zone = zone is null || (zone.BaseUtcOffset == TimeSpan.Zero && !zone.SupportsDaylightSavingTime) ? null : ZoneOffsets.For(zone);
        Text = _zone is null ? $"Truncate({unit})" : $"Truncate({unit}, {zone!.Id})";

        // A bucket's longest stretch, a zone's long day's hour with it: an instant that far past a bucket's start lies in
        // the next bucket.
        long hour = 3_600 * _second;
        _longest = unit switch
        {
            CalendarUnit.Minute => 60 * _second,
            CalendarUnit.Hour => hour,
            CalendarUnit.Day => _day + hour,
            CalendarUnit.Week => (7 * _day) + hour,
            CalendarUnit.Month => (31 * _day) + hour,
            CalendarUnit.Quarter => (92 * _day) + hour,
            _ => (366 * _day) + hour,
        };

        // Far enough from the storage's ends for an offset and a unit either side.
        Int128 day = _day;
        _from = (long)Int128.Max(Civil.DaysFromCivil(1, 1, 1) * day, long.MinValue + (400 * day));
        _until = (long)Int128.Min((Civil.DaysFromCivil(10_000, 1, 1) * day) - 1, long.MaxValue - (2 * day));
    }

    internal override string Text { get; }

    internal override PType Storage => PType.I64;

    protected override Int128 Reach => (_unit switch
    {
        CalendarUnit.Minute or CalendarUnit.Hour or CalendarUnit.Day => 3,
        CalendarUnit.Week => 9,
        CalendarUnit.Month => 33,
        CalendarUnit.Quarter => 94,
        _ => 368,
    }) * (Int128)_day;

    protected override Int128 Image(Int128 value)
    {
        ZoneCursor cursor = default;
        return Truncate((long)value, ref cursor);
    }

    /// <summary>A minute, an hour, a day or a week as stored is a bucket of a fixed width.</summary>
    protected override bool TryNext(Int128 image, out Int128 next)
    {
        long width = Width;
        next = image + width;
        return width > 0 && image != long.MinValue;
    }

    /// <summary>The width of a bucket, of the units that have one as stored; zero for a month, a longer unit, and any on a zone's calendar.</summary>
    private long Width => _zone is not null ? 0 : _unit switch
    {
        CalendarUnit.Minute => 60 * _second,
        CalendarUnit.Hour => 3_600 * _second,
        CalendarUnit.Day => _day,
        CalendarUnit.Week => 7 * _day,
        _ => 0,
    };

    protected override bool TryStretch(long value, ref ZoneCursor cursor, out long image, out long first, out long last)
    {
        if (Width is long width and > 0)
        {
            image = _unit == CalendarUnit.Week ? Local(value) : Civil.FloorTo(value, width);
            return Civil.TryStretch(image, width, out first, out last);
        }

        image = first = Truncate(value, ref cursor);
        long changeFrom = long.MaxValue;
        long changeAt = long.MinValue;
        bool told = TryBucket(value, image, ref cursor, ref changeFrom, ref changeAt, out long next);
        last = next - 1;

        // The bucket's start opens the stretch where nothing before the value changes the truncation: no zone, or one offset
        // from that start to the end told. Otherwise the stretch starts at the value.
        if (told && _zone is not null
            && (image > value || Truncate(image, ref cursor) != image || _zone.NextChange(image, _second, ref cursor) < next))
        {
            first = value;
        }

        return told;
    }

    protected override void Map(PType ptype, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        ReadOnlySpan<long> from = MemoryMarshal.Cast<byte, long>(source);
        Span<long> into = MemoryMarshal.Cast<byte, long>(destination);

        // A minute, an hour or a day as stored is a floor to a width.
        if (_zone is null && _unit is CalendarUnit.Minute or CalendarUnit.Hour or CalendarUnit.Day)
        {
            Civil.FloorRuns(from, into, _unit switch { CalendarUnit.Minute => 60 * _second, CalendarUnit.Hour => 3_600 * _second, _ => _day });
            return;
        }

        // A calendar's unit, or a zone's: the bucket of the value before kept, [low, next), while the values stay in it. A
        // value truncated alone took 14 ns (a month), 22 ns (a month in Paris), rows in time order holding one bucket for
        // thousands of rows; values that leave their bucket more than an eighth of the time are truncated each, as
        // Civil.FloorRuns does.
        ZoneCursor cursor = default;
        long low = 0;
        long next = 0;
        long image = 0;
        bool held = false;
        int misses = 0;

        // The zone's next change of offset past changeFrom, at changeAt: the change past any value between them.
        long changeFrom = long.MaxValue;
        long changeAt = long.MinValue;
        for (int i = 0; i < from.Length; i++)
        {
            long value = from[i];
            if (held && value >= low && value < next)
            {
                into[i] = image;
                continue;
            }

            long truncated = Truncate(value, ref cursor);
            into[i] = truncated;
            if (++misses > (i >> 3) + 16)
            {
                for (int j = i + 1; j < from.Length; j++)
                {
                    into[j] = Truncate(from[j], ref cursor);
                }

                return;
            }

            // A value of the bucket held, below the least one met in it, with no change of offset between it and the end of
            // what is held: the truncation is monotone over that stretch then, its two ends agreeing.
            if (held && truncated == image && value < next
                && (_zone is null || NextChange(value, ref cursor, ref changeFrom, ref changeAt) >= next))
            {
                low = Math.Min(low, value);
                continue;
            }

            held = TryBucket(value, truncated, ref cursor, ref changeFrom, ref changeAt, out next);
            low = value;
            image = truncated;
        }
    }

    /// <summary>The zone's next change of offset past <paramref name="value"/>, the one kept when it is past the value too.</summary>
    private long NextChange(long value, ref ZoneCursor cursor, ref long changeFrom, ref long changeAt)
    {
        if (value < changeFrom || value >= changeAt)
        {
            changeAt = _zone!.NextChange(value, _second, ref cursor);
            changeFrom = value;
        }

        return changeAt;
    }

    /// <summary>
    /// The end of the stretch of the bucket that starts at <paramref name="truncated"/>, <paramref name="value"/>'s, that
    /// holds: the start of the next bucket, or the zone's next change of offset when it comes first, when every instant
    /// from <paramref name="value"/> to the one before that end truncates to <paramref name="truncated"/>. False when it
    /// does not, or near the storage's ends.
    /// </summary>
    /// <remarks>
    /// The instant before that end tells it alone where the truncation is monotone: under one offset, the local time rises
    /// with the instant. Across a change of the zone's offset it may not: clocks set back two hours at one in the morning
    /// of the first of a month take the instants before the change into the month and those after back into the one
    /// before, a dip of the month inside the bucket of the one before, whose two ends agree. So the stretch held stops at
    /// the change, and the values past it start a stretch of their own.
    /// </remarks>
    private bool TryBucket(long value, long truncated, ref ZoneCursor cursor, ref long changeFrom, ref long changeAt, out long next)
    {
        next = 0;
        if (truncated == long.MinValue || truncated > long.MaxValue - _longest)
        {
            return false;
        }

        long after = Truncate(truncated + _longest, ref cursor);
        if (_zone is not null)
        {
            after = Math.Min(after, NextChange(value, ref cursor, ref changeFrom, ref changeAt));
        }

        if (after <= value || Truncate(after - 1, ref cursor) != truncated)
        {
            return false;
        }

        next = after;
        return true;
    }

    private long Truncate(long instant, ref ZoneCursor cursor)
    {
        if (_zone is null)
        {
            return Local(instant);
        }

        if (instant < _from)
        {
            return long.MinValue;
        }

        long held = Math.Min(instant, _until);
        long offset = _zone.OffsetAt(held, _second, ref cursor);
        return _zone.Back(Local(held + offset), offset, _second, ref cursor);
    }

    private long Local(long ticks) => _unit switch
    {
        CalendarUnit.Minute => Civil.FloorTo(ticks, 60 * _second),
        CalendarUnit.Hour => Civil.FloorTo(ticks, 3_600 * _second),
        _ => Start(Civil.TruncateDays(Civil.FloorDiv(ticks, _day), _unit)),
    };

    /// <summary>The instant day <paramref name="days"/> starts at, or the storage's least value when that is before it.</summary>
    private long Start(long days) => days >= _firstDay ? days * _day : long.MinValue;
}

/// <summary>A date, an <c>i32</c> of days since the epoch, truncated to the first day of a week, a month, a quarter or a year.</summary>
internal sealed class DateTruncate(CalendarUnit unit) : ValueFunction
{
    internal override string Text { get; } = $"Truncate({unit})";

    internal override PType Storage => PType.I32;

    protected override Int128 Reach => 368;

    protected override Int128 Image(Int128 value) => Day((long)value);

    /// <summary>A week is a bucket of seven days.</summary>
    protected override bool TryNext(Int128 image, out Int128 next)
    {
        next = image + 7;
        return unit == CalendarUnit.Week && image != int.MinValue;
    }

    /// <summary>The days of the unit holding the value, its next one found from a day the longest unit's length on.</summary>
    protected override bool TryStretch(long value, ref ZoneCursor cursor, out long image, out long first, out long last)
    {
        long start = Civil.TruncateDays(value, unit);
        long after = Civil.TruncateDays(
            start + unit switch { CalendarUnit.Week => 7, CalendarUnit.Month => 31, CalendarUnit.Quarter => 92, CalendarUnit.Year => 366, _ => 1 }, unit);
        image = first = Math.Max(start, int.MinValue);
        last = Math.Min(after - 1, int.MaxValue);
        return true;
    }

    protected override void Map(PType ptype, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        ReadOnlySpan<int> from = MemoryMarshal.Cast<byte, int>(source);
        Span<int> into = MemoryMarshal.Cast<byte, int>(destination);
        for (int i = 0; i < from.Length; i++)
        {
            into[i] = Day(from[i]);
        }
    }

    private int Day(long days) => (int)Math.Max(Civil.TruncateDays(days, unit), int.MinValue);
}

/// <summary>An instant put in the bucket of <paramref name="width"/> units holding it, counted from the epoch: <c>⌊t / w⌋ × w</c>.</summary>
internal sealed class InstantBucket(long width, TimeSpan span) : ValueFunction
{
    internal override string Text { get; } = $"Bucket({span})";

    internal override PType Storage => PType.I64;

    protected override Int128 Reach => width;

    protected override Int128 Image(Int128 value) => Civil.FloorTo((long)value, width);

    protected override bool TryNext(Int128 image, out Int128 next)
    {
        next = image + width;
        return image != long.MinValue;
    }

    protected override bool TryStretch(long value, ref ZoneCursor cursor, out long image, out long first, out long last)
    {
        image = Civil.FloorTo(value, width);
        return Civil.TryStretch(image, width, out first, out last);
    }

    protected override void Map(PType ptype, ReadOnlySpan<byte> source, Span<byte> destination) =>
        Civil.FloorRuns(MemoryMarshal.Cast<byte, long>(source), MemoryMarshal.Cast<byte, long>(destination), width);
}

/// <summary>
/// A number put in the bucket of the width holding it: <c>⌊v / w⌋ × w</c>, in integers for an
/// integer, saturating at the type's least value, and rounded to the type for a float.
/// </summary>
internal sealed class NumberBucket : ValueFunction
{
    private readonly Int128 _integer;
    private readonly double _float;

    internal NumberBucket(PType storage, Int128 integer, double floating, string width)
    {
        Storage = storage;
        _integer = integer;
        _float = floating;
        Text = $"Bucket({width})";
    }

    internal override string Text { get; }

    internal override PType Storage { get; }

    protected override Int128 Reach => _integer;

    protected override Int128 Image(Int128 value) => Int128.Max(Floor(value), Integers(Storage).Min);

    /// <summary>The bucket after the one holding <paramref name="image"/>, the type's least value standing for the bucket it falls in.</summary>
    protected override bool TryNext(Int128 image, out Int128 next)
    {
        next = Floor(image) + _integer;
        return true;
    }

    protected override bool TryStretch(long value, ref ZoneCursor cursor, out long image, out long first, out long last)
    {
        (Int128 least, Int128 most) = Integers(Storage);
        Int128 start = Floor(value);
        image = first = (long)Int128.Max(start, least);
        last = (long)Int128.Min(start + _integer - 1, most);
        return true;
    }

    protected override double Image(double value)
    {
        double floor = Math.Floor(value / _float) * _float;
        return Storage switch
        {
            PType.F16 => (double)(Half)floor,
            PType.F32 => (float)floor,
            _ => floor,
        };
    }

    protected override void Map(PType ptype, ReadOnlySpan<byte> source, Span<byte> destination)
    {
        switch (ptype)
        {
            case PType.I8:
                MapIntegers<sbyte>(source, destination);
                break;
            case PType.I16:
                MapIntegers<short>(source, destination);
                break;
            case PType.I32:
                MapIntegers<int>(source, destination);
                break;
            case PType.I64:
                MapIntegers<long>(source, destination);
                break;
            case PType.U8:
                MapIntegers<byte>(source, destination);
                break;
            case PType.U16:
                MapIntegers<ushort>(source, destination);
                break;
            case PType.U32:
                MapIntegers<uint>(source, destination);
                break;
            case PType.U64:
                MapIntegers<ulong>(source, destination);
                break;
            case PType.F16:
                MapFloats<Half>(source, destination);
                break;
            case PType.F32:
                MapFloats<float>(source, destination);
                break;
            default:
                MapFloats<double>(source, destination);
                break;
        }
    }

    private Int128 Floor(Int128 value)
    {
        (Int128 quotient, Int128 remainder) = Int128.DivRem(value, _integer);
        return (remainder < 0 ? quotient - 1 : quotient) * _integer;
    }

    private void MapIntegers<T>(ReadOnlySpan<byte> source, Span<byte> destination)
        where T : unmanaged, IBinaryInteger<T>
    {
        ReadOnlySpan<T> from = MemoryMarshal.Cast<byte, T>(source);
        Span<T> into = MemoryMarshal.Cast<byte, T>(destination);

        // A width a long holds: its reciprocal worked out once, where each value took a division of 128 bits (2.8 to 3.4 ns
        // a value); and values in order hold their bucket for a run of them (Civil.FloorRuns). A multiple below the
        // storage's least value is that value, as the 128-bit floor saturated is.
        if (_integer > 0 && _integer <= long.MaxValue)
        {
            long unit = (long)_integer;
            if (typeof(T) == typeof(long))
            {
                Civil.FloorRuns(MemoryMarshal.Cast<T, long>(from), MemoryMarshal.Cast<T, long>(into), unit);
                return;
            }

            FloorDivisor divisor = new FloorDivisor(unit);
            if (typeof(T) == typeof(ulong))
            {
                ReadOnlySpan<ulong> unsigned = MemoryMarshal.Cast<T, ulong>(from);
                Span<ulong> floors = MemoryMarshal.Cast<T, ulong>(into);
                for (int i = 0; i < unsigned.Length; i++)
                {
                    floors[i] = divisor.Quotient(unsigned[i]) * (ulong)unit;
                }

                return;
            }

            for (int i = 0; i < from.Length; i++)
            {
                into[i] = T.CreateSaturating(divisor.Floor(long.CreateTruncating(from[i])));
            }

            return;
        }

        for (int i = 0; i < from.Length; i++)
        {
            into[i] = T.CreateSaturating(Floor(Int128.CreateTruncating(from[i])));
        }
    }

    private void MapFloats<T>(ReadOnlySpan<byte> source, Span<byte> destination)
        where T : unmanaged, IFloatingPoint<T>
    {
        ReadOnlySpan<T> from = MemoryMarshal.Cast<byte, T>(source);
        Span<T> into = MemoryMarshal.Cast<byte, T>(destination);
        int i = 0;
        if (Vector256.IsHardwareAccelerated && (typeof(T) == typeof(double) || typeof(T) == typeof(float)))
        {
            // The same division, floor and product of doubles, each rounded as the scalar line rounds it, four values a
            // vector, a float widened to a double and the bucket narrowed back as the scalar line converts it: a value at
            // a time called the floor for each.
            Vector256<double> width = Vector256.Create(_float);
            if (typeof(T) == typeof(double))
            {
                ref double at = ref Unsafe.As<T, double>(ref MemoryMarshal.GetReference(from));
                ref double to = ref Unsafe.As<T, double>(ref MemoryMarshal.GetReference(into));
                for (; i <= from.Length - 4; i += 4)
                {
                    (Vector256.Floor(Vector256.LoadUnsafe(ref at, (nuint)i) / width) * width).StoreUnsafe(ref to, (nuint)i);
                }
            }
            else
            {
                ref float at = ref Unsafe.As<T, float>(ref MemoryMarshal.GetReference(from));
                ref float to = ref Unsafe.As<T, float>(ref MemoryMarshal.GetReference(into));
                for (; i <= from.Length - 8; i += 8)
                {
                    (Vector256<double> low, Vector256<double> high) = Vector256.Widen(Vector256.LoadUnsafe(ref at, (nuint)i));
                    Vector256.Narrow(Vector256.Floor(low / width) * width, Vector256.Floor(high / width) * width).StoreUnsafe(ref to, (nuint)i);
                }
            }
        }

        for (; i < from.Length; i++)
        {
            into[i] = T.CreateTruncating(Math.Floor(double.CreateTruncating(from[i]) / _float) * _float);
        }
    }
}

/// <summary>The calendar arithmetic of the functions: floor division, and the proleptic Gregorian calendar in days.</summary>
internal static class Civil
{
    /// <summary>The ticks of <paramref name="unit"/> in a second.</summary>
    internal static long PerSecond(TimeUnit unit) => unit switch
    {
        TimeUnit.Nanoseconds => 1_000_000_000,
        TimeUnit.Microseconds => 1_000_000,
        TimeUnit.Milliseconds => 1_000,
        _ => 1,
    };

    /// <summary>The quotient rounded toward negative infinity.</summary>
    internal static long FloorDiv(long value, long divisor)
    {
        long quotient = Math.DivRem(value, divisor, out long remainder);
        return remainder != 0 && ((remainder < 0) != (divisor < 0)) ? quotient - 1 : quotient;
    }

    /// <summary>
    /// <see cref="FloorTo"/> of every value of <paramref name="from"/> into <paramref name="into"/>, the multiple of the value
    /// before kept while the values stay below the next one: rows in time order hold one bucket for thousands of rows, and
    /// take 0.57 ns a value against 1.33 dividing each. Values that leave their bucket more than an eighth of the time, in
    /// no order over many buckets, mispredicted the comparison into 3.05 ns a value: the rest of the block is divided.
    /// </summary>
    internal static void FloorRuns(ReadOnlySpan<long> from, Span<long> into, long unit)
    {
        FloorDivisor divisor = new FloorDivisor(unit);
        long start = 0;
        bool held = false;
        int misses = 0;
        for (int i = 0; i < from.Length; i++)
        {
            long value = from[i];

            // Within [start, start + unit), told unsigned so that a start near the storage's end does not wrap.
            if (!held || value < start || (ulong)value - (ulong)start >= (ulong)unit)
            {
                if (++misses > (i >> 3) + 16)
                {
                    for (int j = i; j < from.Length; j++)
                    {
                        into[j] = divisor.Floor(from[j]);
                    }

                    return;
                }

                start = divisor.Floor(value);

                // The least value stands for every value below the first multiple the storage holds, not for a unit of them.
                held = start != long.MinValue;
            }

            into[i] = start;
        }
    }

    /// <summary>
    /// The greatest multiple of <paramref name="unit"/>, a positive width, at or below
    /// <paramref name="value"/>; <see cref="long.MinValue"/> when that multiple lies below it.
    /// </summary>
    internal static long FloorTo(long value, long unit)
    {
        long remainder = value % unit;
        long floor = value - (remainder < 0 ? remainder + unit : remainder);

        // Below the least value, the subtraction comes back round above the value.
        return floor <= value ? floor : long.MinValue;
    }

    /// <summary>
    /// The values of the bucket of <paramref name="width"/> that starts at <paramref name="start"/>, as many as the storage
    /// holds; false for the least value, which stands for every value below the first multiple and not for a width of them.
    /// </summary>
    internal static bool TryStretch(long start, long width, out long first, out long last)
    {
        first = start;
        last = start > long.MaxValue - (width - 1) ? long.MaxValue : start + (width - 1);
        return start != long.MinValue;
    }

    /// <summary>The first day of the unit holding day <paramref name="days"/> since 1970-01-01.</summary>
    internal static long TruncateDays(long days, CalendarUnit unit)
    {
        switch (unit)
        {
            case CalendarUnit.Week:
                // 1970-01-01 was a Thursday, three days after a Monday.
                return days - (days + 3 - (FloorDiv(days + 3, 7) * 7));
            case CalendarUnit.Month:
            case CalendarUnit.Quarter:
            case CalendarUnit.Year:
            {
                (long year, int month) = YearMonth(days);
                int first = unit == CalendarUnit.Month ? month : unit == CalendarUnit.Quarter ? ((month - 1) / 3 * 3) + 1 : 1;
                return DaysFromCivil(year, first, 1);
            }

            default:
                return days;
        }
    }

    /// <summary>The year and month of day <paramref name="days"/> since 1970-01-01 (Hinnant's civil_from_days).</summary>
    internal static (long Year, int Month) YearMonth(long days)
    {
        long z = days + 719_468;
        long era = (z >= 0 ? z : z - 146_096) / 146_097;
        long doe = z - (era * 146_097);
        long yoe = (doe - (doe / 1_460) + (doe / 36_524) - (doe / 146_096)) / 365;
        long doy = doe - ((365 * yoe) + (yoe / 4) - (yoe / 100));
        long mp = ((5 * doy) + 2) / 153;
        int month = (int)(mp < 10 ? mp + 3 : mp - 9);
        return ((yoe + (era * 400)) + (month <= 2 ? 1 : 0), month);
    }

    /// <summary>The days since 1970-01-01 of a date (Hinnant's days_from_civil).</summary>
    internal static long DaysFromCivil(long year, int month, int day)
    {
        year -= month <= 2 ? 1 : 0;
        long era = (year >= 0 ? year : year - 399) / 400;
        long yoe = year - (era * 400);
        long doy = ((153 * (month > 2 ? month - 3 : month + 9)) + 2) / 5 + day - 1;
        long doe = (yoe * 365) + (yoe / 4) - (yoe / 100) + doy;
        return (era * 146_097) + doe - 719_468;
    }
}

/// <summary>Where an instant is among a zone's offsets: the year last looked at, its transitions and their offsets.</summary>
internal struct ZoneCursor
{
    internal long From;
    internal long Until;
    internal long[]? Starts;
    internal long[]? Offsets;
}

/// <summary>
/// The offsets of a zone, a year at a time: the transitions of a year are found the first time an
/// instant of it is met, a day's offset at a time and a bisection where two days differ; an instant's
/// offset is then a look among the two or three intervals of its year.
/// </summary>
internal sealed class ZoneOffsets
{
    private static readonly ConcurrentDictionary<string, ZoneOffsets> Zones = new ConcurrentDictionary<string, ZoneOffsets>(StringComparer.Ordinal);

    private readonly TimeZoneInfo _zone;
    private readonly ConcurrentDictionary<long, (long[] Starts, long[] Offsets)> _years = new ConcurrentDictionary<long, (long[], long[])>();

    // The year's transitions as the cache makes them, a delegate made once: the method group made one at each year a
    // cursor entered, 55 to 60 bytes a value of instants in no order over fifty years.
    private readonly Func<long, (long[] Starts, long[] Offsets)> _transitions;

    private ZoneOffsets(TimeZoneInfo zone)
    {
        _zone = zone;
        Only = zone.GetAdjustmentRules().Length == 0 ? zone.BaseUtcOffset : null;
        _transitions = Transitions;
    }

    /// <summary>The offset of a zone that never had another; null for one that changes it.</summary>
    internal TimeSpan? Only { get; }

    /// <summary>
    /// The offsets of <paramref name="zone"/>, kept by its id: the system's zones are one instance an id. A zone made under
    /// an id another zone of other rules holds, by <see cref="TimeZoneInfo.CreateCustomTimeZone(string, TimeSpan, string, string)"/>,
    /// gets offsets of its own rather than the first one's.
    /// </summary>
    internal static ZoneOffsets For(TimeZoneInfo zone)
    {
        ZoneOffsets offsets = Zones.GetOrAdd(zone.Id, static (_, made) => new ZoneOffsets(made), zone);
        return ReferenceEquals(offsets._zone, zone) || offsets._zone.HasSameRules(zone) ? offsets : new ZoneOffsets(zone);
    }

    /// <summary>The zone's offset at <paramref name="instant"/>, in the instant's ticks.</summary>
    internal long OffsetAt(long instant, long second, ref ZoneCursor cursor) => OffsetSeconds(Civil.FloorDiv(instant, second), ref cursor) * second;

    /// <summary>
    /// The instant a local start <paramref name="local"/> is: with the value's own offset where the
    /// zone has that offset there, which keeps the two hours of an autumn's repeated hour apart; with
    /// the zone's offset there otherwise, a day's start before a transition the day holds.
    /// </summary>
    internal long Back(long local, long offset, long second, ref ZoneCursor cursor)
    {
        long utc = local - offset;
        long found = OffsetAt(utc, second, ref cursor);
        if (found == offset)
        {
            return utc;
        }

        long other = local - found;
        return OffsetAt(other, second, ref cursor) == found ? other : utc;
    }

    /// <summary>
    /// The first instant past <paramref name="instant"/> at which the zone's offset changes, in the instant's ticks: of its
    /// year, or else of the next; <see cref="long.MaxValue"/> when neither changes it.
    /// </summary>
    internal long NextChange(long instant, long second, ref ZoneCursor cursor)
    {
        long utc = Civil.FloorDiv(instant, second);
        OffsetSeconds(utc, ref cursor);
        long[] starts = cursor.Starts!;
        for (int at = 1; at < starts.Length; at++)
        {
            if (starts[at] > utc)
            {
                return Math.Min(starts[at], long.MaxValue / second) * second;
            }
        }

        // None left in its year: the next year's first, or its start when its offset there is another.
        long last = cursor.Offsets![^1];
        long year = Civil.YearMonth(Civil.FloorDiv(utc, 86_400)).Year + 1;
        (long[] Starts, long[] Offsets) next = _years.TryGetValue(year, out (long[] Starts, long[] Offsets) known) ? known : _years.GetOrAdd(year, _transitions);
        long change = next.Offsets[0] != last ? next.Starts[0] : next.Starts.Length > 1 ? next.Starts[1] : long.MaxValue;
        return change == long.MaxValue ? long.MaxValue : Math.Min(change, long.MaxValue / second) * second;
    }

    /// <summary>
    /// The zone's offset at <paramref name="utc"/>, both in seconds, and the seconds of its year around it that the zone keeps
    /// it for, the last one left out.
    /// </summary>
    internal (long Offset, long From, long Until) Around(long utc, ref ZoneCursor cursor)
    {
        int at = Interval(utc, ref cursor);
        long[] starts = cursor.Starts!;
        return (cursor.Offsets![at], starts[at], at + 1 < starts.Length ? starts[at + 1] : cursor.Until);
    }

    /// <summary>The offset the zone itself gives at <paramref name="utcTicks"/>.</summary>
    internal TimeSpan At(long utcTicks) => _zone.GetUtcOffset(new DateTime(utcTicks, DateTimeKind.Utc));

    private long OffsetSeconds(long utc, ref ZoneCursor cursor)
    {
        int at = Interval(utc, ref cursor);
        return cursor.Offsets![at];
    }

    /// <summary>The place of <paramref name="utc"/> among the transitions of its year, which <paramref name="cursor"/> is put at.</summary>
    private int Interval(long utc, ref ZoneCursor cursor)
    {
        if (cursor.Starts is null || utc < cursor.From || utc >= cursor.Until)
        {
            long year = Civil.YearMonth(Civil.FloorDiv(utc, 86_400)).Year;
            (cursor.Starts, cursor.Offsets) = _years.TryGetValue(year, out (long[] Starts, long[] Offsets) known) ? known : _years.GetOrAdd(year, _transitions);
            cursor.From = Civil.DaysFromCivil(year, 1, 1) * 86_400;
            cursor.Until = Civil.DaysFromCivil(year + 1, 1, 1) * 86_400;
        }

        long[] starts = cursor.Starts;
        int at = starts.Length - 1;
        while (at > 0 && starts[at] > utc)
        {
            at--;
        }

        return at;
    }

    private (long[] Starts, long[] Offsets) Transitions(long year)
    {
        // The zone's rules hold between the years a DateTime holds; beyond, the nearest year's.
        int held = (int)Math.Clamp(year, 1, 9_998);
        DateTime day = new DateTime(held, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        long first = Civil.DaysFromCivil(year, 1, 1) * 86_400;
        List<long> starts = [first];
        List<long> offsets = [Offset(day)];
        while (day.Year == held)
        {
            // A day's last second is looked at too: a change that midnight undoes leaves the two midnights around it alike.
            DateTime next = day.AddDays(1);
            Cross(day, next.AddSeconds(-1));
            Cross(next.AddSeconds(-1), next);
            day = next;
        }

        return ([.. starts], [.. offsets]);

        void Cross(DateTime from, DateTime to)
        {
            long now = Offset(to);
            if (now != offsets[^1])
            {
                starts.Add(first + (long)(Bisect(from, to, offsets[^1]) - new DateTime(held, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds);
                offsets.Add(now);
            }
        }
    }

    /// <summary>The first second of (<paramref name="from"/>, <paramref name="to"/>] whose offset is not <paramref name="offset"/>.</summary>
    private DateTime Bisect(DateTime from, DateTime to, long offset)
    {
        while ((to - from).TotalSeconds > 1)
        {
            DateTime middle = from.AddSeconds(Math.Floor((to - from).TotalSeconds / 2));
            if (Offset(middle) == offset)
            {
                from = middle;
            }
            else
            {
                to = middle;
            }
        }

        return to;
    }

    private long Offset(DateTime utc) => (long)_zone.GetUtcOffset(utc).TotalSeconds;
}

/// <summary>
/// A positive width of 64 bits whose floors take a multiplication and shifts, its reciprocal worked out once: the
/// processor's division of 64 bits costs a value 1.34 ns, a column's values all floored to the same width.
/// </summary>
/// <remarks>
/// Granlund and Montgomery's unsigned division by an invariant (1994, figure 4.1), right for every dividend of 64 bits:
/// with <c>l = ceil(log2 d)</c> and <c>m = floor(2^64 (2^l - d) / d) + 1</c>, the quotient is
/// <c>(t + ((n - t) >> 1)) >> (l - 1)</c> where <c>t</c> is the high half of <c>m n</c>. A negative value is floored
/// through its complement, <c>floor(v / d) = -((-v - 1) / d) - 1</c>.
/// </remarks>
internal readonly struct FloorDivisor
{
    private readonly long _unit;
    private readonly ulong _magic;
    private readonly int _shift;
    private readonly bool _power;

    /// <summary>The divisor <paramref name="unit"/>, positive.</summary>
    internal FloorDivisor(long unit)
    {
        Debug.Assert(unit > 0, "A width is positive.");
        _unit = unit;
        if (BitOperations.IsPow2(unit))
        {
            _power = true;
            _shift = BitOperations.Log2((ulong)unit);
            return;
        }

        // A width below 2^63 that is no power of two: 2 <= l <= 63.
        int l = 64 - BitOperations.LeadingZeroCount((ulong)unit - 1);
        _magic = (ulong)((((UInt128)((1UL << l) - (ulong)unit)) << 64) / (ulong)unit) + 1;
        _shift = l - 1;
    }

    /// <summary>The quotient of <paramref name="value"/> by the width, rounded down.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ulong Quotient(ulong value)
    {
        if (_power)
        {
            return value >> _shift;
        }

        ulong high = Math.BigMul(_magic, value, out _);
        return (high + ((value - high) >> 1)) >> _shift;
    }

    /// <summary>
    /// The greatest multiple of the width at or below <paramref name="value"/>; <see cref="long.MinValue"/> when that
    /// multiple lies below it, as <see cref="Civil.FloorTo"/> answers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long Floor(long value)
    {
        long quotient = value >= 0 ? (long)Quotient((ulong)value) : -(long)Quotient((ulong)(-(value + 1))) - 1;
        long floor = unchecked(quotient * _unit);

        // Below the least value, the product comes back round above the value.
        return floor <= value ? floor : long.MinValue;
    }
}
