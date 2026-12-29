using System;

namespace Vorticity.Aggregating;

internal enum AggregateKind : byte
{
    Count,
    CountDistinct,
    Sum,
    Min,
    Max,
    Average,
    Custom,
    Any,
    All,
    Variance,
    StandardDeviation,
    First,
    Last,
    MinBy,
    MaxBy,
    Distribution,
    Quantile,
    ApproximateCountDistinct,

    /// <summary>The growth of a counter over the group's points taken in the order of a column (<see cref="OrderedGroup{TRecord}"/>).</summary>
    Increase,

    /// <summary>The value of the group's first point in the order of a column.</summary>
    FirstInOrder,

    /// <summary>The value of the group's last point in the order of a column.</summary>
    LastInOrder,
}

/// <summary>A result of an aggregation, whatever its type: what an element of a selection of several values is.</summary>
internal interface IResultNode
{
    /// <summary>The result's column, of its own type, named <paramref name="name"/>.</summary>
    /// <param name="name">The column's name.</param>
    /// <param name="keys">The columns of the group key.</param>
    ResultColumn Column(string name, ColumnShape[] keys);

    /// <summary>The result's column as a record's member takes it: named and typed by the member.</summary>
    /// <param name="member">The member's field of the record's schema.</param>
    /// <param name="keys">The columns of the group key.</param>
    /// <param name="position">The element's position in the selection, from 0, for a message.</param>
    /// <param name="record">The record type, for a message.</param>
    /// <exception cref="VortexSchemaException">The member's column does not take the result's values.</exception>
    ResultColumn Column(VortexField member, ColumnShape[] keys, int position, Type record);
}

/// <summary>A symbol that stands for a result of an aggregation: an aggregate, or a group's key or one of its components.</summary>
/// <typeparam name="T">The result's type.</typeparam>
internal abstract class ResultNode<T> : SymNode, IResultNode
{
    /// <summary>How to read the result of each group once the aggregation has run.</summary>
    internal abstract Func<int, T> Bind(AggregationOutcome outcome);

    /// <summary>The result's column, of its own type, named <paramref name="name"/>.</summary>
    /// <param name="name">The column's name.</param>
    /// <param name="keys">The columns of the group key.</param>
    public abstract ResultColumn Column(string name, ColumnShape[] keys);

    /// <summary>The result as a filter compares it, a column of the groups' results; null for a result that is not compared this way.</summary>
    internal virtual ColumnSym? Comparable => null;

    public ResultColumn Column(VortexField member, ColumnShape[] keys, int position, Type record)
    {
        VortexType natural = Column(member.Name, keys).Type;
        VortexType target = member.Type;
        if (!Takes(target, out string? reason))
        {
            throw new VortexSchemaException(
                $"Element {position + 1} of the selection, {this}, is of type {ClrFit.Name(typeof(T))}, which member '{member.Name}' of {record.Name}, a column of {target}, does not take: {reason}");
        }

        if (natural.IsNullable && !target.IsNullable)
        {
            throw new VortexSchemaException(
                $"Element {position + 1} of the selection, {this}, may be null, and member '{member.Name}' of {record.Name} is a column of {target}, which holds none: declare the member nullable.");
        }

        return Typed(member, keys);
    }

    /// <summary>The result's column of the member's type, once the member is known to take it.</summary>
    private protected abstract ResultColumn Typed(VortexField member, ColumnShape[] keys);

    /// <summary>Whether a column of <paramref name="target"/> takes the result's values: by the mapping table, or as the struct of a record.</summary>
    private protected virtual bool Takes(VortexType target, out string? reason) => ClrFit.Fits(ClrShape.For<T>.Value, target, null, out reason);
}

