using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text;
using Vorticity.Expressions;
using Vorticity.Layouts;

namespace Vorticity;

/// <summary>The tool scan's names and filters, resolved against the schema of the file.</summary>
internal static class ToolPaths
{
    private const int MaxDecimalDigits = 76;

    /// <summary>The field indices of a column named by its top-level name or a <c>.</c>-separated path.</summary>
    internal static int[] Resolve(VortexSchema schema, string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        int top = schema.IndexOfName(path);
        return top >= 0 ? [top] : Resolve(schema, path.Split('.'), path);
    }

    internal static int[] Resolve(VortexSchema schema, string[] segments, string display)
    {
        int[] indices = new int[segments.Length];
        ReadOnlySpan<VortexField> fields = schema.FieldArray;
        VortexType? parent = null;
        for (int s = 0; s < segments.Length; s++)
        {
            int found = parent is null ? schema.IndexOfName(segments[s]) : parent.IndexOfField(segments[s]);
            if (found < 0)
            {
                throw new VortexSchemaException($"The file has no column '{display}'; its schema is {schema}.");
            }

            indices[s] = found;
            if (s + 1 < segments.Length)
            {
                VortexType type = Storage(fields[found].Type);
                if (type.Kind != VortexTypeKind.Struct)
                {
                    throw new VortexSchemaException($"'{display}' goes through '{segments[s]}', a column of {fields[found].Type}, which has no fields.");
                }

                parent = type;
                fields = type.Fields;
            }
        }

        return indices;
    }

    /// <summary>The type of the column <paramref name="segments"/> names.</summary>
    internal static VortexType TypeOf(VortexSchema schema, string[] segments, string display)
    {
        int[] path = Resolve(schema, segments, display);
        ReadOnlySpan<VortexField> fields = schema.FieldArray;
        VortexType type = fields[path[0]].Type;
        for (int i = 1; i < path.Length; i++)
        {
            type = Storage(type).Fields[path[i]].Type;
        }

        return type;
    }

    /// <summary>The schema of a batch projected by <paramref name="mask"/>: the kept fields, in file order, under a root as nullable as the file's.</summary>
    internal static VortexSchema Project(VortexSchema schema, FieldMask mask) =>
        mask.IsAll ? schema : VortexSchema.Of(ProjectFields(schema.FieldArray, mask), schema.RootIsNullable);

    private static VortexField[] ProjectFields(ReadOnlySpan<VortexField> fields, FieldMask mask)
    {
        List<VortexField> kept = [];
        for (int i = 0; i < mask.NamedFieldCount; i++)
        {
            int index = mask.GetNamedField(i);
            VortexField field = fields[index];
            FieldMask below = mask.Descend(index);
            VortexType storage = Storage(field.Type);
            if (!below.IsAll && storage.Kind == VortexTypeKind.Struct)
            {
                VortexType projected = VortexType.Struct(ProjectFields(storage.Fields, below));
                field = field with { Type = field.Type.IsNullable ? projected.Nullable : projected };
            }

            kept.Add(field);
        }

        return [.. kept];
    }

