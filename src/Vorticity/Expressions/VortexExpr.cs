using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Compute;

namespace Vorticity.Expressions;

/// <summary>What an <see cref="VortexExpr"/> node is.</summary>
internal enum ExprKind : byte
{
    /// <summary>A named column, possibly a nested path.</summary>
    Field = 0,

    /// <summary>A constant.</summary>
    Literal = 1,

    /// <summary>A comparison between a field and a literal.</summary>
    Comparison = 2,

    /// <summary><c>AND</c> or <c>OR</c>.</summary>
    Logical = 3,

    /// <summary><c>NOT</c>.</summary>
    Not = 4,

    /// <summary>Whether a column is null, or is not null.</summary>
    NullCheck = 5,

    /// <summary><c>IN</c> over a literal set.</summary>
    In = 6,

    /// <summary><c>StartsWith</c>, <c>Contains</c> or <c>Like</c> over bytes.</summary>
    StringMatch = 7,

    /// <summary>Whether a list holds an element equal to a literal.</summary>
    ListContains = 8,

    /// <summary>A binary comparison of two columns of the same type.</summary>
    ColumnComparison = 9,

    /// <summary>
    /// <c>IN</c> over typed values not yet bound to their column, which a scan binds into an
    /// <see cref="In"/> when it takes the filter.
    /// </summary>
    TypedIn = 10,

    /// <summary>
    /// A predicate over paths of variant columns, fenced from every pruner: evaluated, and its
    /// columns read, but never ruled on by a statistic of the variant column.
    /// </summary>
    VariantPath = 11,

    /// <summary>
    /// <c>(a, b) IN ((1, 'x'), (2, 'y'))</c>: several columns' values against a set of tuples, which
    /// no pruner rules on and the evaluator answers by a hashed set of the tuples.
    /// </summary>
    TupleIn = 12,
}

/// <summary>The three byte-pattern predicates a filter can apply to a column.</summary>
/// <remarks>
/// The comparison is bytewise, which for UTF-8 is code-point order, and <c>_</c> in a
/// <see cref="Like"/> pattern matches one character of a utf8 column and one byte of a binary one.
/// Case folding would need a definition of "case" for UTF-8 that the library does not carry, so
/// every operator here is case-sensitive.
/// </remarks>
internal enum StringMatchOp : byte
{
    /// <summary>The value's bytes begin with the pattern; every value begins with an empty one.</summary>
    StartsWith = 0,

    /// <summary>The pattern occurs somewhere in the value; an empty pattern always does.</summary>
    Contains = 1,

    /// <summary>The SQL wildcard match: <c>%</c> any run, <c>_</c> any one character (byte, in binary), the escape quotes either.</summary>
    Like = 2,

    /// <summary>
    /// The pattern, one word, is a whole word of the value: no letter, digit or non-ASCII byte just before it nor just after
    /// it (spec G, 6), which the token index answers.
    /// </summary>
    Token = 3,
}

/// <summary>The comparison operators a filter admits.</summary>
internal enum ComparisonOp : byte
{
    /// <summary><c>=</c>.</summary>
    Equal = 0,

    /// <summary><c>!=</c>.</summary>
    NotEqual = 1,

    /// <summary><c>&lt;</c>.</summary>
    Less = 2,

    /// <summary><c>&lt;=</c>.</summary>
    LessOrEqual = 3,

    /// <summary><c>&gt;</c>.</summary>
    Greater = 4,

    /// <summary><c>&gt;=</c>.</summary>
    GreaterOrEqual = 5,
}

/// <summary>
/// A value read from a column, by the column's dotted path: the column itself (<see cref="ColumnFieldExpr"/>), or a value
/// made from it, a path into a variant, a function of the column, a result of a group by.
/// </summary>
/// <remarks>
/// Only a <see cref="ColumnFieldExpr"/> holds the column's own values, so only it can be judged by the column's statistics,
/// zone maps or partition values: its type says so where a test of another field's would forget a kind of field.
/// </remarks>
internal abstract class FieldExpr : VortexExpr
{
    // An empty segment is the schema's business, not this constructor's: a field name may be
    // empty, so nothing is refused here and a path that names nothing fails at the scan, which
    // holds the schema and can say which path was unknown. A field whose name contains a dot is
    // unreachable through this grammar, as it is through a projection path, and by design: both
    // invent no escaping syntax and leave field indices as the way in.
    private protected FieldExpr(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        Path = path;

        // Split and encode once, here, because resolving the path happens per batch and
        // DType.IndexOfField takes UTF-8: doing it there would put a string split and an encode on
        // a code path that must not allocate at all. Each segment is encoded straight out of the
        // path, so the reference costs its encoded names and their array and no string besides.
        ReadOnlySpan<char> rest = path;
        SegmentsUtf8 = new byte[rest.Count('.') + 1][];
        for (int i = 0; i < SegmentsUtf8.Length; i++)
        {
            int dot = rest.IndexOf('.');
            SegmentsUtf8[i] = Utf8(dot < 0 ? rest : rest[..dot]);
            rest = dot < 0 ? default : rest[(dot + 1)..];
        }
    }

    /// <summary>A column reference by its field names, one per struct level: a name may hold a dot.</summary>
    private protected FieldExpr(string[] segments)
    {
        ArgumentNullException.ThrowIfNull(segments);
        Path = string.Join('.', segments);
        Segments = segments;
        SegmentsUtf8 = new byte[segments.Length][];
        for (int i = 0; i < segments.Length; i++)
        {
            SegmentsUtf8[i] = Utf8(segments[i]);
        }
    }

