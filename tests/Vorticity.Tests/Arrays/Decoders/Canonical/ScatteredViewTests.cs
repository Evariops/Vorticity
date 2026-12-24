using System;
using System.Buffers.Binary;
using System.Text;

using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Arrays.Decoders.Canonical;

public sealed class ScatteredViewTests
{
    private const int Views = 200;

    // Views far apart in their buffer have their values checked one by one: a value that is not
    // UTF-8 among them is still refused.
    [Fact]
    public void AScatteredValueThatIsNotUtf8IsRefused()
    {
        byte[] heap = Heap(valueBytes: 24, gap: 1_000, out byte[] views);
        heap[(57 * 1_024) + 20] = 0xFF;

        Assert.Throws<VortexFormatException>(() => Validate(heap, views));
    }

    [Fact]
    public void AScatteredValueThatIsUtf8ButNotAsciiIsAccepted()
    {
        byte[] heap = Heap(valueBytes: 24, gap: 1_000, out byte[] views);
        Encoding.UTF8.GetBytes("é").CopyTo(heap, (57 * 1_024) + 20);

        Validate(heap, views);
    }

    // The bytes between the values belong to no row: what they hold is nobody's to refuse.
    [Fact]
    public void BytesNoViewNamesAreNotChecked()
    {
        byte[] heap = Heap(valueBytes: 24, gap: 1_000, out byte[] views);
        heap[(57 * 1_024) + 500] = 0xFF;

        Validate(heap, views);
    }

    // Long values in row order span as much of their buffer as the scattered ones; they are swept,
    // and a byte of one that is not UTF-8 is refused all the same.
    [Fact]
    public void LongValuesInRowOrderAreCheckedWhole()
    {
        byte[] heap = Heap(valueBytes: 400, gap: 0, out byte[] views);
        Validate(heap, views);

        heap[(131 * 400) + 399] = 0xFF;

        Assert.Throws<VortexFormatException>(() => Validate(heap, views));
    }

    // Values in row order past ASCII are swept as UTF-8 in one pass, and each value's edges are checked to fall where a
    // character does: a span that is UTF-8 whole may still cut a character between two values, or between a value and the
    // bytes beside it, and each such value is refused.
    [Fact]
    public void ValuesInRowOrderPastAsciiAreAccepted()
    {
        byte[] heap = Heap(valueBytes: 24, gap: 2, out byte[] views);
        Encoding.UTF8.GetBytes("é€").CopyTo(heap, (57 * 26) + 10);
        Encoding.UTF8.GetBytes("é").CopyTo(heap, (130 * 26) + 22);

        Validate(heap, views);
    }

    [Fact]
    public void AValueThatEndsInsideACharacterIsRefused()
    {
        // "é" is C3 A9: its first byte ends value 57, its second begins the gap after it.
        byte[] heap = Heap(valueBytes: 24, gap: 2, out byte[] views);
        heap[(57 * 26) + 23] = 0xC3;
        heap[(57 * 26) + 24] = 0xA9;

        Assert.Throws<VortexFormatException>(() => Validate(heap, views));
    }

    [Fact]
    public void AValueThatBeginsInsideACharacterIsRefused()
    {
        // The first byte of "é" ends the gap before value 58, its second begins the value (and its prefix).
        byte[] heap = Heap(valueBytes: 24, gap: 2, out byte[] views);
        heap[(58 * 26) - 1] = 0xC3;
        heap[58 * 26] = 0xA9;
        views[(58 * CanonicalSupport.ViewSize) + 4] = 0xA9;

        Assert.Throws<VortexFormatException>(() => Validate(heap, views));
    }

    [Fact]
    public void TwoValuesThatShareACharacterAreRefused()
    {
        // "€" is E2 82 AC: value 57 ends with its first two bytes, value 58 begins with its last; the span is UTF-8 whole.
        byte[] heap = Heap(valueBytes: 24, gap: 0, out byte[] views);
        heap[(57 * 24) + 22] = 0xE2;
        heap[(57 * 24) + 23] = 0x82;
        heap[58 * 24] = 0xAC;
        views[(58 * CanonicalSupport.ViewSize) + 4] = 0xAC;

        Assert.Throws<VortexFormatException>(() => Validate(heap, views));
    }