/// <summary>
/// What makes two aggregates one: the same function over the same input and the same rows, delivered
/// as the same type, by the same aggregator. The <c>g.Count()</c> of a filter, an order and a
/// selection is one state.
/// </summary>
/// <param name="Kind">The function.</param>
/// <param name="Input">The input's path; null for a count of rows.</param>
/// <param name="Result">The type the answer is delivered as.</param>
/// <param name="Detail">The caller's aggregator, for a custom aggregate.</param>
/// <param name="Filter">The key of the rows of a filtered group it reads; null for every row of the group.</param>
/// <param name="Parameters">What else tells it apart, as a quantile's rank and a distribution's grid; null for none.</param>
internal readonly record struct AggregateIdentity(AggregateKind Kind, string? Input, Type Result, Type? Detail, string? Filter, string? Parameters = null);

/// <summary>An aggregate, whatever its result type: what the engine plans and steps.</summary>
internal interface IAggregateNode
{
    AggregateKind Kind { get; }

    /// <summary>What makes this aggregate the same as another, written elsewhere in the query.</summary>
    AggregateIdentity Identity { get; }

    /// <summary>The column it reads; null for a count of rows.</summary>
    ColumnShape? Input { get; }

    /// <summary>The column its points are taken in the order of, for an aggregate over an order; null for any other.</summary>
    ColumnShape? Order { get; }

    /// <summary>The rows of its group it reads, for an aggregate of a filtered group; null for every row.</summary>
    RowFilter? Filter { get; }

    /// <summary>A fresh, empty state for one partition of a run over <paramref name="source"/>.</summary>
    /// <param name="source">The source the run reads, whose statistics a state may take what the whole run shares from; null for none.</param>
    /// <param name="meanRead">Whether a mean reads the slot (<see cref="AggregationPlan.Shares"/>), which a sum then keeps its count for.</param>
    AggregateSlot Create(ScanSource? source, bool meanRead);

    /// <summary>The answer the file statistics give for the whole file, or null when they do not give it exactly.</summary>
    AggregateSlot? Settle(StatisticsView view);
}

/// <summary>An answer read from the file statistics.</summary>
internal delegate bool Settler<T>(StatisticsView view, out T value);

internal sealed class AggregateNode<T> : ResultNode<T>, IAggregateNode
{
    private readonly Func<ScanSource?, AggregateSlot<T>> _create;
    private readonly Settler<T>? _settle;

    // The slot when no mean reads it, whose state can leave out what only a mean needs; null when
    // the slot is the same either way.
    private readonly Func<ScanSource?, AggregateSlot<T>>? _alone;

    internal AggregateNode(
        AggregateKind kind, ColumnShape? input, Func<AggregateSlot<T>> create, Settler<T>? settle, Type? detail = null, IVortexRecord? record = null, RowFilter? filter = null)
        : this(kind, input, _ => create(), settle, detail, record, filter)
    {
    }

    /// <summary>An aggregate whose states take what the run shares from its source's statistics, as a variance its center.</summary>
    internal AggregateNode(
        AggregateKind kind, ColumnShape? input, Func<ScanSource?, AggregateSlot<T>> create, Settler<T>? settle, Type? detail = null, IVortexRecord? record = null, RowFilter? filter = null,
        Func<ScanSource?, AggregateSlot<T>>? alone = null, string? parameters = null, ColumnShape? order = null)
    {
        Kind = kind;
        Input = input;
        Order = order;
        _create = create;
        _alone = alone;

        // The statistics hold every row's values, never those of a filtered group alone.
        _settle = filter is null ? settle : null;
        Record = record;
        Filter = filter;

        // An order is part of what the aggregate is: the same values in two orders grow apart.
        Identity = new AggregateIdentity(kind, input?.Key, typeof(T), detail, filter?.Key, order is null ? parameters : $"order={order.Key};{parameters}");
        _parameters = parameters;
    }

    // The parameters as given, before the order joined them: what a filtered copy is made with.
    private readonly string? _parameters;

    /// <summary>How a state that is a record is read and written, for a custom aggregate whose state is one.</summary>
    internal IVortexRecord? Record { get; }