    /// <summary>A field name as UTF-8; the empty name shares the empty array.</summary>
    private static byte[] Utf8(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty)
        {
            return [];
        }

        byte[] bytes = new byte[System.Text.Encoding.UTF8.GetByteCount(name)];
        System.Text.Encoding.UTF8.GetBytes(name, bytes);
        return bytes;
    }

    /// <summary>The names, one per struct level, when the reference was built from them; null for a parsed path.</summary>
    internal string[]? Segments { get; }

    /// <summary>The dotted path, e.g. <c>payload.size</c>.</summary>
    public string Path { get; }

    /// <summary>What makes two references one value: the path, and the function a value expression applies to it.</summary>
    internal virtual string Key => Path;

    /// <summary>The path's segments as UTF-8, encoded once at construction.</summary>
    internal byte[][] SegmentsUtf8 { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.Field;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        paths.Add(Path);
    }
}

/// <summary>A column of the schema, by its dotted path or its names: the field whose values are the column's own.</summary>
internal sealed class ColumnFieldExpr : FieldExpr
{
    /// <summary>The column at <paramref name="path"/>, its names split at each dot.</summary>
    internal ColumnFieldExpr(string path)
        : base(path)
    {
    }

    /// <summary>The column of these names, one per struct level: a name may hold a dot.</summary>
    internal ColumnFieldExpr(string[] segments)
        : base(segments)
    {
    }
}

/// <summary>A constant operand.</summary>
internal sealed class LiteralExpr : VortexExpr
{
    internal LiteralExpr(FilterLiteral value) => Value = value;

    /// <summary>The constant.</summary>
    public FilterLiteral Value { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.Literal;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) =>
        ArgumentNullException.ThrowIfNull(paths);
}

/// <summary>A field compared against a literal.</summary>
/// <remarks>
/// <see cref="Field"/> is always the left operand of <see cref="Op"/>, whichever way the caller
/// wrote it: <c>Expr.Lt(Expr.Literal(3), Expr.Field("x"))</c> becomes <c>x &gt; 3</c>. Normalizing
/// at construction is what keeps the evaluator and the pruner from each having to handle both.
/// </remarks>
internal sealed class ComparisonExpr : VortexExpr
{
    internal ComparisonExpr(FieldExpr field, ComparisonOp op, FilterLiteral value)
    {
        Field = field;
        Op = op;
        Value = value;
    }

    /// <summary>The column.</summary>
    public FieldExpr Field { get; }

    /// <summary>The operator, with the field on the left.</summary>
    public ComparisonOp Op { get; }

    /// <summary>The constant.</summary>
    public FilterLiteral Value { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.Comparison;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) => Field.CollectFields(paths);
}

/// <summary><c>AND</c> or <c>OR</c> over two operands.</summary>
internal sealed class LogicalExpr : VortexExpr
{
    /// <summary>What <see cref="JoinHeight"/> adds to the height of a node of a run joined balanced: past any height the evaluator takes.</summary>
    private const int BalancedMark = 128;

    private readonly int _joinHeight;

    /// <param name="isAnd"><see langword="true"/> for <c>AND</c>.</param>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <param name="height">The node's height, which the caller has taken and checked against the evaluator's depth.</param>
    /// <param name="balanced">Whether the node is of a run of its operator joined as a balanced tree.</param>
    internal LogicalExpr(bool isAnd, VortexExpr left, VortexExpr right, int height, bool balanced)
    {
        IsAnd = isAnd;
        Left = left;
        Right = right;
        _joinHeight = balanced ? height + BalancedMark : height;
    }

    internal override int Height => _joinHeight & (BalancedMark - 1);

    /// <summary>
    /// Whether the node is of a run of its operator joined as a balanced tree, which a join then
    /// keeps balanced rather than leaning a node over it.
    /// </summary>
    internal bool Balanced => _joinHeight >= BalancedMark;

    /// <summary>
    /// The height, or past any height the evaluator takes for a node of a run joined balanced: the
    /// one figure a join reads of a side to know that a node over it as it is will do.
    /// </summary>
    internal int JoinHeight => _joinHeight;

    /// <summary><see langword="true"/> for <c>AND</c>, <see langword="false"/> for <c>OR</c>.</summary>
    public bool IsAnd { get; }

    /// <summary>The left operand.</summary>
    public VortexExpr Left { get; }

    /// <summary>The right operand.</summary>
    public VortexExpr Right { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.Logical;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths)
    {
        Left.CollectFields(paths);
        Right.CollectFields(paths);
    }
}

/// <summary><c>NOT</c> over one operand.</summary>
internal sealed class NotExpr : VortexExpr
{
    internal NotExpr(VortexExpr operand)
    {
        _ = ExprDepth.Over(operand, operand);
        Operand = operand;
    }

    /// <summary>The negated operand.</summary>
    public VortexExpr Operand { get; }

    /// <remarks>
    /// Counted down the operand rather than kept in a field every negation would carry: a run of
    /// negations is no longer than the evaluator's depth.
    /// </remarks>
    internal override int Height => Operand.Height + 1;

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.Not;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) => Operand.CollectFields(paths);
}

/// <summary>The bound on how deep a filter nests, checked as each level is built.</summary>
/// <remarks>
/// Every walk over a filter recurses, so one nested deeper than the evaluator takes is refused where
/// it is built rather than where a walk runs out of stack, which ends the process.
/// </remarks>
internal static class ExprDepth
{
    /// <summary>The height of a node over <paramref name="left"/> and <paramref name="right"/>.</summary>
    /// <exception cref="ArgumentException">The node would nest deeper than the evaluator takes.</exception>
    internal static int Over(VortexExpr left, VortexExpr right)
    {
        int height = Math.Max(left.Height, right.Height) + 1;
        if (height > FilterEvaluator.MaxDepth)
        {
            ThrowTooDeep();
        }

        return height;
    }

