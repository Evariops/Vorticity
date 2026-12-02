using System;
using System.Numerics;
using Vorticity.Aggregating;

namespace Vorticity;

/// <summary>
/// One group of a grouped scan, for the lambda of <c>Select</c>: its key, and the aggregates of
/// <see cref="Aggregates{TRecord}"/> over the group's rows.
/// </summary>
/// <typeparam name="TRecord">The record the scan is typed by.</typeparam>
/// <typeparam name="TKey">The key: the symbol of one column, or the tuple of symbols of a composite key, under the names the key's lambda gave them.</typeparam>
public readonly struct Group<TRecord, TKey>
{
    private readonly RecordBinding? _binding;
    private readonly RowFilter? _filter;

    internal Group(RecordBinding binding, TKey key)
    {
        _binding = binding;
        Key = key;
    }

    private Group(RecordBinding? binding, TKey key, RowFilter? filter)
    {
        _binding = binding;
        Key = key;
        _filter = filter;
    }

    /// <summary>The group's key: the symbol of its column, or the tuple of symbols of a composite key, each a result of the group.</summary>
    public TKey Key { get; }

    /// <summary>The binding the aggregates read their columns through, for the extensions that add aggregates.</summary>
    internal RecordBinding? Binding => _binding;

    /// <summary>The rows of the group its aggregates read, for a filtered group; null for every row.</summary>
    internal RowFilter? Filter => _filter;

    /// <summary>
    /// For a group of <c>GroupByPrefixes</c>, the rows whose lists end at its prefix, with the group's aggregates: where the
    /// group's own rows are those whose lists pass through it. A stack's leaf frame is the group of its whole path, and
    /// <c>g.Ending.Sum(r =&gt; r.Value)</c> the self value a flame graph gives a frame, <c>g.Sum(r =&gt; r.Value)</c> its total.
    /// </summary>
    /// <exception cref="NotSupportedException">The group is filtered already.</exception>
    /// <remarks>An aggregate of it in any other aggregation than a group by prefixes throws <see cref="InvalidOperationException"/>.</remarks>
    public Group<TRecord, TKey> Ending => _filter is null
        ? new Group<TRecord, TKey>(_binding, Key, RowFilter.Ending)
        : throw new NotSupportedException("A filtered group has no ending rows: g.Ending reads every row whose lists end at the prefix.");

    /// <summary>
    /// The group's rows where <paramref name="predicate"/> is true, with every aggregate, and its key:
    /// SQL's <c>FILTER (WHERE …)</c>. Two of them keep the rows both keep.
    /// </summary>
    /// <param name="predicate">A predicate over the rows, in the language of a scan's <c>Where</c>.</param>
    /// <returns>The filtered group, whose aggregates read those rows alone.</returns>
    /// <exception cref="InvalidOperationException">The predicate compares an aggregate: a filtered group keeps rows.</exception>
    public Group<TRecord, TKey> Where(Func<Probe<TRecord>, Predicate> predicate) =>
        new Group<TRecord, TKey>(_binding, Key, RowFilter.And(_filter, Aggregators.Rows(_binding, predicate), holds: true));

    /// <summary>
    /// The group's points taken in the order of <paramref name="order"/>, then of their values, for the aggregates that
    /// read an order: <c>g.OrderedBy(r => r.At).Increase(r => r.Requests)</c>.
    /// </summary>
    /// <typeparam name="TOrder">The order's type: an integer, or an instant, a date or a time stored as one.</typeparam>
    /// <param name="order">The column the points are taken in the order of.</param>
    /// <returns>The ordered group, over the rows this group's filter keeps.</returns>
    public OrderedGroup<TRecord> OrderedBy<TOrder>(Func<Probe<TRecord>, Sym<TOrder>> order) =>
        new OrderedGroup<TRecord>(_binding, _filter, Aggregators.Input(_binding, order));

    /// <summary>The number of rows of the group, nulls included.</summary>
    /// <returns>The symbol of the count.</returns>
    public Sym<long> Count() => Aggregators.Filtered(Aggregators.Count(), _filter);

    /// <summary>The number of rows of the group where <paramref name="predicate"/> is true: <c>Where(predicate).Count()</c>.</summary>
    /// <param name="predicate">A predicate over the rows.</param>
    /// <returns>The symbol of the count.</returns>
    public Sym<long> Count(Func<Probe<TRecord>, Predicate> predicate) => Where(predicate).Count();

    /// <summary>Whether <paramref name="predicate"/> is true for a row of the group.</summary>
    /// <param name="predicate">A predicate over the rows.</param>
    /// <returns>The symbol of the answer; false for a filtered group that keeps no row.</returns>
    public Sym<bool> Any(Func<Probe<TRecord>, Predicate> predicate) =>
        Aggregators.Exists(RowFilter.And(_filter, Aggregators.Rows(_binding, predicate), holds: true), all: false);

    /// <summary>Whether <paramref name="predicate"/> is true for every row of the group: no row where it is false or unknown.</summary>
    /// <param name="predicate">A predicate over the rows.</param>
    /// <returns>The symbol of the answer; true for a filtered group that keeps no row.</returns>
    public Sym<bool> All(Func<Probe<TRecord>, Predicate> predicate) =>
        Aggregators.Exists(RowFilter.And(_filter, Aggregators.Rows(_binding, predicate), holds: false), all: true);

    /// <summary>
    /// The group's first row in file order, the order the rows the scan keeps lie in the source,
    /// whatever its <c>OrderBy</c>; its columns are results: <c>g.First().Price</c>.
    /// </summary>
    /// <returns>A probe of the row, whose columns are read after the pass, for the chosen rows alone.</returns>
    public Probe<TRecord> First() => Chosen(AggregateKind.First, null);

    /// <summary>The group's last row in file order; its columns are results: <c>g.Last().Price</c>.</summary>
    /// <returns>A probe of the row, whose columns are read after the pass, for the chosen rows alone.</returns>
    public Probe<TRecord> Last() => Chosen(AggregateKind.Last, null);

    /// <summary>
    /// The group's row holding the smallest value of <paramref name="by"/>, the first in file order
    /// of equal ones; a null or a NaN is never one. Its columns are results.
    /// </summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="by">The column the row is chosen by.</param>
    /// <returns>A probe of the row; its columns are null, or a value type's default, when no row of the group holds a value.</returns>
    public Probe<TRecord> MinBy<T>(Func<Probe<TRecord>, Sym<T>> by) => Chosen(AggregateKind.MinBy, Aggregators.Input(_binding, by));

    /// <summary>
    /// The group's row holding the largest value of <paramref name="by"/>, the first in file order
    /// of equal ones; a null or a NaN is never one. Its columns are results.
    /// </summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="by">The column the row is chosen by.</param>
    /// <returns>A probe of the row; its columns are null, or a value type's default, when no row of the group holds a value.</returns>
    public Probe<TRecord> MaxBy<T>(Func<Probe<TRecord>, Sym<T>> by) => Chosen(AggregateKind.MaxBy, Aggregators.Input(_binding, by));

    /// <summary>The number of distinct non-null values of <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the count.</returns>
    public Sym<long> CountDistinct<T>(Func<Probe<TRecord>, Sym<T>> column) =>
        Aggregators.Filtered(Aggregators.CountDistinct(Aggregators.Input(_binding, column)), _filter);

    /// <summary>
    /// About the number of distinct non-null values of <paramref name="column"/> in the group: exact up
    /// to 64 values, about 0.8 % off past them, in at most 16 KiB a group whatever the values, and the
    /// same count however the scan is cut.
    /// </summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the estimate.</returns>
    public Sym<long> ApproximateCountDistinct<T>(Func<Probe<TRecord>, Sym<T>> column) =>
        Aggregators.Filtered(Aggregators.ApproximateCountDistinct(Aggregators.Input(_binding, column)), _filter);

    /// <summary>The sum of <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the sum; reading it throws <see cref="OverflowException"/> when the sum does not fit <typeparamref name="T"/>.</returns>
    public Sym<T> Sum<T>(Func<Probe<TRecord>, Sym<T>> column)
        where T : INumber<T> =>
        Aggregators.Filtered(Aggregators.Sum<T>(Aggregators.SumInput(_binding, column)), _filter);

    /// <summary>The sum of the non-null values of a nullable <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type, without its nullability.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the sum.</returns>
    public Sym<T> Sum<T>(Func<Probe<TRecord>, Sym<T?>> column)
        where T : struct, INumber<T> =>
        Aggregators.Filtered(Aggregators.Sum<T>(Aggregators.SumInput(_binding, column)), _filter);

    /// <summary>The sum of <paramref name="column"/> in the group, as a long, which no sum of narrower integers overflows on the way.</summary>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the sum.</returns>
    public Sym<long> Sum(Func<Probe<TRecord>, Sym<sbyte>> column) => Widened<long, sbyte>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{sbyte}})"/>
    public Sym<long> Sum(Func<Probe<TRecord>, Sym<sbyte?>> column) => Widened<long, sbyte?>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{sbyte}})"/>
    public Sym<long> Sum(Func<Probe<TRecord>, Sym<short>> column) => Widened<long, short>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{sbyte}})"/>
    public Sym<long> Sum(Func<Probe<TRecord>, Sym<short?>> column) => Widened<long, short?>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{sbyte}})"/>
    public Sym<long> Sum(Func<Probe<TRecord>, Sym<int>> column) => Widened<long, int>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{sbyte}})"/>
    public Sym<long> Sum(Func<Probe<TRecord>, Sym<int?>> column) => Widened<long, int?>(column);

    /// <summary>The sum of <paramref name="column"/> in the group, as an unsigned long, which no sum of narrower integers overflows on the way.</summary>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the sum.</returns>
    public Sym<ulong> Sum(Func<Probe<TRecord>, Sym<byte>> column) => Widened<ulong, byte>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{byte}})"/>
    public Sym<ulong> Sum(Func<Probe<TRecord>, Sym<byte?>> column) => Widened<ulong, byte?>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{byte}})"/>
    public Sym<ulong> Sum(Func<Probe<TRecord>, Sym<ushort>> column) => Widened<ulong, ushort>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{byte}})"/>
    public Sym<ulong> Sum(Func<Probe<TRecord>, Sym<ushort?>> column) => Widened<ulong, ushort?>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{byte}})"/>
    public Sym<ulong> Sum(Func<Probe<TRecord>, Sym<uint>> column) => Widened<ulong, uint>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{byte}})"/>
    public Sym<ulong> Sum(Func<Probe<TRecord>, Sym<uint?>> column) => Widened<ulong, uint?>(column);

    /// <summary>The sum of <paramref name="column"/> in the group, as a double: the reproducible sum of its values.</summary>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the sum.</returns>
    public Sym<double> Sum(Func<Probe<TRecord>, Sym<float>> column) => Widened<double, float>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{float}})"/>
    public Sym<double> Sum(Func<Probe<TRecord>, Sym<float?>> column) => Widened<double, float?>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{float}})"/>
    public Sym<double> Sum(Func<Probe<TRecord>, Sym<Half>> column) => Widened<double, Half>(column);

    /// <inheritdoc cref="Sum(Func{Probe{TRecord}, Sym{float}})"/>
    public Sym<double> Sum(Func<Probe<TRecord>, Sym<Half?>> column) => Widened<double, Half?>(column);

    /// <summary>The smallest non-null value of <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the minimum.</returns>
    public Sym<T?> Min<T>(Func<Probe<TRecord>, Sym<T>> column) =>
        Aggregators.Filtered(Aggregators.Extreme<T>(Aggregators.Input(_binding, column), max: false), _filter);

    /// <summary>The largest non-null value of <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the maximum.</returns>
    public Sym<T?> Max<T>(Func<Probe<TRecord>, Sym<T>> column) =>
        Aggregators.Filtered(Aggregators.Extreme<T>(Aggregators.Input(_binding, column), max: true), _filter);

    /// <summary>The mean of <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the mean; null when no row of the group holds a value.</returns>
    public Sym<double?> Average<T>(Func<Probe<TRecord>, Sym<T>> column)
        where T : INumber<T> =>
        Aggregators.Filtered(Aggregators.Average(Aggregators.Input(_binding, column)), _filter);

    /// <summary>The mean of the non-null values of a nullable <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type, without its nullability.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the mean.</returns>
    public Sym<double?> Average<T>(Func<Probe<TRecord>, Sym<T?>> column)
        where T : struct, INumber<T> =>
        Aggregators.Filtered(Aggregators.Average(Aggregators.Input(_binding, column)), _filter);

    /// <summary>
    /// The value at share <paramref name="q"/> of the group's values of <paramref name="column"/> in
    /// ascending order, within <paramref name="relativeError"/>: 0.5 the median, 0.99 the 99th percentile.
    /// </summary>
    /// <typeparam name="T">The column's numeric type.</typeparam>
    /// <param name="column">The column.</param>
    /// <param name="q">The share, within [0, 1].</param>
    /// <param name="relativeError">The largest error of the answer relatively to a value at that rank, in (0, 1); 1 % by default.</param>
    /// <returns>The symbol of the quantile; null when no row of the group holds a value.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="q"/> or <paramref name="relativeError"/> is out of range.</exception>
    public Sym<double?> Quantile<T>(Func<Probe<TRecord>, Sym<T>> column, double q, double relativeError = 0.01)
        where T : INumber<T> =>
        Aggregators.Filtered(Aggregators.Quantile(Aggregators.Input(_binding, column), q, relativeError), _filter);

    /// <summary>The quantile of the non-null values of a nullable <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's numeric type, without its nullability.</typeparam>
    /// <param name="column">The column.</param>
    /// <param name="q">The share, within [0, 1].</param>
    /// <param name="relativeError">The largest relative error of the answer; 1 % by default.</param>
    /// <returns>The symbol of the quantile; null when no row of the group holds a value.</returns>
    public Sym<double?> Quantile<T>(Func<Probe<TRecord>, Sym<T?>> column, double q, double relativeError = 0.01)
        where T : struct, INumber<T> =>
        Aggregators.Filtered(Aggregators.Quantile(Aggregators.Input(_binding, column), q, relativeError), _filter);

    /// <summary>
    /// The distribution of the group's values of <paramref name="column"/>: its quantiles and its
    /// histogram, within <paramref name="relativeError"/>. A distribution is no column, so a selection of
    /// groups takes a <see cref="Quantile{T}(Func{Probe{TRecord}, Sym{T}}, double, double)"/>, and an
    /// answer over a whole scan the distribution itself.
    /// </summary>
    /// <typeparam name="T">The column's numeric type.</typeparam>
    /// <param name="column">The column.</param>
    /// <param name="relativeError">The largest relative error of a quantile; 1 % by default.</param>
    /// <returns>The symbol of the distribution; null when no row holds a value.</returns>
    public Sym<Distribution?> Distribution<T>(Func<Probe<TRecord>, Sym<T>> column, double relativeError = 0.01)
        where T : INumber<T> =>
        Aggregators.Filtered(Aggregators.Distribution(Aggregators.Input(_binding, column), relativeError), _filter);

    /// <summary>The distribution of the non-null values of a nullable <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's numeric type, without its nullability.</typeparam>
    /// <param name="column">The column.</param>
    /// <param name="relativeError">The largest relative error of a quantile; 1 % by default.</param>
    /// <returns>The symbol of the distribution; null when no row holds a value.</returns>
    public Sym<Distribution?> Distribution<T>(Func<Probe<TRecord>, Sym<T?>> column, double relativeError = 0.01)
        where T : struct, INumber<T> =>
        Aggregators.Filtered(Aggregators.Distribution(Aggregators.Input(_binding, column), relativeError), _filter);

    /// <summary>The sample variance of <paramref name="column"/> in the group, over <c>n − 1</c>.</summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the variance; null below two values.</returns>
    public Sym<double?> Variance<T>(Func<Probe<TRecord>, Sym<T>> column)
        where T : INumber<T> =>
        Aggregators.Filtered(Aggregators.Variance(Aggregators.Input(_binding, column), deviation: false), _filter);

    /// <summary>The sample variance of the non-null values of a nullable <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type, without its nullability.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the variance; null below two values.</returns>
    public Sym<double?> Variance<T>(Func<Probe<TRecord>, Sym<T?>> column)
        where T : struct, INumber<T> =>
        Aggregators.Filtered(Aggregators.Variance(Aggregators.Input(_binding, column), deviation: false), _filter);

    /// <summary>The sample standard deviation of <paramref name="column"/> in the group: the square root of its variance.</summary>
    /// <typeparam name="T">The column's type.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the standard deviation; null below two values.</returns>
    public Sym<double?> StandardDeviation<T>(Func<Probe<TRecord>, Sym<T>> column)
        where T : INumber<T> =>
        Aggregators.Filtered(Aggregators.Variance(Aggregators.Input(_binding, column), deviation: true), _filter);

    /// <summary>The sample standard deviation of the non-null values of a nullable <paramref name="column"/> in the group.</summary>
    /// <typeparam name="T">The column's type, without its nullability.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the standard deviation; null below two values.</returns>
    public Sym<double?> StandardDeviation<T>(Func<Probe<TRecord>, Sym<T?>> column)
        where T : struct, INumber<T> =>
        Aggregators.Filtered(Aggregators.Variance(Aggregators.Input(_binding, column), deviation: true), _filter);

    /// <summary>The state <typeparamref name="TAggregator"/> folds <paramref name="column"/> into, per group.</summary>
    /// <typeparam name="T">The column's storage type.</typeparam>
    /// <typeparam name="TAggregator">The aggregator.</typeparam>
    /// <typeparam name="TState">The aggregator's state.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the state.</returns>
    public Sym<TState> Aggregate<T, TAggregator, TState>(Func<Probe<TRecord>, Sym<T>> column)
        where T : unmanaged
        where TAggregator : IAggregator<T, TState> =>
        Aggregators.Filtered(Aggregators.Custom<T, TAggregator, TState>(Aggregators.Input(_binding, column)), _filter);

    /// <summary>The sum of a column of <typeparamref name="TColumn"/> as a <typeparamref name="TSum"/>, wider than the column's.</summary>
    private Sym<TSum> Widened<TSum, TColumn>(Func<Probe<TRecord>, Sym<TColumn>> column)
        where TSum : INumber<TSum> =>
        Aggregators.Filtered(Aggregators.Sum<TSum>(Aggregators.Input(_binding, column)), _filter);

    /// <summary>A probe of the row a choice keeps, of the rows the group's filter keeps.</summary>
    private Probe<TRecord> Chosen(AggregateKind kind, ColumnShape? by) =>
        new Probe<TRecord>(
            _binding ?? throw new InvalidOperationException("A chosen row is taken inside the lambda of Select or AggregateAsync, which hands it its columns."),
            null,
            Aggregators.Chosen(kind, by, _filter));

    /// <summary>The state <typeparamref name="TAggregator"/> folds a nullable <paramref name="column"/> into, per group.</summary>
    /// <typeparam name="T">The column's storage type.</typeparam>
    /// <typeparam name="TAggregator">The aggregator.</typeparam>
    /// <typeparam name="TState">The aggregator's state.</typeparam>
    /// <param name="column">The column.</param>
    /// <returns>The symbol of the state.</returns>
    public Sym<TState> Aggregate<T, TAggregator, TState>(Func<Probe<TRecord>, Sym<T?>> column)
        where T : unmanaged
        where TAggregator : IAggregator<T, TState> =>
        Aggregators.Filtered(Aggregators.Custom<T, TAggregator, TState>(Aggregators.Input(_binding, column)), _filter);
}
