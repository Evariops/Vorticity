// A column's durations and UUIDs copied out in bulk as their constructors make them one at a time: TimeSpan from its
// ticks, Guid from its sixteen bytes read big-endian.
using System;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Columns;

public sealed class ColumnCopyTests
{
    [Fact]
    public void UuidsCopyAsTheirBigEndianGuids()
    {
        Random random = new Random(101);
        DTypeArena types = new DTypeArena();
        foreach (int rows in new[] { 1, 2, 17, 100 })
        {
            CanonicalArena arena = new CanonicalArena();
            VortexBuffer bytes = arena.Allocate(rows * 16, 16, out Span<byte> raw);
            random.NextBytes(raw);
            DType u8 = types.Primitive(PType.U8, Nullability.NonNullable);
            int elements = arena.AddPrimitive(u8, rows * 16, Validity.NonNullable, PType.U8, bytes);
            int node = arena.AddFixedSizeList(types.FixedSizeList(u8, 16, Nullability.NonNullable), rows, Validity.NonNullable, elements, 16);
            Guid[] copied = new Guid[rows];
            ColumnData.CopyGuids(arena, node, copied);
            for (int i = 0; i < rows; i++)
            {
                Assert.Equal(new Guid(raw.Slice(i * 16, 16), bigEndian: true), copied[i]);
            }
        }
    }

    [Fact]
    public void DurationsCopyAsTheirTicks()
    {
        Random random = new Random(103);
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer buffer = arena.Allocate(50 * sizeof(long), sizeof(long), out Span<byte> bytes);
        Span<long> ticks = MemoryMarshal.Cast<byte, long>(bytes);
        for (int i = 0; i < ticks.Length; i++)
        {
            ticks[i] = random.NextInt64(long.MinValue, long.MaxValue);
        }

        int node = arena.AddPrimitive(new DTypeArena().Primitive(PType.I64, Nullability.NonNullable), 50, Validity.NonNullable, PType.I64, buffer);
        TimeSpan[] copied = new TimeSpan[50];
        ColumnData.CopySpans(arena, node, copied);
        for (int i = 0; i < 50; i++)
        {
            Assert.Equal(new TimeSpan(ticks[i]), copied[i]);
        }
    }
}
