using System;

namespace Vorticity.Aggregating;

/// <summary>
/// What the windows of a query have left to pass over and to take: its operators', by their places, and the result's own past
/// the last. One table of groups takes all of them at once; those of a stream, one after the other, each from where the last
/// left them.
/// </summary>
internal sealed class WindowsLeft
{
    private readonly long[] _skips;
    private readonly long[] _takes;

    /// <summary>The windows of <paramref name="query"/>, whole.</summary>
    /// <param name="query">The query.</param>
    /// <param name="inKeyOrder">Whether the groups come in the ascending order of their one key: an order on it has nothing to do.</param>
    internal WindowsLeft(AggregationQuery query, bool inKeyOrder = false)
    {
        GroupOperator[] operators = query.Operators;
        _skips = new long[operators.Length + 1];
        _takes = new long[operators.Length + 1];
        for (int o = 0; o < operators.Length; o++)
        {
            (_skips[o], _takes[o]) = operators[o] is GroupWindow window ? (window.Skip, window.Take) : (0, long.MaxValue);
        }

        (_skips[^1], _takes[^1]) = (query.Skip, query.Take);
        InKeyOrder = inKeyOrder;
    }

    private WindowsLeft(WindowsLeft of)
    {
        _skips = [.. of._skips];
        _takes = [.. of._takes];
        InKeyOrder = of.InKeyOrder;
    }

    /// <summary>Whether the groups come in the ascending order of their one key.</summary>
    internal bool InKeyOrder { get; }

    /// <summary>Whether a window gave its last group: none goes out any more.</summary>
    internal bool IsServed => Array.IndexOf(_takes, 0) >= 0;

    /// <summary>The groups operator <paramref name="at"/> has left to pass over; none for one that is no window.</summary>
    internal long SkipAt(int at) => _skips[at];

    /// <summary>The groups operator <paramref name="at"/> has left to take; as many as there are for one that is no window.</summary>
    internal long TakeAt(int at) => _takes[at];

    /// <summary>The first groups operator <paramref name="at"/> can still reach; all of them for one that is no window.</summary>
    internal long ReachAt(int at) => _takes[at] == long.MaxValue || _skips[at] > long.MaxValue - _takes[at] ? long.MaxValue : _skips[at] + _takes[at];

    /// <summary>The same counts, for groups that may yet be given back.</summary>
    internal WindowsLeft Copy() => new WindowsLeft(this);

    /// <summary>Counts as <paramref name="other"/>, of the same query, does: a copy, or what one is of.</summary>
    internal void Set(WindowsLeft other)
    {
        other._skips.CopyTo(_skips, 0);
        other._takes.CopyTo(_takes, 0);
    }

    /// <summary>The next <paramref name="count"/> groups through operator <paramref name="at"/>: the first it keeps, and the one past the last.</summary>
    internal (int From, int To) Cut(int at, int count)
    {
        int from = (int)Math.Min(_skips[at], count);
        _skips[at] -= from;
        int to = from + (int)Math.Min(count - from, _takes[at]);
        _takes[at] -= _takes[at] == long.MaxValue ? 0 : to - from;
        return (from, to);
    }
}