    /// <summary>Whether a node over <paramref name="left"/> and <paramref name="right"/> would nest too deep.</summary>
    internal static bool TooDeep(VortexExpr left, VortexExpr right) =>
        Math.Max(left.Height, right.Height) >= FilterEvaluator.MaxDepth;

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowTooDeep() =>
        throw new ArgumentException($"A filter expression nests deeper than {FilterEvaluator.MaxDepth} levels.");
}

/// <summary><c>is null</c> or <c>is not null</c>.</summary>
/// <remarks>
/// Never yields <c>unknown</c>, which is what makes it the one predicate a zone of nothing but
/// nulls can still satisfy.
/// </remarks>
internal sealed class NullCheckExpr : VortexExpr
{
    internal NullCheckExpr(FieldExpr field, bool isNull)
    {
        Field = field;
        IsNull = isNull;
    }

    /// <summary>The column.</summary>
    public FieldExpr Field { get; }

    /// <summary><see langword="true"/> for <c>is null</c>.</summary>
    public bool IsNull { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.NullCheck;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) => Field.CollectFields(paths);
}

/// <summary><c>IN</c> over a set of literals.</summary>
internal sealed class InExpr : VortexExpr
{
    internal InExpr(FieldExpr field, FilterLiteral[] values)
    {
        Field = field;
        Values = values;
    }

    /// <summary>The column.</summary>
    public FieldExpr Field { get; }

    /// <summary>The candidate values, in the order given.</summary>
    public IReadOnlyList<FilterLiteral> Values { get; }

    /// <summary>The candidates, without the interface indirection.</summary>
    internal FilterLiteral[] Literals => (FilterLiteral[])Values;

    /// <summary>The tuples whose column's values the set is, written beside them (<see cref="TupleInExpr.Of"/>); null for a set of its own.</summary>
    internal TupleInExpr? Projects { get; init; }

    /// <summary>
    /// The candidates hashed for a column of <paramref name="kind"/>, made at the first ask and kept with the expression,
    /// null when an OR of equalities is the better answer: an evaluator a file made them again for every object a
    /// question read. A set is not changed once made, so the lanes share it.
    /// </summary>
    internal Compute.CandidateSet? SetFor(Compute.CandidateKind kind)
    {
        System.Runtime.CompilerServices.StrongBox<Compute.CandidateSet?>?[] sets =
            _sets ?? System.Threading.Interlocked.CompareExchange(ref _sets, new System.Runtime.CompilerServices.StrongBox<Compute.CandidateSet?>?[16], null) ?? _sets;
        ref System.Runtime.CompilerServices.StrongBox<Compute.CandidateSet?>? slot = ref sets[(int)kind & 15];
        System.Runtime.CompilerServices.StrongBox<Compute.CandidateSet?>? made = System.Threading.Volatile.Read(ref slot);
        if (made is null)
        {
            made = new System.Runtime.CompilerServices.StrongBox<Compute.CandidateSet?>(Compute.CandidateSet.For(Literals, kind));
            made = System.Threading.Interlocked.CompareExchange(ref slot, made, null) ?? made;
        }

        return made.Value;
    }

    private System.Runtime.CompilerServices.StrongBox<Compute.CandidateSet?>?[]? _sets;

    /// <summary>
    /// The candidates' bytes as a column whose keys are <paramref name="layout"/> stores them, as <paramref name="encode"/>
    /// gives them, kept with the expression for the layout last asked: a question asks them of every object whose index says
    /// where its values lie. Shared by the lanes, and changed by none; null when a candidate has none.
    /// </summary>
    internal List<byte[]>? StoredFor(Indexes.KeyLayout layout, Func<FilterLiteral[], Indexes.KeyLayout, List<byte[]>?> encode)
    {
        if (System.Threading.Volatile.Read(ref _stored) is { } held && held.Layout == layout)
        {
            return held.Values;
        }

        Stored made = new Stored(layout, encode(Literals, layout));
        System.Threading.Volatile.Write(ref _stored, made);
        return made.Values;
    }

    private Stored? _stored;

    private sealed record Stored(Indexes.KeyLayout Layout, List<byte[]>? Values);

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.In;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) => Field.CollectFields(paths);
}

/// <summary>
/// <c>IN</c> over typed values that only the column's type turns into literals: a scan binds it when
/// it takes the filter, as it binds a hole of an interpolated filter, and nothing past that sees it.
/// </summary>
internal abstract class TypedInExpr : VortexExpr
{
    private protected TypedInExpr(FieldExpr field) => Field = field;

    /// <summary>The column.</summary>
    public FieldExpr Field { get; }

    /// <summary>The values.</summary>
    internal abstract int Count { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.TypedIn;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) => Field.CollectFields(paths);

    /// <summary>
    /// The membership of the values <paramref name="column"/> holds exactly, as the typed scan
    /// lowers its own: a null, or a value the column cannot hold, matches no row.
    /// </summary>
    /// <exception cref="VortexSchemaException">The column does not take values of this type.</exception>
    internal abstract Predicate Bind(VortexField column);

    /// <summary>Value <paramref name="index"/> as the filter grammar writes a literal, for the text of the filter.</summary>
    internal abstract FilterLiteral Shown(int index);
}