    /// <summary>Checks a filter against the schema and rewrites what the text could not know: a list's membership, a decimal's scale, a date written as text.</summary>
    internal static VortexExpr Check(VortexSchema schema, VortexExpr filter)
    {
        switch (filter)
        {
            case LogicalExpr logical:
                return Expr.Logical(logical.IsAnd, Check(schema, logical.Left), Check(schema, logical.Right));
            case NotExpr negation:
                return Expr.Not(Check(schema, negation.Operand));
            case NullCheckExpr check:
                Column(schema, check.Field);
                return check;
            case ComparisonExpr comparison:
            {
                VortexType type = Column(schema, comparison.Field);
                return Compare(comparison.Field, type, comparison.Op, comparison.Value);
            }

            case ColumnComparisonExpr columns:
            {
                VortexType left = Column(schema, columns.Left);
                VortexType right = Column(schema, columns.Right);
                if (!left.NonNullable.Equals(right.NonNullable))
                {
                    throw new VortexSchemaException($"'{columns.Left.Path}' is {left} and '{columns.Right.Path}' is {right}: two columns compare when their types are the same.");
                }

                return columns;
            }

            case InExpr membership:
                return Membership(membership, Column(schema, membership.Field));

            case TupleInExpr tuples:
                return Tuples(schema, tuples);

            case TypedInExpr typed:
                // Typed values, bound as the typed scan binds its own: each placed against the
                // column, without the text a set of any size would otherwise be written in.
                return Expression(typed.Field, typed.Bind(new VortexField(typed.Field.Path, Column(schema, typed.Field))));

            case StringMatchExpr match:
            {
                VortexType type = Column(schema, match.Field);
                VortexType storage = Storage(type);
                if (match.Op == StringMatchOp.Contains && storage.Kind is VortexTypeKind.List or VortexTypeKind.FixedSizeList)
                {
                    return Expr.ListContains(match.Field, match.Pattern);
                }

                if (storage.Kind is not (VortexTypeKind.Utf8 or VortexTypeKind.Binary))
                {
                    throw new VortexSchemaException($"'{match.Field.Path}' is a column of {type}; {match.Op} reads text and binary columns.");
                }

                return match;
            }

            case ListContainsExpr contains:
            {
                VortexType type = Storage(Column(schema, contains.Field));
                if (type.Kind is not (VortexTypeKind.List or VortexTypeKind.FixedSizeList))
                {
                    throw new VortexSchemaException($"'{contains.Field.Path}' is a column of {type}, not a list.");
                }

                return contains;
            }

            case Compute.VariantFilterExpr fence:
                return fence.With(CheckPath(schema, fence.Inner));

            default:
                throw new VortexSchemaException($"'{filter}' is not a predicate.");
        }
    }

    /// <summary>
    /// A leaf over paths of variant columns checked as a column's leaf is, against the type each path
    /// is read as: its column a variant, its literals placed in that type.
    /// </summary>
    private static VortexExpr CheckPath(VortexSchema schema, VortexExpr leaf)
    {
        switch (leaf)
        {
            case ComparisonExpr comparison:
                return Compare(comparison.Field, PathType(schema, comparison.Field), comparison.Op, comparison.Value);
            case InExpr membership:
                return Membership(membership, PathType(schema, membership.Field));
            case NullCheckExpr check:
                _ = PathType(schema, check.Field);
                return check;
            case StringMatchExpr match:
            {
                VortexType type = PathType(schema, match.Field);
                return type.Kind == VortexTypeKind.Utf8
                    ? match
                    : throw new VortexSchemaException($"'{match.Field.Path}' is read as {type}; {match.Op} reads text.");
            }

            case ColumnComparisonExpr columns:
            {
                VortexType left = PathType(schema, columns.Left);
                VortexType right = PathType(schema, columns.Right);
                return left.NonNullable.Equals(right.NonNullable)
                    ? columns
                    : throw new VortexSchemaException($"'{columns.Left.Path}' is {left} and '{columns.Right.Path}' is {right}: two values compare when their types are the same.");
            }

            default:
                return leaf;
        }
    }

    /// <summary>The type a path is read as, its column checked to be a variant; a column's own type for a field that is not a path.</summary>
    private static VortexType PathType(VortexSchema schema, FieldExpr field)
    {
        if (field is not Compute.VariantFieldExpr path)
        {
            return Column(schema, field);
        }

        VortexType column = Column(schema, path.Column);
        return column.Kind == VortexTypeKind.Variant
            ? Compute.VariantFieldExpr.TypeOf(path.Read)
            : throw new VortexSchemaException($"'{path.Column.Path}' is a column of {column}; a key or an index walks into a variant column.");
    }

    /// <summary>A membership with its literals placed in <paramref name="type"/>: a null, or a value the column cannot hold exactly, equals no row and leaves the set.</summary>
    private static VortexExpr Membership(InExpr membership, VortexType type)
    {
        List<FilterLiteral> literals = [];
        foreach (FilterLiteral literal in membership.Literals)
        {
            if (literal.Kind != FilterLiteralKind.Null
                && Compare(membership.Field, type, ComparisonOp.Equal, literal) is ComparisonExpr { Op: ComparisonOp.Equal } equal)
            {
                literals.Add(equal.Value);
            }
        }

        return literals.Count == 0
            ? Expr.And(new NullCheckExpr(membership.Field, isNull: true), new NullCheckExpr(membership.Field, isNull: false))
            : new InExpr(membership.Field, [.. literals]) { Projects = membership.Projects };
    }

