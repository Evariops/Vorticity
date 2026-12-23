using System;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Types;
using Vorticity.Types.Numerics;

namespace Vorticity.Writing;

/// <summary>
/// The rows of a canonical node appended to a store of its type: what holds a result whole, a
/// result's scan sorted in memory, gathered from the batches it came in.
/// </summary>
internal static class StoreRows
{
    /// <summary>Appends every row of <paramref name="node"/> to <paramref name="store"/>, a store of the node's type.</summary>
    /// <param name="store">The store.</param>
    /// <param name="arena">The arena holding the node.</param>
    /// <param name="node">The node.</param>
    /// <param name="validated">
    /// Whether the node's texts are known to be UTF-8, as a result's are, its decoders having checked them as they read
    /// them: they are not checked again. Rows a caller brings, as an ingestion's, are.
    /// </param>
    /// <remarks>
    /// A column is copied whole where its store takes it so, its validity taken at once and its null rows' values zeroed
    /// after, as an append of each row would have left them: a column of integers with nulls was copied a row at a time.
    /// </remarks>
    /// <exception cref="NotSupportedException">The node is of a kind a result does not hold: a map.</exception>
    internal static void Append(ColumnStore store, CanonicalArena arena, int node, bool validated = false)
    {
        while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
        {
            node = arena.GetNode(node).StorageIndex;
        }

        while (store is ExtensionStore extension)
        {
            store = extension.Storage;
        }

        node = EncodedForms.Canonical(arena, node);
        int rows = arena.RecordRef(node).Length;
        ReadOnlySpan<ulong> valid = ArenaWords.Validity(arena, node);
        switch (store)
        {
            case FixedStore fixedStore:
                AppendFixed(fixedStore, arena, node, rows, valid);
                return;
            case BoolStore bools:
                bools.AppendBits(ArenaWords.Bits(arena, node), rows, valid);
                return;

            case VarBinStore bytes:
                bytes.AppendBlock(Aggregating.BytesBlock.Canonical(arena, node, out _), valid, validated);
                return;

            case FixedListStore list when list.Elements is FixedStore elements:
            {
                // The elements whole, with their validity; then the null rows' zeroed, and the rows' validity taken at once.
                int size = list.Size;
                int first = list.Count;
                int start = elements.Count;
                int inner = EncodedForms.Canonical(arena, arena.GetNode(node).ElementsIndex);
                AppendFixed(elements, arena, inner, checked(rows * size), ArenaWords.Validity(arena, inner));
                list.Count += rows;
                if (!valid.IsEmpty)
                {
                    for (int row = 0; row < rows; row++)
                    {
                        if (!IsValid(valid, row))
                        {
                            elements.Zero(start + (row * size), size);
                        }
                    }

                    list.AppendedValidity(first, valid, rows);
                }

                return;
            }

            case ListStore list when arena.RecordRef(node).Kind == CanonicalKind.ListView:
                AppendLists(list, arena, node, rows, valid, validated);
                return;

            case StructStore structure:
            {
                // Its fields appended whole, a null row's included, whatever they hold there; then its null rows marked.
                // The node is read again for each field: a field's append may add nodes, which moves the records.
                int first = structure.Rows;
                for (int i = 0; i < structure.Children.Length; i++)
                {
                    Append(structure.Children[i], arena, arena.GetNode(node).GetFieldIndex(i), validated);
                }

                structure.AppendedWhole(first, rows, valid);
                return;
            }

            default:
                throw new NotSupportedException($"A column of {store.Type} is not gathered into one batch.");
        }
    }

    /// <summary>
    /// The elements a list's gathering takes at a time: their indices a quarter of a megabyte, a block of the pool's, however
    /// many the views name.
    /// </summary>
    private const int GatherWindow = 1 << 16;