    /// <summary>The name of the aggregate's column where a filter or an order on groups reads it, the same for one aggregate wherever it is written.</summary>
    internal string HiddenName => $"${Identity.Kind}({Identity.Input}):{Identity.Result.FullName}:{Identity.Detail?.FullName}:{Identity.Filter}:{Identity.Parameters}";

    /// <summary>The same aggregate over the rows <paramref name="filter"/> keeps of its group; this one for none.</summary>
    internal AggregateNode<T> Filtered(RowFilter? filter) =>
        filter is null ? this : new AggregateNode<T>(Kind, Input, _create, null, Identity.Detail, Record, filter, _alone, _parameters, Order);

    internal override ColumnSym? Comparable => _comparable ??= Kind == AggregateKind.Custom
        ? throw new InvalidOperationException($"'{this}' is the state of a custom aggregator, which has no order: compare a value a built-in aggregate delivers.")
        : new ColumnSym(new ResultFieldExpr(HiddenName, this, -1), ResultTypes.Of<T>(this, Record), null, null, -1, []);

    private ColumnSym? _comparable;

    public AggregateKind Kind { get; }

    public AggregateIdentity Identity { get; }

    public ColumnShape? Input { get; }

    public ColumnShape? Order { get; }

    public RowFilter? Filter { get; }

    public AggregateSlot Create(ScanSource? source, bool meanRead) => !meanRead && _alone is not null ? _alone(source) : _create(source);

    public AggregateSlot? Settle(StatisticsView view) =>
        _settle is not null && _settle(view, out T value) ? new SettledSlot<T>(value) : null;

    internal override Func<int, T> Bind(AggregationOutcome outcome) => ((AggregateSlot<T>)outcome.SlotOf(this)).Result;

    public override ResultColumn Column(string name, ColumnShape[] keys) =>
        new ValueResultColumn<T>(name, ResultTypes.Of<T>(this, Record), this, Record);

    private protected override ResultColumn Typed(VortexField member, ColumnShape[] keys) =>
        new ValueResultColumn<T>(member.Name, member.Type, this, Record);

    private protected override bool Takes(VortexType target, out string? reason)
    {
        if (Record is null)
        {
            return base.Takes(target, out reason);
        }

        // A state that is a record is a struct of its columns, which only the same struct holds.
        VortexType state = VortexType.Struct(Record.RecordSchema.FieldArray);
        bool same = state.Equals(target.NonNullable);
        reason = same ? null : $"a {typeof(T).Name} is a column of {state}.";
        return same;
    }

    public override string ToString()
    {
        string of = Input is null ? $"{Kind}()" : Order is null ? $"{Kind}({Input.Path})" : $"{Kind}({Input.Path} by {Order.Path})";
        return Filter is null ? of : $"{of} where {Filter}";
    }
}

/// <summary>A column read from a group's chosen row, whatever its type: what the plan fetches after the pass.</summary>
internal interface IChosenColumn
{
    /// <summary>The chosen row: the aggregate that keeps its position.</summary>
    IAggregateNode Row { get; }

    /// <summary>The column read from the row.</summary>
    ColumnSym Read { get; }

    /// <summary>What makes two columns of chosen rows one: the same row, the same column, the same type.</summary>
    string Key { get; }

    /// <summary>The column's values by group, for one run.</summary>
    ChosenValues CreateValues();
}

/// <summary>
/// A column of a group's first or last row, or of the row holding a smallest or largest value: a
/// result, fetched after the pass for the chosen rows alone, by their positions.
/// </summary>
/// <typeparam name="T">The column's .NET type.</typeparam>
internal sealed class ChosenColumnNode<T> : ResultNode<T>, IChosenColumn
{
    private ColumnSym? _comparable;

    internal ChosenColumnNode(AggregateNode<long> row, ColumnSym read)
    {
        Row = row;
        Read = read;
        Key = $"{row.HiddenName}.{read.Field.Path}:{typeof(T).FullName}";
    }