/// <summary>A <see cref="TypedInExpr"/> over values of <typeparamref name="T"/>, copied when it is built.</summary>
internal sealed class TypedInExpr<T> : TypedInExpr
{
    private readonly T[] _values;

    internal TypedInExpr(FieldExpr field, T[] values)
        : base(field) => _values = values;

    /// <inheritdoc/>
    internal override int Count => _values.Length;

    /// <inheritdoc/>
    internal override Predicate Bind(VortexField column)
    {
        ToolPaths.RequireValue<T>(column);
        return SymLowering.In(new ColumnSym(Field, column.Type, null, null, -1, []), _values);
    }

    /// <inheritdoc/>
    internal override FilterLiteral Shown(int index) => _values[index] switch
    {
        null => FilterLiteral.Null,
        bool value => FilterLiteral.From(value),
        string value => FilterLiteral.From(value),
        byte[] value => FilterLiteral.From(value),
        double value => FilterLiteral.From(value),
        float value => FilterLiteral.From(value),
        Half value => FilterLiteral.From((double)value),
        long value => FilterLiteral.From(value),
        int value => FilterLiteral.From(value),
        short value => FilterLiteral.From(value),
        sbyte value => FilterLiteral.From(value),
        nint value => FilterLiteral.From(value),
        ulong value => FilterLiteral.From(value),
        uint value => FilterLiteral.From(value),
        ushort value => FilterLiteral.From(value),
        byte value => FilterLiteral.From(value),
        nuint value => FilterLiteral.From(value),
        IFormattable value => FilterLiteral.From(value.ToString(null, CultureInfo.InvariantCulture)),
        object value => FilterLiteral.From(value.ToString() ?? string.Empty),
    };
}

/// <summary>
/// <c>(a, b) IN ((1, 'x'), (2, 'y'))</c> over columns: whether a row's values of <see cref="Fields"/> are, together, one of
/// the tuples. A tuple that holds a null matches no row, and leaves the set when it is built. A row with a null value is
/// unknown where a tuple holds its other values, and false otherwise, as the <c>OR</c> of the tuples' equalities says.
/// </summary>
/// <remarks>
/// No pruner knows the node: a statistic of one column cannot rule on a tuple, and each pruner keeps every row for it.
/// <see cref="Of"/> writes beside it each column's set of the tuples' values, by which the columns' structures prune; the
/// sparse index of a dataset's key reads the tuples themselves on the key's leading columns.
/// </remarks>
internal sealed class TupleInExpr : VortexExpr
{
    /// <summary>The columns a tuple holds at most.</summary>
    internal const int MostColumns = 8;

    // The set the evaluator probes, built for the kinds of the columns it met first, and rebuilt for others.
    private Prepared? _prepared;

    internal TupleInExpr(FieldExpr[] fields, FilterLiteral[] values)
    {
        Fields = fields;
        Values = values;
    }

    /// <summary>The columns, in the order of a tuple's values.</summary>
    internal FieldExpr[] Fields { get; }

    /// <summary>The tuples, end to end: tuple <c>t</c>'s value of column <c>j</c> at <c>t × Arity + j</c>.</summary>
    internal FilterLiteral[] Values { get; }

    /// <summary>The columns of a tuple.</summary>
    internal int Arity => Fields.Length;

    /// <summary>The tuples.</summary>
    internal int Count => Values.Length / Fields.Length;

    /// <summary>Tuple <paramref name="tuple"/>'s values.</summary>
    internal ReadOnlySpan<FilterLiteral> Tuple(int tuple) => Values.AsSpan(tuple * Arity, Arity);

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.TupleIn;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths)
    {
        foreach (FieldExpr field in Fields)
        {
            field.CollectFields(paths);
        }
    }

    /// <summary>The same tuples over other references to the columns: their names in an object of a dataset.</summary>
    internal TupleInExpr Over(FieldExpr[] fields) => new TupleInExpr(fields, Values);

    /// <summary>
    /// The rows whose values of <paramref name="fields"/> are one of the tuples <paramref name="values"/> holds end to end,
    /// with each column's set of the tuples' values beside them: the sets prune, the tuples answer each row. A tuple that
    /// holds a null leaves; with none left, the tuples alone, which keep no row.
    /// </summary>
    /// <exception cref="ArgumentException">Fewer than two columns or more than <see cref="MostColumns"/>, or values that are not tuples of them.</exception>
    internal static VortexExpr Of(FieldExpr[] fields, ReadOnlySpan<FilterLiteral> values)
    {
        if (fields.Length is < 2 or > MostColumns || values.Length % fields.Length != 0)
        {
            throw new ArgumentException($"A tuple holds 2 to {MostColumns} columns, and the values are tuples of them.", nameof(fields));
        }

        List<FilterLiteral> kept = new List<FilterLiteral>(values.Length);
        HashSet<FilterLiteral>[] sets = new HashSet<FilterLiteral>[fields.Length];
        for (int column = 0; column < sets.Length; column++)
        {
            sets[column] = [];
        }

        for (int at = 0; at < values.Length; at += fields.Length)
        {
            ReadOnlySpan<FilterLiteral> tuple = values.Slice(at, fields.Length);
            bool holdsNull = false;
            foreach (FilterLiteral value in tuple)
            {
                holdsNull |= value.Kind == FilterLiteralKind.Null;
            }

            if (holdsNull)
            {
                continue;
            }

            for (int column = 0; column < tuple.Length; column++)
            {
                kept.Add(tuple[column]);
                sets[column].Add(tuple[column]);
            }
        }

        TupleInExpr tuples = new TupleInExpr(fields, [.. kept]);
        if (kept.Count == 0)
        {
            return tuples;
        }

        VortexExpr filter = tuples;
        for (int column = 0; column < fields.Length; column++)
        {
            filter = Expr.And(filter, new InExpr(fields[column], [.. sets[column]]) { Projects = tuples });
        }

        return filter;
    }

    /// <summary>The set the evaluator probes for columns of <paramref name="kinds"/>; null when one kind has no set, the tuples then compared one by one.</summary>
    internal TupleSet? SetFor(ReadOnlySpan<CandidateKind> kinds)
    {
        if (System.Threading.Volatile.Read(ref _prepared) is { } held && held.Kinds.AsSpan().SequenceEqual(kinds))
        {
            return held.Set;
        }

        Prepared made = new Prepared(kinds.ToArray(), TupleSet.TryBuild(this, kinds));
        System.Threading.Volatile.Write(ref _prepared, made);
        return made.Set;
    }

    private sealed record Prepared(CandidateKind[] Kinds, TupleSet? Set);
}