    /// <summary>
    /// <paramref name="tuples"/> with each value placed against its column, as a set's values are: a tuple holding a value its
    /// column cannot hold matches no row, and leaves.
    /// </summary>
    private static TupleInExpr Tuples(VortexSchema schema, TupleInExpr tuples)
    {
        VortexType[] types = new VortexType[tuples.Arity];
        for (int column = 0; column < types.Length; column++)
        {
            types[column] = Column(schema, tuples.Fields[column]);
        }

        List<FilterLiteral> kept = new List<FilterLiteral>(tuples.Values.Length);
        FilterLiteral[] placed = new FilterLiteral[tuples.Arity];
        for (int t = 0; t < tuples.Count; t++)
        {
            ReadOnlySpan<FilterLiteral> values = tuples.Tuple(t);
            bool holds = true;
            for (int column = 0; column < values.Length && holds; column++)
            {
                if (values[column].Kind != FilterLiteralKind.Null
                    && Compare(tuples.Fields[column], types[column], ComparisonOp.Equal, values[column]) is ComparisonExpr { Op: ComparisonOp.Equal } equal)
                {
                    placed[column] = equal.Value;
                }
                else
                {
                    holds = false;
                }
            }

            if (holds)
            {
                kept.AddRange(placed);
            }
        }

        return new TupleInExpr(tuples.Fields, [.. kept]);
    }

    /// <summary>Refuses a value of <typeparamref name="T"/> for a column that does not take one, as a hole of an interpolated filter is refused.</summary>
    /// <exception cref="VortexSchemaException">The column does not take a <typeparamref name="T"/>.</exception>
    internal static void RequireValue<T>(VortexField column)
    {
        if (ClrShape.For<T>.Value.Kind is ClrKind.Signed or ClrKind.Unsigned or ClrKind.Float)
        {
            // A number is a value, not a span over the column's storage: any numeric column
            // takes it, and the check of the whole filter places it against the column's width
            // and type as it places a number typed inline. Only a column that is not numeric
            // refuses it, and says why in the words a member's binding would use.
            VortexType numeric = column.Type.Kind == VortexTypeKind.Extension && column.Type.StorageType is { Kind: VortexTypeKind.Primitive } storage
                ? storage
                : column.Type;
            if (numeric.Kind != VortexTypeKind.Primitive)
            {
                ClrFit.Require<T>(column.Type, $"Column '{column.Name}'", null);
            }
        }
        else
        {
            ClrFit.Require<T>(column.Type, $"Column '{column.Name}'", null);
        }
    }

    /// <summary>The column a hole of an interpolated filter is compared to: the field of the predicate the text ends in.</summary>
    /// <remarks>
    /// Before a path of a variant column, the column is the type the path is read as: its read, or
    /// for a path written without one, the type of <paramref name="hole"/>, as a literal's says.
    /// </remarks>
    /// <param name="schema">The schema that types the column.</param>
    /// <param name="text">The filter, up to the hole.</param>
    /// <param name="values">The values of the holes before this one, which the text's <c>?N</c> stand for.</param>
    /// <param name="hole">The type of the value the hole holds.</param>
    internal static VortexField ColumnBeforeHole(VortexSchema schema, string text, IReadOnlyList<FilterLiteral> values, Type? hole = null)
    {
        (string[] segments, Compute.VariantStep[] steps, Compute.VariantRead? read) = ExprText.LastPath(text, values)
            ?? throw new FormatException($"A hole follows '{text}', which names no column before it.");
        string display = string.Join('.', segments);
        VortexType type = TypeOf(schema, segments, display);
        if (steps.Length == 0 && read is null)
        {
            return new VortexField(display, type);
        }

        if (type.Kind != VortexTypeKind.Variant)
        {
            throw new VortexSchemaException($"'{display}' is a column of {type}; a key or an index walks into a variant column.");
        }

        Compute.VariantRead chosen = read ?? (hole is null ? ClrKind.Unsupported : ClrShape.Of(hole).Kind) switch
        {
            ClrKind.Signed or ClrKind.Unsigned => Compute.VariantRead.AsInt64,
            ClrKind.Float => Compute.VariantRead.AsDouble,
            ClrKind.String => Compute.VariantRead.AsString,
            ClrKind.Bool => Compute.VariantRead.AsBool,
            _ => throw new FormatException(
                $"The hole after '{display}{string.Concat(steps)}' says nothing of what the path is read as: write .AsInt64(), .AsTimestamp() or another read after it."),
        };

        return new VortexField(display + string.Concat(steps), Compute.VariantFieldExpr.TypeOf(chosen));
    }