    /// <summary>
    /// A null's view is any bytes and is read by no pass: over values inline, in row order, past ASCII and scattered, nulls
    /// of garbage views change nothing, and a valid row's fault beside them is refused as it is without them.
    /// </summary>
    [Theory]
    [InlineData(8, 0, false)]
    [InlineData(24, 0, false)]
    [InlineData(24, 2, true)]
    [InlineData(24, 1_000, false)]
    [InlineData(24, 1_000, true)]
    public void ANullsViewIsNeverRead(int valueBytes, int gap, bool wide)
    {
        Random random = new Random(valueBytes + gap);
        foreach (int percent in new[] { 1, 10, 50, 99 })
        {
            foreach (int bitOffset in new[] { 0, 3 })
            {
                byte[] heap = Heap(valueBytes, gap, out byte[] views);
                byte[] bits = new byte[(Views + bitOffset + 7) / 8];
                bits.AsSpan().Fill(0xFF);
                int held = 0;
                for (int row = 0; row < Views; row++)
                {
                    // One row at least is valid, for the faults below.
                    if (row != Views / 2 && random.Next(100) < percent)
                    {
                        bits[(bitOffset + row) >> 3] &= (byte)~(1 << ((bitOffset + row) & 7));
                        random.NextBytes(views.AsSpan(row * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize));
                    }
                    else
                    {
                        held = row;
                    }
                }

                if (wide)
                {
                    Encoding.UTF8.GetBytes("é").CopyTo(heap, (held * (valueBytes + gap)) + 10);
                }

                Validate(heap, views, bits, bitOffset);

                // A byte of a valid value that is not UTF-8, then its view past the buffers.
                byte[] spoiled = (byte[])views.Clone();
                if (valueBytes <= CanonicalSupport.MaxInlineViewLength)
                {
                    spoiled[(held * CanonicalSupport.ViewSize) + 4 + valueBytes - 1] = 0xFF;
                }
                else
                {
                    heap[(held * (valueBytes + gap)) + valueBytes - 1] = 0xFF;
                }

                Assert.Throws<VortexFormatException>(() => Validate(heap, spoiled, bits, bitOffset));
                views.AsSpan(held * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize).Fill(0x7F);
                Assert.Throws<VortexFormatException>(() => Validate(heap, views, bits, bitOffset));
            }
        }
    }

    private static void Validate(byte[] heap, byte[] views, byte[] bits, int bitOffset)
    {
        CanonicalArena arena = new CanonicalArena();
        VortexBuffer bitmap = arena.Allocate(bits.Length, 1, out Span<byte> held);
        bits.CopyTo(held);
        DTypeArena types = new DTypeArena();
        ValidityMask mask = ValidityMask.From(arena, Validity.Bitmap(arena.AddBool(
            types.Bool(Nullability.NonNullable), Views, Validity.NonNullable, bitmap, bitOffset)));
        unsafe
        {
            fixed (byte* data = heap)
            {
                ReadOnlySpan<VortexBuffer> buffers = [VortexBuffer.FromPointer(data, heap.Length, 0)];
                VarBinViewDecoder.ValidateViews(views, buffers, in mask, Views, requireUtf8: true);
            }
        }

        // The mask views the arena's slab by its address, which nothing else keeps alive.
        GC.KeepAlive(arena);
    }

    private static void Validate(byte[] heap, byte[] views)
    {
        unsafe
        {
            fixed (byte* data = heap)
            {
                ReadOnlySpan<VortexBuffer> buffers = [VortexBuffer.FromPointer(data, heap.Length, 0)];
                VarBinViewDecoder.ValidateViews(views, buffers, ValidityMask.NonNullable, Views, requireUtf8: true);
            }
        }
    }

    /// <summary>Views over ASCII values of <paramref name="valueBytes"/> bytes, <paramref name="gap"/> bytes apart, the gaps filled with ASCII too.</summary>
    private static byte[] Heap(int valueBytes, int gap, out byte[] views)
    {
        int stride = valueBytes + gap;
        byte[] heap = new byte[Views * stride];
        heap.AsSpan().Fill((byte)'-');
        views = new byte[Views * CanonicalSupport.ViewSize];
        for (int i = 0; i < Views; i++)
        {
            Span<byte> value = heap.AsSpan(i * stride, valueBytes);
            value.Fill((byte)('a' + (i % 26)));
            Span<byte> view = views.AsSpan(i * CanonicalSupport.ViewSize, CanonicalSupport.ViewSize);
            BinaryPrimitives.WriteInt32LittleEndian(view, valueBytes);
            value[..4].CopyTo(view[4..]);
            BinaryPrimitives.WriteInt32LittleEndian(view[8..], 0);
            BinaryPrimitives.WriteInt32LittleEndian(view[12..], i * stride);
        }

        return heap;
    }
}