/// <summary>A field matched against a byte pattern.</summary>
/// <remarks>
/// A null value yields <c>unknown</c>, as a comparison does, so a null row never satisfies one of
/// these and never satisfies its negation either.
/// </remarks>
internal sealed class StringMatchExpr : VortexExpr
{
    internal StringMatchExpr(FieldExpr field, StringMatchOp op, FilterLiteral pattern, byte escape)
    {
        Field = field;
        Op = op;
        Pattern = pattern;
        Escape = escape;
    }

    /// <summary>The column; it must be utf8 or binary, or an extension over one.</summary>
    public FieldExpr Field { get; }

    /// <summary>Which of the three predicates.</summary>
    public StringMatchOp Op { get; }

    /// <summary>The pattern, always a <see cref="FilterLiteralKind.Bytes"/> literal.</summary>
    public FilterLiteral Pattern { get; }

    /// <summary>The byte that quotes a wildcard, for <see cref="StringMatchOp.Like"/>.</summary>
    public byte Escape { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.StringMatch;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) => Field.CollectFields(paths);
}

/// <summary>A list column tested for an element equal to a literal.</summary>
/// <remarks>
/// The reference's <c>vortex.list.contains</c> with a constant needle, and the question a Bloom
/// filter over a list's elements answers. Three-valued like a comparison, with one rule of its
/// own: a null list is <c>unknown</c>, and so is every row under a null literal; otherwise the row
/// is <c>true</c> when an element equals the literal under the comparison kernels' equality (IEEE
/// for floats, so a NaN matches nothing and the two zeros match each other) and <c>false</c> when
/// none does. A null element matches nothing and leaves the row <c>false</c> rather than unknown,
/// because the result takes the list's validity alone. An empty list is <c>false</c>.
/// </remarks>
internal sealed class ListContainsExpr : VortexExpr
{
    internal ListContainsExpr(FieldExpr field, FilterLiteral value)
    {
        Field = field;
        Value = value;
    }

    /// <summary>The list column: a list or a fixed-size list of a comparable element, or an extension over one.</summary>
    public FieldExpr Field { get; }

    /// <summary>The element sought.</summary>
    public FilterLiteral Value { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.ListContains;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths) => Field.CollectFields(paths);
}

/// <summary>Two columns of the same type compared row by row; a null on either side is unknown.</summary>
internal sealed class ColumnComparisonExpr : VortexExpr
{
    internal ColumnComparisonExpr(FieldExpr left, ComparisonOp op, FieldExpr right)
    {
        Left = left;
        Op = op;
        Right = right;
    }

    /// <summary>The column on the left of the operator.</summary>
    public FieldExpr Left { get; }

    /// <summary>The operator.</summary>
    public ComparisonOp Op { get; }

    /// <summary>The column on the right of the operator.</summary>
    public FieldExpr Right { get; }

    /// <inheritdoc/>
    internal override ExprKind Kind => ExprKind.ColumnComparison;

    /// <inheritdoc/>
    internal override void CollectFields(ICollection<string> paths)
    {
        Left.CollectFields(paths);
        Right.CollectFields(paths);
    }
}

/// <summary>Builds filter expressions.</summary>
internal static class Expr
{
    /// <summary>A column, by dotted path.</summary>
    /// <param name="path">e.g. <c>payload.size</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <remarks>
    /// The empty path is a path. A Vortex field name may be empty, so <c>""</c> names the field
    /// called <c>""</c> wherever a schema has one, exactly as <c>Project("")</c> reaches the same
    /// column; refusing it here would let one grammar accept what the other turns down. A path that
    /// names nothing is refused by the scan, which holds the schema and can say which path it was.
    /// </remarks>
    public static ColumnFieldExpr Field(string path) => new ColumnFieldExpr(path);

    /// <summary>A constant.</summary>
    /// <param name="value">The constant.</param>
    public static LiteralExpr Literal(FilterLiteral value) => new LiteralExpr(value);

    /// <summary><c>left = right</c>.</summary>
    /// <param name="left">One operand.</param>
    /// <param name="right">The other.</param>
    public static ComparisonExpr Eq(VortexExpr left, VortexExpr right) =>
        Compare(left, ComparisonOp.Equal, right);

    /// <summary><c>left != right</c>.</summary>
    /// <param name="left">One operand.</param>
    /// <param name="right">The other.</param>
    public static ComparisonExpr Ne(VortexExpr left, VortexExpr right) =>
        Compare(left, ComparisonOp.NotEqual, right);