    /// <summary>A decimal hole as a literal at the column's scale, refused when it has more digits than the scale.</summary>
    internal static FilterLiteral ExactDecimal<T>(ColumnSym target, T value)
    {
        Predicate exact = SymLowering.Compare(target, ComparisonOp.Equal, value);
        if (exact.Node is ComparisonExpr comparison)
        {
            return comparison.Value;
        }

        throw new VortexSchemaException($"{value} has more digits after the point than '{target.Field.Path}', of {target.Type}, keeps.");
    }

    private static VortexType Column(VortexSchema schema, FieldExpr field) =>
        TypeOf(schema, field.Segments ?? field.Path.Split('.'), field.Path);

    private static VortexExpr Compare(FieldExpr field, VortexType type, ComparisonOp op, FilterLiteral literal)
    {
        if (literal.Kind == FilterLiteralKind.Null)
        {
            return new ComparisonExpr(field, op, literal);
        }

        if (Storage(type).Kind == VortexTypeKind.Decimal)
        {
            if (!TryNumber(literal, out BigInteger mantissa, out int scale))
            {
                throw new VortexSchemaException(
                    $"'{field.Path}' is a column of {type} and the filter compares it with {Describe(literal)} that is not a decimal number.");
            }

            return Expression(field, SymLowering.CompareDecimal(new ColumnSym(field, Storage(type), null, null, -1, []), op, mantissa, scale));
        }

        if (TryInstant(field, type, literal, out ColumnSym? column, out SymLowering.Placement at))
        {
            return Expression(field, SymLowering.CompareAt(column, op, at));
        }

        if (!Convert(field, type, literal, out FilterLiteral converted))
        {
            throw new VortexSchemaException(
                $"'{field.Path}' is a column of {type} and the filter compares it with {Describe(literal)}; no comparison relates the two.");
        }

        return new ComparisonExpr(field, op, converted);
    }

    /// <summary>A lowered predicate as an expression: one that holds for no row, or for every row with a value, spelled on the field.</summary>
    private static VortexExpr Expression(FieldExpr field, Predicate lowered) =>
        lowered.Node ?? (lowered.IsNone
            ? Expr.And(new NullCheckExpr(field, isNull: true), new NullCheckExpr(field, isNull: false))
            : new NullCheckExpr(field, isNull: false));

