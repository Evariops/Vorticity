// The bytes a text column's views name past their inline bytes, summed on vectors as a loop over the views sums them:
// lengths of every size around the inline limit, at every count up to a few steps past the widest register's.
using System;
using System.Buffers.Binary;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Arrays;

public sealed class NamedDataBytesTests
{
    [Fact]
    public void TheNamedBytesAreTheOutOfLineLengths()
    {
        Random random = new Random(71);
        DTypeArena types = new DTypeArena();
        for (int rows = 1; rows <= 70; rows++)
        {
            CanonicalArena arena = new CanonicalArena();
            VortexBuffer heap = arena.Allocate(rows * 40, 1, out Span<byte> heapBytes);
            VortexBuffer views = arena.Allocate(rows * 16, 16, out Span<byte> viewBytes);
            long expected = 0;
            int used = 0;
            for (int row = 0; row < rows; row++)
            {
                int length = random.Next(0, 41);
                Span<byte> view = viewBytes.Slice(row * 16, 16);
                BinaryPrimitives.WriteInt32LittleEndian(view, length);
                if (length > 12)
                {
                    heapBytes.Slice(used, 4).CopyTo(view[4..]);
                    BinaryPrimitives.WriteInt32LittleEndian(view[12..], used);
                    used += length;
                    expected += length;
                }
            }

            int node = arena.AddVarBinView(types.Utf8(Nullability.NonNullable), rows, Validity.NonNullable, views, [heap]);
            Assert.Equal(expected, arena.NamedDataBytes(node));
        }
    }
}
