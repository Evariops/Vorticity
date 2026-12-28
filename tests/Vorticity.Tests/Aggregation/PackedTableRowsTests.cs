// A key of two columns whose numbers index a table of groups, every row selected: each row's group read from the table,
// eight rows a step where AVX2 is, a step that meets a tuple new to the table a row at a time. Tuples new to the table
// arrive in every batch, often several in one step and twice in one step; equal tuples share a group and distinct ones
// do not, the columns bound by statistics or not.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class PackedTableRowsTests
{
    private const int Rows = 1_003;

    private static readonly DTypeArena Types = new DTypeArena();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EqualTuplesShareAGroupAndDistinctOnesDoNot(bool bounded)
    {
        ColumnShape Shape(string name) => new ColumnShape(new ColumnSym(Expr.Field(name), VortexType.Int32, null, null, -1, []));
        KeyFacts? facts = bounded ? new KeyFacts([false, false], [new KeyBounds(0, 31), new KeyBounds(0, 31)]) : null;
        PackedKeys<ulong> keys = new PackedKeys<ulong>([Shape("a"), Shape("b")], facts);
        Dictionary<(int, int), int> groupOf = new Dictionary<(int, int), int>();
        HashSet<int> groups = new HashSet<int>();
        Random random = new Random(bounded ? 5 : 6);
        for (int batch = 0; batch < 4; batch++)
        {
            // Each batch reaches further into the values: its rows meet tuples the table does not hold yet.
            int reach = 8 * (batch + 1);
            int[] a = new int[Rows];
            int[] b = new int[Rows];
            for (int i = 0; i < Rows; i++)
            {
                a[i] = random.Next(reach);
                b[i] = random.Next(reach);
            }

            CanonicalArena arena = new CanonicalArena(Rows * 8 + 4096);
            int[] nodes = [Column(arena, a), Column(arena, b)];
            Block<int> rowGroups = Blocks.Allocate<int>(Rows);
            keys.Assign(arena, nodes, Rows, [], rowGroups, new GroupRanges());
            for (int i = 0; i < Rows; i++)
            {
                if (groupOf.TryGetValue((a[i], b[i]), out int known))
                {
                    Assert.True(known == rowGroups[i], $"batch {batch} row {i}: ({a[i]}, {b[i]}) in group {rowGroups[i]}, before {known}");
                }
                else
                {
                    Assert.True(groups.Add(rowGroups[i]), $"batch {batch} row {i}: ({a[i]}, {b[i]}) shares group {rowGroups[i]}");
                    groupOf[(a[i], b[i])] = rowGroups[i];
                }
            }
        }

        Assert.Equal(groupOf.Count, keys.Count);
    }

    /// <summary>
    /// Rows found a window at a time where their tuples lie at home, the others one by one: every selected row has the group a
    /// plain lookup gives it, numbered in the order its tuple is first met, over batches of sizes about a window's, all of whose
    /// rows are selected, most of them, or a few, of tuples mostly new, mostly known, or all of both, in runs or not, while the
    /// table doubles many times, within a window among others.
    /// </summary>
    [Theory]
    [InlineData(true, false, 2)]
    [InlineData(true, true, 2)]
    [InlineData(false, false, 2)]
    [InlineData(false, true, 2)]
    [InlineData(false, false, 3)]
    [InlineData(false, true, 6)]
    public void EveryRowsGroupIsThePlainLookups(bool raw, bool wide, int columns)
    {
        ColumnShape Shape(string name) => new ColumnShape(new ColumnSym(Expr.Field(name), wide ? VortexType.Int64 : VortexType.Int32, null, null, -1, []));
        // The columns past the second hold the first's values again: as many tuples whatever the columns.
        ColumnShape[] shapes = [.. Enumerable.Range(0, columns).Select(c => Shape($"c{c}"))];
        GroupKeys keys = columns switch
        {
            2 when raw => wide ? new RawKeys<UInt128>(RawLayout.Of(shapes)!) : new RawKeys<ulong>(RawLayout.Of(shapes)!),
            2 => new PackedKeys<ulong>(shapes, null),
            3 => new PackedKeys<UInt128>(shapes, null),
            _ => new PackedKeys<PackedTuple>(shapes, null),
        };
        Dictionary<(long, long), int> groupOf = [];
        Random random = new Random(71 + columns);
        int[] sizes = [1, 63, 64, 255, 256, 257, 511, 513, 1_003, 4_096, 20_000];
        for (int batch = 0; batch < 120; batch++)
        {
            int rows = sizes[random.Next(sizes.Length)];
            int reach = (batch % 4) switch { 0 => 12, 1 => 300, 2 => 40_000, _ => 1 + batch };
            bool runs = random.Next(3) == 0;
            long[] a = new long[rows];
            long[] b = new long[rows];
            for (int i = 0; i < rows; i++)
            {
                bool again = runs && i > 0 && random.Next(4) != 0;
                a[i] = again ? a[i - 1] : random.Next(reach);
                b[i] = again ? b[i - 1] : random.Next(-reach, reach);
            }

            // Every row, most rows, a few, and windows of each kind in one batch.
            int kind = random.Next(4);
            ulong[] selection = kind == 0 ? [] : new ulong[(rows + 63) / 64];
            for (int i = 0; kind != 0 && i < rows; i++)
            {
                int one = kind == 1 ? 2 : kind == 2 ? 40 : (i >> 8) % 3 == 0 ? 1 : (i >> 8) % 3 == 1 ? 100 : 5;
                if ((kind == 1) != (random.Next(one * 2) == 0))
                {
                    selection[i >> 6] |= 1UL << i;
                }
            }

            CanonicalArena arena = new CanonicalArena((rows * 8 * columns) + 4096);
            int[] nodes = new int[columns];
            for (int c = 0; c < columns; c++)
            {
                long[] column = c == 1 ? b : a;
                nodes[c] = wide ? Longs(arena, column) : Column(arena, [.. column.Select(v => (int)v)]);
            }

            Block<int> rowGroups = Blocks.Allocate<int>(rows);
            keys.Assign(arena, nodes, rows, selection, rowGroups, new GroupRanges());
            for (int i = 0; i < rows; i++)
            {
                if (kind != 0 && (selection[i >> 6] & (1UL << i)) == 0)
                {
                    continue;
                }

                if (!groupOf.TryGetValue((a[i], b[i]), out int group))
                {
                    group = groupOf.Count;
                    groupOf.Add((a[i], b[i]), group);
                }

                Assert.True(group == rowGroups[i], $"batch {batch} row {i} of {rows}: group {rowGroups[i]}, not {group}");
            }

            Assert.Equal(groupOf.Count, keys.Count);
        }
    }

    private static int Longs(CanonicalArena arena, long[] values)
    {
        VortexBuffer buffer = arena.Allocate(values.Length * 8, 8, out Span<byte> bytes);
        MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(bytes);
        return arena.AddPrimitive(Types.Primitive(PType.I64, Nullability.NonNullable), values.Length, Validity.NonNullable, PType.I64, buffer);
    }

    private static int Column(CanonicalArena arena, int[] values)
    {
        VortexBuffer buffer = arena.Allocate(values.Length * 4, 8, out Span<byte> bytes);
        MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(bytes);
        return arena.AddPrimitive(Types.Primitive(PType.I32, Nullability.NonNullable), values.Length, Validity.NonNullable, PType.I32, buffer);
    }
}
