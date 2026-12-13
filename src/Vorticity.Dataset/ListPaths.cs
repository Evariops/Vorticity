using System;
using System.Collections.Generic;
using System.Linq;

namespace Vorticity.Dataset;

/// <summary>
/// A list column whose paths a dataset's objects keep by emitter (<see cref="DatasetOptions.ListPaths"/>): for each value of the
/// <see cref="By"/> columns, the tree of the prefixes of its rows' <see cref="Lists"/> from <see cref="End"/>, each node with
/// the rows that end at it and the sums of the <see cref="Measures"/> over them. A group by prefixes whose filter fixes the
/// emitter by equalities, over objects whose every row the rest of the filter keeps, reads those trees in place of the rows.
/// </summary>
/// <remarks>
/// <para>
/// An object keeps each emitter's tree whole, and it answers exactly. An emitter whose tree would pass <see cref="MostNodes"/>
/// nodes in an object keeps none there: the stacks of a source that samples events, symbolized Go say, hardly repeat, and
/// their tree is about as large as their rows; its objects are read as rows. A source whose stacks repeat, an allocation
/// profile's, keeps its trees.
/// </para>
/// <para>
/// A list is a hierarchy only when the application says so: labels are a set, a stack is a path. The emitter's columns are
/// those a question fixes, a service and a type of profile say, so that a tree holds one emitter's rows and no other's.
/// </para>
/// <para>
/// The paths never refuse a row. An object that holds a row whose lists walked together differ in length, or whose trees
/// its writer's memory refuses, keeps no paths of them, and is read as rows; the object itself is written as any other.
/// </para>
/// <para>
/// Two declarations are equal when they name the same columns in the same order, from the same end, with the same most
/// nodes.
/// </para>
/// </remarks>
public sealed record ListPaths
{
    /// <summary>The paths of <paramref name="lists"/> walked together from <paramref name="end"/>, by the values of <paramref name="by"/>.</summary>
    /// <param name="lists">One to three top-level list columns of text, binary or numbers, a row's lists of one length.</param>
    /// <param name="end">The end of the lists the paths start from: <see cref="ListEnd.Last"/> for a stack written from its leaf.</param>
    /// <param name="by">One to three top-level columns of text, binary or integers that name an emitter.</param>
    /// <exception cref="ArgumentException">No list or no emitter column is named, or more than three.</exception>
    public ListPaths(IReadOnlyList<string> lists, ListEnd end, IReadOnlyList<string> by)
    {
        ArgumentNullException.ThrowIfNull(lists);
        ArgumentNullException.ThrowIfNull(by);
        if (lists.Count is < 1 or > 3)
        {
            throw new ArgumentException($"A path walks one to three lists; {lists.Count} are named.", nameof(lists));
        }

        if (by.Count is < 1 or > 3)
        {
            throw new ArgumentException($"An emitter is named by one to three columns; {by.Count} are named.", nameof(by));
        }

        Lists = lists;
        End = end;
        By = by;
    }

    /// <summary>The list columns walked together.</summary>
    public IReadOnlyList<string> Lists { get; }

    /// <summary>The end of the lists the paths start from.</summary>
    public ListEnd End { get; }

    /// <summary>The columns whose values name an emitter.</summary>
    public IReadOnlyList<string> By { get; }

    /// <summary>The top-level integer columns each node sums, exactly; none by default.</summary>
    public IReadOnlyList<string> Measures { get; init; } = [];

    /// <summary>
    /// The most nodes an emitter's tree holds in an object, 16 384 by default: past them, the emitter gives its tree up there,
    /// its rows no longer folded as they are written, and its rows are read as rows by a question on it. A tree costs some
    /// tens of bytes a node, read in place of its rows.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The count is not positive.</exception>
    public int MostNodes
    {
        get => _mostNodes;
        init => _mostNodes = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "An emitter's tree holds one node at least.");
    }

    private readonly int _mostNodes = 1 << 14;

    /// <summary>Whether <paramref name="other"/> declares the same paths: the same columns in the same order, the same end and most nodes.</summary>
    /// <param name="other">The other declaration.</param>
    /// <returns>True when both declare the same paths.</returns>
    public bool Equals(ListPaths? other) =>
        other is not null && End == other.End && MostNodes == other.MostNodes
        && Lists.SequenceEqual(other.Lists, StringComparer.Ordinal) && By.SequenceEqual(other.By, StringComparer.Ordinal)
        && Measures.SequenceEqual(other.Measures, StringComparer.Ordinal);

    /// <summary>A hash of the columns, the end and the most nodes, the same for two equal declarations.</summary>
    /// <returns>The hash.</returns>
    public override int GetHashCode()
    {
        HashCode hash = new HashCode();
        hash.Add(End);
        hash.Add(MostNodes);
        foreach (IReadOnlyList<string> names in (IReadOnlyList<string>[])[Lists, By, Measures])
        {
            hash.Add(names.Count);
            foreach (string name in names)
            {
                hash.Add(name, StringComparer.Ordinal);
            }
        }

        return hash.ToHashCode();
    }

    /// <summary>The plan a writer builds the paths by.</summary>
    internal Writing.PathCountsPlan Plan() => new Writing.PathCountsPlan([.. By], [.. Lists], End, [.. Measures], MostNodes);

    /// <summary>The plans of <paramref name="declared"/>, in order.</summary>
    internal static Writing.PathCountsPlan[] Plans(IReadOnlyList<ListPaths> declared)
    {
        Writing.PathCountsPlan[] plans = new Writing.PathCountsPlan[declared.Count];
        for (int i = 0; i < plans.Length; i++)
        {
            plans[i] = declared[i].Plan();
        }

        return plans;
    }
}
