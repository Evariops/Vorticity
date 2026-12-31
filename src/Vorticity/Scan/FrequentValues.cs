using System.Collections.Generic;

namespace Vorticity;

/// <summary>A value and the rows that hold it.</summary>
/// <typeparam name="T">The value's type.</typeparam>
/// <param name="Value">The value.</param>
/// <param name="Count">The rows that hold it, counted exactly.</param>
public readonly record struct FrequentValue<T>(T Value, long Count);

/// <summary>The values a column holds most often (<see cref="Scan{TRecord}.MostFrequentAsync{T}"/>).</summary>
/// <typeparam name="T">The column's type.</typeparam>
public sealed class FrequentValues<T>
{
    internal FrequentValues(IReadOnlyList<FrequentValue<T>> values, long rows, long mostLeftOut)
    {
        Values = values;
        Rows = rows;
        MostLeftOut = mostLeftOut;
    }

    /// <summary>The values, the most frequent first, those of as many rows in their own order; their counts are exact.</summary>
    public IReadOnlyList<FrequentValue<T>> Values { get; }

    /// <summary>The rows the scan keeps.</summary>
    public long Rows { get; }

    /// <summary>
    /// The most rows any value left out may have: what the last of <see cref="Values"/> has when they are as many as asked; 0
    /// when they are fewer and the column holds no other; and otherwise a 16 384th of <see cref="Rows"/>, below which a column of
    /// more values than that does not tell them.
    /// </summary>
    public long MostLeftOut { get; }
}
