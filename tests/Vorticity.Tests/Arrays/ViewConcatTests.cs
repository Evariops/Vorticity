// A chunk's text views joined onto the views before it: each out-of-line view's buffer index moved past the buffers
// before, an inline view copied as it lies; a null row's view emptied whatever it held, never checked; a valid row
// naming a buffer past the chunk's named by its own row, on vectors as a view at a time would.
using System;
using System.Buffers.Binary;
using Vorticity.Arrays.Decoders.Canonical;
using Xunit;

namespace Vorticity.Tests.Arrays;

public sealed class ViewConcatTests
{
    private const int Buffers = 3;
    private const int Base = 5;

    [Fact]
    public void AChunkWithNullsJoinsItsValidViewsRebasedAndEmptiesTheOthers()
    {
        Random random = new Random(79);
        for (int length = 1; length <= 40; length++)
        {
            (byte[] source, byte[] bits) = Chunk(random, length, nulls: true);
            byte[] into = new byte[(length + 2) * 16];
            int row = 2;
            ValidityMask mask = ValidityMask.Bitmap(bits, 0);
            CanonicalConcat.ConcatViewsMasked(in mask, length, Buffers, source, into, ref row, Base, 0);
            Assert.Equal(length + 2, row);
            for (int j = 0; j < length; j++)
            {
                ReadOnlySpan<byte> written = into.AsSpan((j + 2) * 16, 16);
                if ((bits[j >> 3] & (1 << (j & 7))) == 0)
                {
                    Assert.True(written.IndexOfAnyExcept((byte)0) < 0, $"null row {j} of {length} kept a view");
                    continue;
                }

                Assert.Equal(Expected(source.AsSpan(j * 16, 16)), written.ToArray());
            }
        }
    }

    [Fact]
    public void AChunkOfValidViewsJoinsRebasedInPlaceAndApart()
    {
        Random random = new Random(83);
        for (int length = 1; length <= 40; length++)
        {
            (byte[] source, _) = Chunk(random, length, nulls: false);
            byte[] apart = new byte[length * 16];
            CanonicalConcat.RebaseInto(source, apart, length, Base, Buffers, 0);
            byte[] inPlace = (byte[])source.Clone();
            CanonicalConcat.RebaseInto(inPlace, inPlace, length, Base, Buffers, 0);
            for (int j = 0; j < length; j++)
            {
                byte[] expected = Expected(source.AsSpan(j * 16, 16));
                Assert.Equal(expected, apart.AsSpan(j * 16, 16).ToArray());
                Assert.Equal(expected, inPlace.AsSpan(j * 16, 16).ToArray());
            }
        }
    }

    [Fact]
    public void AValidViewPastTheChunksBuffersIsNamedByItsRow()
    {
        Random random = new Random(89);
        for (int length = 1; length <= 24; length++)
        {
            for (int bad = 0; bad < length; bad++)
            {
                (byte[] source, byte[] bits) = Chunk(random, length, nulls: true);
                bits[bad >> 3] |= (byte)(1 << (bad & 7));
                Span<byte> view = source.AsSpan(bad * 16, 16);
                BinaryPrimitives.WriteInt32LittleEndian(view, 30);
                BinaryPrimitives.WriteInt32LittleEndian(view[8..], Buffers);
                byte[] into = new byte[length * 16];
                int row = 0;
                VortexFormatException thrown = Assert.Throws<VortexFormatException>(() =>
                {
                    ValidityMask mask = ValidityMask.Bitmap(bits, 0);
                    CanonicalConcat.ConcatViewsMasked(in mask, length, Buffers, source, into, ref row, Base, 7);
                });

                // The first valid row past the buffers is the one named: rows before the bad one name buffers in range.
                Assert.StartsWith($"Row {bad} of chunk 7 ", thrown.Message);
            }
        }
    }

    /// <summary>
    /// Views of 0 to 40 bytes, those past 12 naming a buffer below <see cref="Buffers"/>; with <paramref name="nulls"/>, one
    /// row in three null and holding a view past every buffer, which no check may see.
    /// </summary>
    private static (byte[] Views, byte[] Bits) Chunk(Random random, int length, bool nulls)
    {
        byte[] views = new byte[length * 16];
        byte[] bits = new byte[(length + 7) / 8];
        for (int j = 0; j < length; j++)
        {
            Span<byte> view = views.AsSpan(j * 16, 16);
            bool valid = !nulls || random.Next(3) != 0;
            int size = valid ? random.Next(0, 41) : 99;
            BinaryPrimitives.WriteInt32LittleEndian(view, size);
            random.NextBytes(view.Slice(4, 4));
            if (size > 12)
            {
                BinaryPrimitives.WriteInt32LittleEndian(view[8..], valid ? random.Next(Buffers) : 1_000);
                BinaryPrimitives.WriteInt32LittleEndian(view[12..], random.Next(1 << 20));
            }
            else
            {
                random.NextBytes(view[8..]);
            }

            if (valid)
            {
                bits[j >> 3] |= (byte)(1 << (j & 7));
            }
        }

        return (views, bits);
    }

    /// <summary>A valid view as the join leaves it: an out-of-line one's index moved past the buffers before.</summary>
    private static byte[] Expected(ReadOnlySpan<byte> view)
    {
        byte[] expected = view.ToArray();
        if (BinaryPrimitives.ReadInt32LittleEndian(view) > 12)
        {
            BinaryPrimitives.WriteInt32LittleEndian(expected.AsSpan(8), BinaryPrimitives.ReadInt32LittleEndian(view[8..]) + Base);
        }

        return expected;
    }
}