    public IAggregateNode Row { get; }

    public ColumnSym Read { get; }

    public string Key { get; }

    /// <summary>
    /// The result's type: the column's, nullable where the row may be missing, the row of a
    /// smallest or largest value having no candidate or a filtered group no row.
    /// </summary>
    private VortexType Natural =>
        Row.Kind is AggregateKind.MinBy or AggregateKind.MaxBy || Row.Filter is not null ? Read.Type.Nullable : Read.Type;

    /// <summary>
    /// Whether the column's rows are kept as rows and gathered into the result, rather than read as values of
    /// <typeparamref name="T"/>: a column that holds no single value — a list, a variant, a struct — and one whose values
    /// would each be an object of the heap, a text or bytes, a group's each.
    /// </summary>
    private bool AsRows => Read.Type.Kind is VortexTypeKind.Utf8 or VortexTypeKind.Binary or VortexTypeKind.List or VortexTypeKind.FixedSizeList
        or VortexTypeKind.Struct or VortexTypeKind.Variant or VortexTypeKind.Map or VortexTypeKind.Union;

    internal override ColumnSym? Comparable =>
        _comparable ??= new ColumnSym(new ResultFieldExpr($"${Key}", this, -1), Natural, Read.Extensions, null, -1, []);

    public ChosenValues CreateValues() => AsRows ? new ChosenRows(Natural) : new ChosenValues<T>(this);

    internal override Func<int, T> Bind(AggregationOutcome outcome)
    {
        if (Read.Type.Kind is VortexTypeKind.Utf8 or VortexTypeKind.Binary)
        {
            return ((ChosenRows)outcome.ChosenOf(this)).At<T>;
        }

        if (AsRows)
        {
            throw new NotSupportedException(
                $"'{this}' is a {Read.Type} of a chosen row, which a result holds as a column, not as one value: read it through a record, AggregateAsync<TResult>(…) or As<TRecord>().");
        }

        ChosenValues<T> values = (ChosenValues<T>)outcome.ChosenOf(this);
        return values.At;
    }

    public override ResultColumn Column(string name, ColumnShape[] keys) =>
        AsRows ? new ChosenRowsColumn(name, Natural, this) : new ChosenResultColumn<T>(name, Natural, this);

    private protected override ResultColumn Typed(VortexField member, ColumnShape[] keys) =>
        AsRows ? new ChosenRowsColumn(member.Name, member.Type, this) : new ChosenResultColumn<T>(member.Name, member.Type, this);

    public override string ToString() => $"{Row}.{Read.Field.Path}";
}

/// <summary>A component of a group's key, delivered as a result.</summary>
internal interface IKeyNode
{
    /// <summary>The component of the key it delivers, from 0.</summary>
    int Component { get; }
}

internal sealed class KeyNode<T> : ResultNode<T>, IKeyNode
{
    private readonly string _name;

    internal KeyNode(int component, string name)
    {
        Component = component;
        _name = name;
    }

    public int Component { get; }

    internal override Func<int, T> Bind(AggregationOutcome outcome) =>
        (outcome.Keys ?? throw new InvalidOperationException("A group key is a result of a grouped scan only.")).Reader<T>(Component);

    public override ResultColumn Column(string name, ColumnShape[] keys) => new KeyResultColumn(name, keys[Component].Type, Component);

    // The key's values as the index holds them when the member's column stores them alike, through
    // their .NET type when it does not: a timestamp of another unit, an integer of another width.
    private protected override ResultColumn Typed(VortexField member, ColumnShape[] keys) =>
        keys[Component].Type.NonNullable.Equals(member.Type.NonNullable)
            ? new KeyResultColumn(member.Name, member.Type, Component)
            : new ValueResultColumn<T>(member.Name, member.Type, this, null);

    public override string ToString() => $"Key({_name})";
}