    /// <summary><c>left &lt; right</c>.</summary>
    /// <param name="left">One operand.</param>
    /// <param name="right">The other.</param>
    public static ComparisonExpr Lt(VortexExpr left, VortexExpr right) =>
        Compare(left, ComparisonOp.Less, right);

    /// <summary><c>left &lt;= right</c>.</summary>
    /// <param name="left">One operand.</param>
    /// <param name="right">The other.</param>
    public static ComparisonExpr Le(VortexExpr left, VortexExpr right) =>
        Compare(left, ComparisonOp.LessOrEqual, right);

    /// <summary><c>left &gt; right</c>.</summary>
    /// <param name="left">One operand.</param>
    /// <param name="right">The other.</param>
    public static ComparisonExpr Gt(VortexExpr left, VortexExpr right) =>
        Compare(left, ComparisonOp.Greater, right);

    /// <summary><c>left &gt;= right</c>.</summary>
    /// <param name="left">One operand.</param>
    /// <param name="right">The other.</param>
    public static ComparisonExpr Ge(VortexExpr left, VortexExpr right) =>
        Compare(left, ComparisonOp.GreaterOrEqual, right);

    /// <summary><c>left AND right</c>.</summary>
    /// <param name="left">One operand.</param>
    /// <param name="right">The other.</param>
    /// <exception cref="ArgumentNullException">Either operand is null.</exception>
    public static LogicalExpr And(VortexExpr left, VortexExpr right) => Logical(true, left, right);

    /// <summary><c>left OR right</c>.</summary>
    /// <param name="left">One operand.</param>
    /// <param name="right">The other.</param>
    /// <exception cref="ArgumentNullException">Either operand is null.</exception>
    public static LogicalExpr Or(VortexExpr left, VortexExpr right) => Logical(false, left, right);

    /// <summary><c>NOT operand</c>.</summary>
    /// <param name="operand">The operand.</param>
    /// <exception cref="ArgumentNullException"><paramref name="operand"/> is null.</exception>
    public static NotExpr Not(VortexExpr operand)
    {
        ArgumentNullException.ThrowIfNull(operand);
        return new NotExpr(operand);
    }

