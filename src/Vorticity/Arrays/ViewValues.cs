using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;

namespace Vorticity.Arrays;

/// <summary>
/// The values of a varbinview node, row by row, with its views and, when it has one, its data
/// buffer resolved once rather than through the node's accessors at every row.
/// </summary>
/// <remarks>
/// A node's accessors check its kind and look its record up each time, which a loop over its rows
/// pays per row, twice for a value held out of line. A node of several data buffers reads them
/// from their range in the arena, resolved once too.
/// </remarks>
internal readonly ref struct ViewValues
{
    private const int ViewSize = 16;

    /// <summary>The most bytes a view holds itself: a longer value lies in a data buffer.</summary>
    internal const int InlineBytes = 12;

    private readonly ReadOnlySpan<byte> _views;
    private readonly ReadOnlySpan<byte> _heap;
    private readonly ReadOnlySpan<VortexBuffer> _buffers;
    private readonly bool _oneHeap;

    /// <summary>Resolves the views and the data buffers of <paramref name="node"/>.</summary>
    /// <param name="node">A varbinview node.</param>
    internal ViewValues(CanonicalNode node)
    {
        _views = node.Views.Span;
        _buffers = node.DataBuffers;
        _oneHeap = _buffers.Length == 1;
        _heap = _oneHeap ? _buffers[0].Span : default;
    }

    /// <summary>The bytes of row <paramref name="row"/>: inline in its view, or in a data buffer.</summary>
    /// <param name="row">The row, within the node.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ReadOnlySpan<byte> At(int row)
    {
        ReadOnlySpan<byte> view = _views.Slice(row * ViewSize, ViewSize);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(view);
        if (size <= InlineBytes)
        {
            return view.Slice(4, (int)size);
        }

        uint buffer = BinaryPrimitives.ReadUInt32LittleEndian(view[8..12]);
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(view[12..16]);
        if (_oneHeap && buffer == 0)
        {
            return Within(_heap, row, offset, size);
        }

        if (buffer >= (uint)_buffers.Length)
        {
            return ArraysThrow.BufferIndex((int)buffer, _buffers.Length).Span;
        }

        return Within(_buffers[(int)buffer].Span, row, offset, size);
    }

    /// <summary>
    /// The bytes from <paramref name="offset"/> of data buffer <paramref name="buffer"/> to <paramref name="end"/>, where those
    /// of row <paramref name="last"/> end: what the values of several rows lie in, one after another.
    /// </summary>
    internal ReadOnlySpan<byte> Through(int last, uint buffer, uint offset, long end)
    {
        // The last value reaches the furthest: when its view is within its buffer, every one before it is.
        _ = At(last);
        return _buffers[(int)buffer].Span[(int)offset..(int)end];
    }

    /// <summary>
    /// The bytes of row <paramref name="row"/> of <paramref name="node"/>, a varbinview node, read once rather than through a
    /// reader made for the node: inline in its view, or in a data buffer. A view naming a buffer the node lacks, or bytes past
    /// its buffer, is the file's fault, whichever reader meets it.
    /// </summary>
    /// <param name="node">The node.</param>
    /// <param name="row">The row, within the node.</param>
    internal static ReadOnlySpan<byte> At(CanonicalNode node, int row)
    {
        ReadOnlySpan<byte> view = node.Views.Span.Slice(row * ViewSize, ViewSize);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(view);
        if (size <= InlineBytes)
        {
            return view.Slice(4, (int)size);
        }

        // GetDataBuffer bounds-checks the index, a negative one included.
        int buffer = (int)BinaryPrimitives.ReadUInt32LittleEndian(view[8..12]);
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(view[12..16]);
        return Within(node.GetDataBuffer(buffer).Span, row, offset, size);
    }

    /// <summary>The <paramref name="size"/> bytes at <paramref name="offset"/> of <paramref name="data"/>, which row <paramref name="row"/>'s view names.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> Within(ReadOnlySpan<byte> data, int row, uint offset, uint size) =>
        (ulong)offset + size <= (ulong)(uint)data.Length ? data.Slice((int)offset, (int)size) : ArraysThrow.ViewPast(row, offset, size, data.Length);
}
