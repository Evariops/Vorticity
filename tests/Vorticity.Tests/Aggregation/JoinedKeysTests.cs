using System;
using System.Linq;
using System.Runtime.InteropServices;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The keys of a parallel merge's parts, read as one index: they give a sort the keys their parts give, whatever part each
/// group lies in and however many of one part come in a row, the null group past every value; and none when a part gives none.
/// </summary>
public sealed class JoinedKeysTests
{
    private static readonly DTypeArena Types = new DTypeArena();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SortKeysOrderTheGroupsAsTheirValues(bool inOrder)
    {
        int[][] parts = [[.. Enumerable.Range(-700, 700).Select(static v => v * 3)], [int.MaxValue], [int.MinValue, 5, 2, 8]];

        // The first part's groups, its null's after them, then the others'.
        int?[] values = [.. parts[0], null, .. parts[1], .. parts[2]];
        JoinedKeys joined = new JoinedKeys(
            [Keyed(parts[0], PType.I32, holdsNull: true), Keyed(parts[1], PType.I32), Keyed(parts[2], PType.I32)], [0, 701, 702], values.Length);
        int[] groups = [.. Enumerable.Range(0, values.Length)];
        if (!inOrder)
        {
            new Random(7).Shuffle(groups);
        }

        ulong[] keys = new ulong[groups.Length];
        Assert.True(joined.TryOrderKeys(groups, 0, keys));
        Array.Sort(keys, groups);
        Assert.Equal(values.OrderBy(static v => v is null).ThenBy(static v => v), groups.Select(group => values[group]));
    }

    // Values of 64 bits leave no key past them for the null group: none is given when it is asked, wherever it lies.
    [Fact]
    public void NoSortKeyIsGivenWhenAPartGivesNone()
    {
        JoinedKeys joined = new JoinedKeys([Keyed([4L], PType.I64, holdsNull: true), Keyed([9L, -1L], PType.I64)], [0, 2], 4);
        ulong[] keys = new ulong[4];
        Assert.False(joined.TryOrderKeys([2, 0, 1, 3], 0, keys));
        Assert.True(joined.TryOrderKeys([2, 0, 3], 0, keys));
        Assert.True(keys[2] < keys[1] && keys[1] < keys[0]);
    }

    /// <summary>An index of <paramref name="values"/>, a group each in their order, then the null's.</summary>
    private static FixedKeys<T> Keyed<T>(T[] values, PType type, bool holdsNull = false)
        where T : unmanaged, IEquatable<T>, IComparable<T>
    {
        FixedKeys<T> keys = new FixedKeys<T>(
            new ColumnShape(new ColumnSym(Expr.Field("k"), type == PType.I32 ? VortexType.Int32 : VortexType.Int64, null, null, -1, [])), sorted: false);
        Assign(keys, values, type, Validity.NonNullable);
        if (holdsNull)
        {
            Assign(keys, new T[1], type, Validity.AllInvalid);
        }

        return keys;
    }

    private static void Assign<T>(FixedKeys<T> keys, T[] values, PType type, Validity validity)
        where T : unmanaged, IEquatable<T>, IComparable<T>
    {
        CanonicalArena batch = new CanonicalArena();
        VortexBuffer buffer = batch.Allocate(values.Length * Marshal.SizeOf<T>(), Marshal.SizeOf<T>(), out Span<byte> bytes);
        values.CopyTo(MemoryMarshal.Cast<byte, T>(bytes));
        int node = batch.AddPrimitive(
            Types.Primitive(type, validity.Kind == ValidityKind.NonNullable ? Nullability.NonNullable : Nullability.Nullable), values.Length, validity, type, buffer);
        keys.Assign(batch, [node], values.Length, [], Blocks.Allocate<int>(values.Length), new GroupRanges());

        // Reset once read: its buffers are pointers the collector does not follow, which the keys read while it lives.
        batch.Reset();
    }
}