    /// <summary>
    /// Appends the lists of the list view <paramref name="node"/> to <paramref name="list"/>: the elements of its valid rows,
    /// in their order, gathered from wherever the view names them into one node and appended whole, then each row closed
    /// over its count of them; a null row holds none.
    /// </summary>
    private static void AppendLists(ListStore list, CanonicalArena arena, int node, int rows, ReadOnlySpan<ulong> valid, bool validated)
    {
        // Everything is read off the node before the gathering appends records: a node read across that append is a
        // use-after-move. The spans are over buffers, which do not move.
        // The offsets and sizes are read with their types resolved once, not once a row, as the 64-bit words they become.
        CanonicalNode view = arena.GetNode(node);
        int elements = view.ElementsIndex;
        Block<long> words = Blocks.Rent<long>(Math.Max(1, 2 * rows));
        Block<int> counts = Blocks.Rent<int>(Math.Max(1, rows));
        Block<int> indices = default;
        try
        {
            Span<long> offsets = words.AsSpan(0, rows);
            Span<long> sizes = words.AsSpan(rows, rows);
            CanonicalSupport.ReadIntegers(view.Offsets.Span, view.OffsetPType, 0, offsets);
            CanonicalSupport.ReadIntegers(view.Sizes.Span, view.SizePType, 0, sizes);
            long total = 0;
            for (int r = 0; r < rows; r++)
            {
                counts[r] = IsValid(valid, r) ? checked((int)sizes[r]) : 0;
                total += counts[r];
            }

            // A store's lists close at int offsets: views that overlap may name more elements than that, which no store holds.
            if (total > Array.MaxLength)
            {
                throw new NotSupportedException($"The lists of {rows} rows name {total:N0} elements together, past what one store holds.");
            }

            // Lists back to back in row order, the ordinary shape of a decoded list view: their elements one range, appended at
            // once as a window of the elements, where each element took an index and a take.
            long first = -1;
            long end = 0;
            bool contiguous = true;
            for (int r = 0; r < rows && contiguous; r++)
            {
                int count = counts[r];
                if (count == 0)
                {
                    continue;
                }

                if (first < 0)
                {
                    first = offsets[r];
                    end = first;
                }

                contiguous = offsets[r] == end;
                end += count;
            }

            if (contiguous)
            {
                if (total > 0)
                {
                    Append(list.Elements, arena, Vorticity.Layouts.CanonicalSlice.Slice(arena, elements, checked((int)first), (int)total), validated);
                }

                list.AppendLists(counts.AsSpan(0, rows), valid);
                return;
            }

            // The elements gathered a window of them at a time, in their order: views that overlap name elements many times
            // over, and an index for each of them at once was gigabytes rented before a single element was read.
            indices = Blocks.Rent<int>((int)Math.Clamp(total, 1, GatherWindow));
            int row = 0;
            int next = 0;
            while (row < rows)
            {
                // The window filled from row `row`'s element `next` on: a row of more elements than a window goes on in the next.
                int at = 0;
                while (row < rows && at < indices.Length)
                {
                    int count = counts[row];
                    if (next < count)
                    {
                        int from = checked((int)offsets[row] + next);
                        int take = Math.Min(count - next, indices.Length - at);
                        for (int k = 0; k < take; k++)
                        {
                            indices[at++] = from + k;
                        }

                        next += take;
                    }

                    if (next == count)
                    {
                        row++;
                        next = 0;
                    }
                }

                if (at > 0)
                {
                    Append(list.Elements, arena, CanonicalFilter.Apply(arena, elements, indices.AsSpan(0, at)), validated);
                }
            }

            list.AppendLists(counts.AsSpan(0, rows), valid);
        }
        finally
        {
            Blocks.Return(words);
            Blocks.Return(counts);
            Blocks.Return(indices);
        }
    }

    private static void AppendFixed(FixedStore store, CanonicalArena arena, int node, int rows, ReadOnlySpan<ulong> valid)
    {
        ref readonly CanonicalRecord record = ref arena.RecordRef(node);
        ReadOnlySpan<byte> values = ColumnData.Values(arena, node);
        int width = record.Kind == CanonicalKind.Decimal ? DecimalStorage.ByteWidth(record.Storage) : record.PType.ByteWidth();
        if (width == store.Width)
        {
            store.AppendBytes(values[..(rows * width)], valid);
            return;
        }

        // A decimal of another width, a row at a time: a null row's zeroed slot appended in its place, and the validity
        // taken at the end.
        int first = store.Count;
        Span<byte> wide = stackalloc byte[Int256.ByteCount];
        for (int row = 0; row < rows; row++)
        {
            if (!IsValid(valid, row))
            {
                store.AppendDefault();
                continue;
            }

            // A decimal stored narrower or wider than the store's width: its value sign-extended,
            // then its low bytes, which hold it at the store's precision.
            ReadOnlySpan<byte> value = values.Slice(row * width, width);
            byte fill = (value[^1] & 0x80) != 0 ? (byte)0xFF : (byte)0;
            wide.Fill(fill);
            value.CopyTo(wide);
            store.AppendBytes(wide[..store.Width]);
        }

        if (!valid.IsEmpty)
        {
            store.AppendedValidity(first, valid, rows);
        }
    }

    private static bool IsValid(ReadOnlySpan<ulong> valid, int row) =>
        valid.IsEmpty || ((valid[row >> 6] >> (row & 63)) & 1) != 0;
}