    /// <summary>
    /// A text time or instant compared with a time or timestamp column, placed among the stored
    /// values: text finer than the column's unit falls between two of them, and compares against
    /// the neighbour on its side rather than a truncated value.
    /// </summary>
    private static bool TryInstant(FieldExpr field, VortexType type, FilterLiteral literal, [NotNullWhen(true)] out ColumnSym? column, out SymLowering.Placement at)
    {
        column = null;
        at = default;
        if (literal.Kind != FilterLiteralKind.Bytes || type.Kind != VortexTypeKind.Extension)
        {
            return false;
        }

        string text = Encoding.UTF8.GetString(literal.BytesValue);
        ColumnSym target = new ColumnSym(field, type, null, null, -1, []);
        switch (type.ExtensionId)
        {
            case ExtensionIds.Time when TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out TimeOnly time):
                at = SymLowering.Place(target, ClrShape.For<TimeOnly>.Value, time);
                break;
            case ExtensionIds.Timestamp when DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset instant):
                at = SymLowering.Place(target, ClrShape.For<DateTimeOffset>.Value, instant);
                break;
            default:
                return false;
        }

        column = target;
        return true;
    }

    /// <summary>A literal in the column's domain: a text date made storage units, a text uuid made bytes; false when the two cannot compare.</summary>
    private static bool Convert(FieldExpr field, VortexType type, FilterLiteral literal, out FilterLiteral converted)
    {
        converted = literal;
        VortexType storage = Storage(type);
        if (literal.Kind == FilterLiteralKind.Bytes && type.Kind == VortexTypeKind.Extension)
        {
            string text = Encoding.UTF8.GetString(literal.BytesValue);
            ColumnSym column = new ColumnSym(field, type, null, null, -1, []);
            switch (type.ExtensionId)
            {
                case ExtensionIds.Date when DateOnly.TryParse(text, CultureInfo.InvariantCulture, out DateOnly date):
                    converted = SymLowering.Literal(column, ClrShape.For<DateOnly>.Value, date);
                    return true;
                case ExtensionIds.Uuid when Guid.TryParse(text, out Guid uuid):
                    converted = SymLowering.Literal(column, ClrShape.For<Guid>.Value, uuid);
                    return true;
            }
        }

        return (storage.Kind, literal.Kind) switch
        {
            (VortexTypeKind.Bool, FilterLiteralKind.Bool) => true,
            (VortexTypeKind.Primitive, FilterLiteralKind.Signed or FilterLiteralKind.Unsigned or FilterLiteralKind.Float) => true,
            (VortexTypeKind.Utf8 or VortexTypeKind.Binary, FilterLiteralKind.Bytes) => true,
            (VortexTypeKind.FixedSizeList, FilterLiteralKind.Bytes) => type.ExtensionId == ExtensionIds.Uuid,
            (VortexTypeKind.Null, _) => true,
            _ => false,
        };
    }

    /// <summary>
    /// A number of the filter as the decimal the text wrote, <paramref name="mantissa"/> ×
    /// 10^-<paramref name="scale"/>. A float literal goes through its shortest round-trip text,
    /// because the exact value of the double is not what was typed: <c>99.9996</c> is
    /// <c>99.99960000000000093…</c> as a double. Quoted text is read exactly, whatever its digits.
    /// </summary>
    private static bool TryNumber(FilterLiteral literal, out BigInteger mantissa, out int scale)
    {
        scale = 0;
        switch (literal.Kind)
        {
            case FilterLiteralKind.Signed:
                mantissa = literal.SignedValue;
                return true;
            case FilterLiteralKind.Unsigned:
                mantissa = literal.UnsignedValue;
                return true;
            case FilterLiteralKind.Float:
                return TryParseNumber(literal.FloatValue.ToString("R", CultureInfo.InvariantCulture), out mantissa, out scale);
            case FilterLiteralKind.Bytes:
                return TryParseNumber(Encoding.UTF8.GetString(literal.BytesValue), out mantissa, out scale);
            default:
                mantissa = default;
                return false;
        }
    }

    /// <summary>Reads <c>[-+]digits[.digits][e[-+]digits]</c> exactly.</summary>
    private static bool TryParseNumber(ReadOnlySpan<char> text, out BigInteger mantissa, out int scale)
    {
        mantissa = default;
        scale = 0;
        text = text.Trim();
        int exponentAt = text.IndexOfAny('e', 'E');
        int exponent = 0;
        if (exponentAt >= 0)
        {
            // A decimal holds at most 76 digits, so a larger exponent names no value a column holds.
            if (!int.TryParse(text[(exponentAt + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent)
                || exponent is < -MaxDecimalDigits * 2 or > MaxDecimalDigits * 2)
            {
                return false;
            }

            text = text[..exponentAt];
        }

        bool negative = text.StartsWith('-');
        if (negative || text.StartsWith('+'))
        {
            text = text[1..];
        }

        int point = text.IndexOf('.');
        ReadOnlySpan<char> whole = point < 0 ? text : text[..point];
        ReadOnlySpan<char> fraction = point < 0 ? default : text[(point + 1)..];
        if (whole.Length + fraction.Length == 0 || whole.ContainsAnyExceptInRange('0', '9') || fraction.ContainsAnyExceptInRange('0', '9'))
        {
            return false;
        }

        int count = whole.Length + fraction.Length;
        Span<char> digits = count <= 128 ? stackalloc char[128] : new char[count];
        digits = digits[..count];
        whole.CopyTo(digits);
        fraction.CopyTo(digits[whole.Length..]);
        mantissa = BigInteger.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        scale = fraction.Length - exponent;
        if (scale < 0)
        {
            mantissa *= BigInteger.Pow(10, -scale);
            scale = 0;
        }

        if (negative)
        {
            mantissa = -mantissa;
        }

        return true;
    }

    private static string Describe(FilterLiteral literal) => literal.Kind switch
    {
        FilterLiteralKind.Bool => "a boolean",
        FilterLiteralKind.Signed or FilterLiteralKind.Unsigned => "an integer",
        FilterLiteralKind.Float => "a float",
        _ => "text",
    };

    private static VortexType Storage(VortexType type)
    {
        while (type.Kind == VortexTypeKind.Extension && type.StorageType is { } storage)
        {
            type = storage;
        }

        return type;
    }
}