    /// <summary><c>field is null</c>.</summary>
    /// <param name="field">The column.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public static NullCheckExpr IsNull(FieldExpr field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return new NullCheckExpr(field, true);
    }

    /// <summary><c>field is not null</c>.</summary>
    /// <param name="field">The column.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    public static NullCheckExpr IsNotNull(FieldExpr field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return new NullCheckExpr(field, false);
    }

    /// <summary><c>field IN (values)</c>.</summary>
    /// <param name="field">The column.</param>
    /// <param name="values">The candidates; at least one.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> or <paramref name="values"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="values"/> is empty.</exception>
    public static InExpr In(FieldExpr field, params FilterLiteral[] values)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(values);
        if (values.Length == 0)
        {
            throw new ArgumentException(
                "IN needs at least one candidate; an empty set matches nothing and is more likely " +
                "a bug than an intent.",
                nameof(values));
        }

        return new InExpr(field, (FilterLiteral[])values.Clone());
    }

    /// <summary><c>field</c> begins with <paramref name="pattern"/>.</summary>
    /// <param name="field">The column; utf8 or binary, or an extension over one.</param>
    /// <param name="pattern">The prefix, as bytes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pattern"/> is not a bytes literal.</exception>
    public static StringMatchExpr StartsWith(FieldExpr field, FilterLiteral pattern) =>
        Match(field, StringMatchOp.StartsWith, pattern, (byte)'\\');

    /// <summary><paramref name="pattern"/> occurs somewhere in <c>field</c>.</summary>
    /// <param name="field">The column; utf8 or binary, or an extension over one.</param>
    /// <param name="pattern">The needle, as bytes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pattern"/> is not a bytes literal.</exception>
    public static StringMatchExpr Contains(FieldExpr field, FilterLiteral pattern) =>
        Match(field, StringMatchOp.Contains, pattern, (byte)'\\');

    /// <summary>The SQL <c>like</c> match, <c>field like pattern</c>.</summary>
    /// <param name="field">The column; utf8 or binary, or an extension over one.</param>
    /// <param name="pattern">The pattern: <c>%</c> any run, <c>_</c> any one character of utf8, one byte of binary.</param>
    /// <param name="escape">The byte that quotes a wildcard or itself. Default <c>\</c>.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="pattern"/> is not a bytes literal.</exception>
    public static StringMatchExpr Like(
        FieldExpr field, FilterLiteral pattern, byte escape = (byte)'\\') =>
        Match(field, StringMatchOp.Like, pattern, escape);

    /// <summary><paramref name="token"/>, one word, is a whole word of <c>field</c> (spec G, 6).</summary>
    /// <param name="field">The column; utf8 or binary, or an extension over one.</param>
    /// <param name="token">The word, as bytes.</param>
    /// <exception cref="ArgumentNullException"><paramref name="field"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="token"/> is not a bytes literal of one word.</exception>
    public static StringMatchExpr HasToken(FieldExpr field, FilterLiteral token) =>
        token.Kind == FilterLiteralKind.Bytes && Indexes.Tokens.IsWord(token.BytesValue)
            ? Match(field, StringMatchOp.Token, token, (byte)'\\')
            : throw new ArgumentException("A token is one word: letters, digits and non-ASCII characters, no separator.", nameof(token));

    /// <summary><c>list</c> holds an element equal to <paramref name="value"/>.</summary>
    /// <param name="list">A list or fixed-size list column of booleans, numbers or bytes, or an extension over one.</param>
    /// <param name="value">The element sought; a null one makes every row unknown.</param>
    /// <exception cref="ArgumentNullException"><paramref name="list"/> is null.</exception>
    public static ListContainsExpr ListContains(FieldExpr list, FilterLiteral value)
    {
        ArgumentNullException.ThrowIfNull(list);
        return new ListContainsExpr(list, value);
    }

    /// <summary>
    /// Rejects the one shape these predicates cannot evaluate, when the node is built rather than
    /// during a scan - the same rule <see cref="Compare"/> applies to a column-to-column
    /// comparison.
    /// </summary>
    private static StringMatchExpr Match(
        FieldExpr field, StringMatchOp op, FilterLiteral pattern, byte escape)
    {
        ArgumentNullException.ThrowIfNull(field);
        if (pattern.Kind != FilterLiteralKind.Bytes)
        {
            throw new ArgumentException(
                $"{op} matches BYTES, so its pattern must be a bytes literal; this one is " +
                $"{pattern.Kind}. A column of any other type has no byte pattern to match.",
                nameof(pattern));
        }

        return new StringMatchExpr(field, op, pattern, escape);
    }

    /// <summary><c>left AND right</c>, or <c>OR</c>.</summary>
    /// <remarks>
    /// A node over both sides as they are while it is within the evaluator's depth and neither side
    /// is a run of the same operator joined balanced: a chain built one operand at a time leans, a
    /// node an operand. Both operators are associative, so a run whose next node would pass the
    /// depth is rebuilt balanced, once, then joined as an AVL tree joins, down the taller side's
    /// spine of the same operator and rotated back on the way up: from then on it is O(log n) high
    /// whichever way it grows, where a node over it as it leaned would be refused. The operands keep
    /// their order, which evaluation follows.
    /// </remarks>
    internal static LogicalExpr Logical(bool isAnd, VortexExpr left, VortexExpr right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        int height = Math.Max(JoinHeight(left), JoinHeight(right)) + 1;
        return height <= FilterEvaluator.MaxDepth
            ? new LogicalExpr(isAnd, left, right, height, balanced: false)
            : Beyond(isAnd, left, right);
    }

    /// <summary>
    /// <c>left AND right</c>, or <c>OR</c>, past the evaluator's depth or beside a node of a run
    /// joined balanced: joined balanced when the node would be too deep or the run is of this
    /// operator; a run of the other one is an operand like any other.
    /// </summary>
    private static LogicalExpr Beyond(bool isAnd, VortexExpr left, VortexExpr right)
    {
        int height = Math.Max(left.Height, right.Height) + 1;
        return height <= FilterEvaluator.MaxDepth && !InBalancedRun(isAnd, left) && !InBalancedRun(isAnd, right)
            ? new LogicalExpr(isAnd, left, right, height, balanced: false)
            : Joined(isAnd, left, right);
    }

    private static int JoinHeight(VortexExpr side) => side is LogicalExpr node ? node.JoinHeight : side.Height;

    /// <summary>
    /// <c>left AND right</c>, or <c>OR</c>, joined balanced: each side that is a run of the operator
    /// as it leans rebuilt balanced, then the two joined as an AVL tree joins.
    /// </summary>
    /// <exception cref="ArgumentException">Even so, the node nests deeper than the evaluator takes.</exception>
    internal static LogicalExpr Joined(bool isAnd, VortexExpr left, VortexExpr right) =>
        Join(isAnd, Rebuilt(isAnd, left), Rebuilt(isAnd, right));

    /// <summary>
    /// <paramref name="operands"/>, at least two, in order, joined by one operator as a balanced
    /// tree of one node between two operands, or <see langword="null"/> when a deep operand would
    /// put that tree past the evaluator's depth.
    /// </summary>
    internal static VortexExpr? Balance(bool isAnd, ReadOnlySpan<VortexExpr> operands)
    {
        // The tree is no higher than its highest operand and the ceiling of the log of the run; only
        // a run that bound puts past the depth is measured exactly.
        int highest = 0;
        foreach (VortexExpr operand in operands)
        {
            highest = Math.Max(highest, operand.Height);
        }

        return highest + BitOperations.Log2((uint)(operands.Length - 1)) + 1 <= FilterEvaluator.MaxDepth
            || ChainHeight(operands) <= FilterEvaluator.MaxDepth
            ? Chain(isAnd, operands)
            : null;
    }

    /// <summary>
    /// Appends the operands of <paramref name="expr"/>'s run of one operator, in order, or
    /// <paramref name="expr"/> itself when it is not one, to a pooled array.
    /// </summary>
    internal static void Flatten(bool isAnd, VortexExpr expr, List<VortexExpr> operands)
    {
        if (expr is LogicalExpr run && run.IsAnd == isAnd)
        {
            Flatten(isAnd, run.Left, operands);
            Flatten(isAnd, run.Right, operands);
            return;
        }

        operands.Add(expr);
    }

    private static bool InBalancedRun(bool isAnd, VortexExpr side) =>
        side is LogicalExpr { Balanced: true } run && run.IsAnd == isAnd;

    /// <summary>
    /// <paramref name="side"/> as a run joined balanced: itself when it is one already or is not a
    /// run of the operator, else its operands in order, rebuilt balanced once.
    /// </summary>
    private static VortexExpr Rebuilt(bool isAnd, VortexExpr side)
    {
        if (side is not LogicalExpr { Balanced: false } leaning || leaning.IsAnd != isAnd)
        {
            return side;
        }

        // A list of its own: the operands are references, which no block of the pool holds, and a run is rebuilt
        // once, as its expression is made.
        List<VortexExpr> flattened = [];
        Flatten(isAnd, leaning, flattened);
        ReadOnlySpan<VortexExpr> operands = CollectionsMarshal.AsSpan(flattened);
        if (Balance(isAnd, operands) is { } balanced)
        {
            return balanced;
        }

        // A deep operand would put the balanced tree past the depth: joined one operand at a
        // time, a tall operand stays near the root.
        VortexExpr joined = operands[0];
        for (int i = 1; i < operands.Length; i++)
        {
            joined = Join(isAnd, joined, operands[i]);
        }

        return joined;
    }

    private static VortexExpr Chain(bool isAnd, ReadOnlySpan<VortexExpr> operands)
    {
        if (operands.Length == 1)
        {
            return operands[0];
        }

        int middle = operands.Length / 2;
        return Node(isAnd, Chain(isAnd, operands[..middle]), Chain(isAnd, operands[middle..]));
    }

    /// <summary>The height <see cref="Chain(bool, ReadOnlySpan{VortexExpr})"/> gives <paramref name="operands"/>, without building it.</summary>
    private static int ChainHeight(ReadOnlySpan<VortexExpr> operands)
    {
        if (operands.Length == 1)
        {
            return operands[0].Height;
        }

        int middle = operands.Length / 2;
        return Math.Max(ChainHeight(operands[..middle]), ChainHeight(operands[middle..])) + 1;
    }

    /// <summary>
    /// A node over two balanced sides: beside the side it is not more than one level from, down the
    /// other's spine of the same operator, and rotated back on the way up.
    /// </summary>
    private static LogicalExpr Join(bool isAnd, VortexExpr left, VortexExpr right)
    {
        if (left.Height > right.Height + 1 && left is LogicalExpr high && high.IsAnd == isAnd)
        {
            return Rotated(isAnd, high.Left, Join(isAnd, high.Right, right));
        }

        if (right.Height > left.Height + 1 && right is LogicalExpr tall && tall.IsAnd == isAnd)
        {
            return Rotated(isAnd, Join(isAnd, left, tall.Left), tall.Right);
        }

        return Node(isAnd, left, right);
    }

    /// <summary>
    /// A node over two sides whose heights differ by two at most, rotated once or twice to within
    /// one where the taller side is of the same operator. An operand of another kind is whole, and
    /// a node over it keeps its height.
    /// </summary>
    private static LogicalExpr Rotated(bool isAnd, VortexExpr left, VortexExpr right)
    {
        if (right.Height > left.Height + 1 && right is LogicalExpr r && r.IsAnd == isAnd)
        {
            return r.Left.Height > r.Right.Height && r.Left is LogicalExpr inner && inner.IsAnd == isAnd
                ? Node(isAnd, Node(isAnd, left, inner.Left), Node(isAnd, inner.Right, r.Right))
                : Node(isAnd, Node(isAnd, left, r.Left), r.Right);
        }

        if (left.Height > right.Height + 1 && left is LogicalExpr l && l.IsAnd == isAnd)
        {
            return l.Right.Height > l.Left.Height && l.Right is LogicalExpr inner && inner.IsAnd == isAnd
                ? Node(isAnd, Node(isAnd, l.Left, inner.Left), Node(isAnd, inner.Right, right))
                : Node(isAnd, l.Left, Node(isAnd, l.Right, right));
        }

        return Node(isAnd, left, right);
    }

    /// <summary>A node of a run joined balanced.</summary>
    /// <exception cref="ArgumentException">The node nests deeper than the evaluator takes.</exception>
    private static LogicalExpr Node(bool isAnd, VortexExpr left, VortexExpr right) =>
        new(isAnd, left, right, ExprDepth.Over(left, right), balanced: true);

    /// <summary>
    /// Normalizes a comparison so the field is on the left, rejecting the two shapes the 1.0 filter
    /// does not evaluate.
    /// </summary>
    /// <remarks>
    /// Refused here, when the node is built, rather than discovered during a scan. Comparing two
    /// columns would need a second dispatch dimension in every kernel and prunes nothing from a
    /// zone map, so one exception at build time replaces a matrix of kernels.
    /// </remarks>
    private static ComparisonExpr Compare(VortexExpr left, ComparisonOp op, VortexExpr right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        if (left is FieldExpr field && right is LiteralExpr literal)
        {
            return new ComparisonExpr(field, op, literal.Value);
        }

        if (left is LiteralExpr reversedLiteral && right is FieldExpr reversedField)
        {
            return new ComparisonExpr(reversedField, Reverse(op), reversedLiteral.Value);
        }

        throw new ArgumentException(
            left is FieldExpr && right is FieldExpr
                ? "A filter comparison is between a field and a literal. It cannot compare " +
                  "two columns to each other."
                : "A filter comparison is between a field and a literal.",
            nameof(right));
    }

    /// <summary>The operator with its operands swapped: <c>3 &lt; x</c> is <c>x &gt; 3</c>.</summary>
    private static ComparisonOp Reverse(ComparisonOp op) => op switch
    {
        ComparisonOp.Less => ComparisonOp.Greater,
        ComparisonOp.LessOrEqual => ComparisonOp.GreaterOrEqual,
        ComparisonOp.Greater => ComparisonOp.Less,
        ComparisonOp.GreaterOrEqual => ComparisonOp.LessOrEqual,
        _ => op,
    };
}
