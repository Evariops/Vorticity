// A number column read through its indexers as through its values and validity words: plain and nullable, a validity
// that starts past its bitmap's first bit, every row null, values not where a vector load wants them, and an index
// past the rows refused.
using System;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Columns;

public sealed class ColumnIndexerTests
{
    private const int Rows = 300;

    [Theory]
    [InlineData(0, false)]
    [InlineData(5, false)]
    [InlineData(0, true)]
    [InlineData(7, true)]
    public void TheIndexersReadTheValuesAndTheirNulls(int bitOffset, bool misaligned)
    {
        DTypeArena types = new DTypeArena();
        CanonicalArena arena = new CanonicalArena();
        Random random = new Random(bitOffset + (misaligned ? 100 : 0));

        // Values one long past an aligned block when asked: the column reads them through its node.
        VortexBuffer block = arena.Allocate((Rows + 1) * sizeof(long), 64, out Span<byte> bytes);
        int skip = misaligned ? sizeof(long) : 0;
        Span<long> longs = MemoryMarshal.Cast<byte, long>(bytes[skip..]);
        for (int i = 0; i < Rows; i++)
        {
            longs[i] = random.NextInt64();
        }

        VortexBuffer values = block.Slice(skip, Rows * sizeof(long));
        bool[] valid = new bool[Rows];
        VortexBuffer bits = arena.Allocate(((Rows + bitOffset) / 8) + 1, 8, out Span<byte> bitBytes);
        bitBytes.Clear();
        for (int i = 0; i < Rows; i++)
        {
            valid[i] = random.Next(4) != 0;
            int bit = bitOffset + i;
            bitBytes[bit >> 3] |= (byte)((valid[i] ? 1 : 0) << (bit & 7));
        }

        Validity validity = Validity.Bitmap(arena.AddBool(types.Bool(Nullability.NonNullable), Rows, Validity.NonNullable, bits, bitOffset));
        int plain = arena.AddPrimitive(types.Primitive(PType.I64, Nullability.NonNullable), Rows, Validity.NonNullable, PType.I64, values);
        int nullable = arena.AddPrimitive(types.Primitive(PType.I64, Nullability.Nullable), Rows, validity, PType.I64, values);
        int none = arena.AddPrimitive(types.Primitive(PType.I64, Nullability.Nullable), Rows, Validity.AllInvalid, PType.I64, values);

        Column<long> plainColumn = new Column<long>(arena, plain, VortexType.Int64, null);
        Column<long?> nullableColumn = new Column<long?>(arena, nullable, VortexType.Int64.Nullable, null);
        Column<long?> noneColumn = new Column<long?>(arena, none, VortexType.Int64.Nullable, null);
        for (int i = 0; i < Rows; i++)
        {
            Assert.Equal(longs[i], plainColumn[i]);
            Assert.Equal(valid[i] ? longs[i] : null, nullableColumn[i]);
            Assert.Null(noneColumn[i]);
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => new Column<long?>(arena, nullable, VortexType.Int64.Nullable, null)[Rows]);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Column<long?>(arena, nullable, VortexType.Int64.Nullable, null)[-1]);
    }
}
