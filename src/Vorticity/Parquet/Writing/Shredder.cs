using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Types;

namespace Vorticity.Parquet.Writing;

/// <summary>
/// A nested column's rows shredded into the standard's entries: from the top-level field down to the
/// leaf, a row an entry, a list's elements an entry each, every entry with the repetition level at
/// which it starts and the definition level it reaches, and the leaf's row of the value it holds.
/// </summary>
/// <remarks>
/// <para>
/// The walk goes a field at a time over every entry. A field that may be null stops the entries of
/// its null rows, which keep the definition level of the field above it, and raises the others to
/// its own. A list stops the entries of its empty rows likewise, and replaces each other one with
/// an entry per element: the first keeps the row's repetition level, the others repeat at the
/// list's. An entry that stopped is carried down unchanged. A field that may not be null and is
/// given one where its holder is not null is the caller's error.
/// </para>
/// <para>
/// The entries that have not stopped have all reached one definition level, which none that stopped has. While
/// the rows they lie at are a range of the field's, as a batch's rows and the elements of lists back
/// to back are, the walk keeps the range alone: their definition levels say which entry takes the
/// next of its rows. It writes a row an entry from the first field whose nulls or whose lists break
/// the range on.
/// </para>
/// <para>
/// The values are the leaf's rows of the entries that reach it, in entry order: a range of the leaf
/// when its lists lie back to back, as a list's elements mostly do, which the column writer then
/// stages without gathering them. The entries live in blocks of the pool counted for the writer, kept
/// from one block of rows to the next and given back when the writer is.
/// </para>
/// </remarks>
internal sealed class Shredder(MemoryAccount account) : IDisposable
{
    private Entries _current = new(account);
    private Entries _next = new(account);
    private BlockOwner? _valueBlock;

    /// <summary>Whether the entries that have not stopped lie at a range of the field's rows, from <see cref="_first"/>, one each in their order; else each entry has its row written, -1 once stopped.</summary>
    private bool _run;
    private int _first;

    /// <summary>The entries that have not stopped, while they lie at a range, and the definition level they have reached, which is theirs alone.</summary>
    private int _reaching;
    private byte _level;

    /// <summary>A list view's offsets and sizes widened, when they are of two types no shape reads as they lie.</summary>
    private long[] _wideOffsets = [];
    private long[] _wideSizes = [];

    /// <summary>The entries of the rows shredded last.</summary>
    internal int Count { get; private set; }

    /// <summary>The entries among them that hold a value.</summary>
    internal int Values { get; private set; }

    /// <summary>The leaf's node, whose rows the values are.</summary>
    internal int Leaf { get; private set; }

    /// <summary>Whether the values' rows are a range of the leaf, from <see cref="ValueRows"/>' first.</summary>
    internal bool Contiguous { get; private set; }

    internal ReadOnlySpan<byte> Repetition => _current.Repetition[..Count];

    internal ReadOnlySpan<byte> Definition => _current.Definition[..Count];

    /// <summary>The leaf's row of each value, in entry order; only the first, when they are a range.</summary>
    internal ReadOnlySpan<int> ValueRows => MemoryMarshal.Cast<byte, int>(_valueBlock!.WritableSpan)[..(Contiguous ? Math.Min(Values, 1) : Values)];

    /// <summary>Shreds <paramref name="count"/> rows of <paramref name="node"/>, the column's top-level field, from <paramref name="start"/>.</summary>
    internal void Shred(CanonicalArena arena, int node, int start, int count, WriteColumn column)
    {
        _current.Ensure(count);
        _run = true;
        _first = start;
        _reaching = count;
        _level = 0;
        _current.Repetition[..count].Clear();
        _current.Definition[..count].Clear();
        Count = count;
        int current = node;
        foreach (ShredStep step in column.Steps)
        {
            CanonicalNode field = arena.GetNode(current);
            Define(arena, field, step.Nullable, step.DefinedAt, column);
            if (step.Kind == ShredKind.Struct)
            {
                // An extension over a struct, a FILE's, holds its fields in its storage, whose validity is its own.
                if (field.Kind == CanonicalKind.Extension)
                {
                    field = arena.GetNode(EncodedForms.Canonical(arena, field.StorageIndex));
                }

                current = EncodedForms.Canonical(arena, field.GetFieldIndex(step.Child));
                continue;
            }

            current = Expand(arena, field, step);
            if (step.Kind == ShredKind.Map)
            {
                current = EncodedForms.Canonical(arena, arena.GetNode(current).GetFieldIndex(step.Child));
            }
        }

        if (column.ThroughStorage)
        {
            current = EncodedForms.Canonical(arena, arena.GetNode(current).StorageIndex);
        }

        Define(arena, arena.GetNode(current), column.Nullable, column.MaxDefinitionLevel, column);
        Leaf = current;
        Collect();
    }

    /// <summary>
    /// Lays out in <paramref name="arena"/>, once, the nodes the shredding of <paramref name="column"/> reads under
    /// <paramref name="node"/>, its top-level field: past it, <see cref="Shred"/> only reads the arena, whose columns then
    /// shred side by side.
    /// </summary>
    internal static void LayOut(CanonicalArena arena, int node, WriteColumn column)
    {
        int current = node;
        foreach (ShredStep step in column.Steps)
        {
            CanonicalNode field = arena.GetNode(current);
            if (step.Kind == ShredKind.Struct)
            {
                if (field.Kind == CanonicalKind.Extension)
                {
                    field = arena.GetNode(EncodedForms.Canonical(arena, field.StorageIndex));
                }

                current = EncodedForms.Canonical(arena, field.GetFieldIndex(step.Child));
                continue;
            }

            current = EncodedForms.Canonical(arena, field.ElementsIndex);
            if (step.Kind == ShredKind.Map)
            {
                current = EncodedForms.Canonical(arena, arena.GetNode(current).GetFieldIndex(step.Child));
            }
        }

        if (column.ThroughStorage)
        {
            current = EncodedForms.Canonical(arena, arena.GetNode(current).StorageIndex);
        }

        if (column.FixedElements)
        {
            EncodedForms.Canonical(arena, arena.GetNode(current).ElementsIndex);
        }
    }

    public void Dispose()
    {
        _current.Dispose();
        _next.Dispose();
        _valueBlock?.Dispose();
        _valueBlock = null;
    }

    /// <summary>
    /// The field at <paramref name="node"/>, for every entry that reaches it: where it is null the
    /// entry stops, else it reaches <paramref name="definedAt"/>.
    /// </summary>
    private void Define(CanonicalArena arena, CanonicalNode node, bool nullable, int definedAt, WriteColumn column)
    {
        ValidityMask mask = ValidityMask.From(arena, node.Validity);
        if (mask.AllValid || (_run && (mask.AllInvalid ? 0 : BitmapKernels.CountSet(mask.Bits, mask.BitOffset + _first, _reaching)) == _reaching))
        {
            if (nullable)
            {
                Raise(_current.Definition[..Count], _level, (byte)definedAt);
                _level = (byte)definedAt;
            }

            return;
        }

        WriteRows();
        Span<int> rows = _current.Rows[..Count];
        Span<byte> definition = _current.Definition[..Count];
        ReadOnlySpan<byte> bits = mask.Bits;
        int offset = mask.BitOffset;
        bool none = mask.AllInvalid;
        for (int i = 0; i < rows.Length; i++)
        {
            int row = rows[i];
            if (row < 0)
            {
                continue;
            }

            if (!none && CanonicalSupport.BitAt(bits, offset + row))
            {
                definition[i] = (byte)definedAt;
            }
            else if (nullable)
            {
                rows[i] = -1;
            }
            else
            {
                throw new VortexSchemaException($"The column '{string.Join('.', column.Path)}' is not nullable and is given a null.");
            }
        }

        _level = (byte)definedAt;
    }

    /// <summary>Every level of <paramref name="definition"/> that is <paramref name="from"/> made <paramref name="to"/>.</summary>
    private static void Raise(Span<byte> definition, byte from, byte to)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            Vector<byte> old = new(from);
            Vector<byte> raised = new(to);
            for (; i <= definition.Length - Vector<byte>.Count; i += Vector<byte>.Count)
            {
                Span<byte> lanes = definition.Slice(i, Vector<byte>.Count);
                Vector<byte> levels = new(lanes);
                Vector.ConditionalSelect(Vector.Equals(levels, old), raised, levels).CopyTo(lanes);
            }
        }

        for (; i < definition.Length; i++)
        {
            definition[i] = definition[i] == from ? to : definition[i];
        }
    }

    /// <summary>Writes each entry's row out, -1 where it stopped, when the entries lie at a range: a field that breaks it comes next.</summary>
    private void WriteRows()
    {
        if (!_run)
        {
            return;
        }

        _run = false;
        Span<int> rows = _current.Rows[..Count];
        ReadOnlySpan<byte> definition = _current.Definition[..Count];
        int next = _first;
        for (int i = 0; i < rows.Length; i++)
        {
            bool reaches = definition[i] == _level;
            rows[i] = reaches ? next : -1;
            next += reaches ? 1 : 0;
        }
    }

    /// <summary>
    /// Replaces every entry at a list's row with an entry per element, or stops it where the list is
    /// empty; the list's elements' node. The offsets and sizes are read at their own width, the
    /// common widths specialized so that no read dispatches on it.
    /// </summary>
    private int Expand(CanonicalArena arena, CanonicalNode list, ShredStep step)
    {
        int elements;
        if (list.Kind == CanonicalKind.FixedSizeList)
        {
            elements = EncodedForms.Canonical(arena, list.ElementsIndex);
            Expand(new FixedShape((int)list.FixedSize), arena.GetNode(elements).Length, step);
            return elements;
        }

        if (list.Kind != CanonicalKind.ListView)
        {
            ArraysThrow.Kind(list.Kind, "ListView or FixedSizeList");
        }

        elements = EncodedForms.Canonical(arena, list.ElementsIndex);
        long count = arena.GetNode(elements).Length;
        ReadOnlySpan<byte> offsets = list.Offsets.Span;
        ReadOnlySpan<byte> sizes = list.Sizes.Span;
        switch ((list.OffsetPType, list.SizePType))
        {
            case (PType.I32, PType.I32):
                Expand(new ViewShape<int>(offsets, sizes), count, step);
                break;
            case (PType.I64, PType.I64):
                Expand(new ViewShape<long>(offsets, sizes), count, step);
                break;
            case (PType.U32, PType.U32):
                Expand(new ViewShape<uint>(offsets, sizes), count, step);
                break;
            case (PType.U64, PType.U64):
                Expand(new ViewShape<ulong>(offsets, sizes), count, step);
                break;
            default:
                // Offsets and sizes of two other types: both widened once, each by its own type,
                // rather than either read by a type switch a row.
                int rows = list.Length;
                if (_wideOffsets.Length < rows)
                {
                    _wideOffsets = new long[Math.Max(rows, 2 * _wideOffsets.Length)];
                    _wideSizes = new long[_wideOffsets.Length];
                }

                Widen(offsets, list.OffsetPType, _wideOffsets.AsSpan(0, rows));
                Widen(sizes, list.SizePType, _wideSizes.AsSpan(0, rows));
                Expand(new ViewShape<long>(MemoryMarshal.AsBytes(_wideOffsets.AsSpan(0, rows)), MemoryMarshal.AsBytes(_wideSizes.AsSpan(0, rows))), count, step);
                break;
        }

        return elements;
    }

    /// <summary>The first integers of <paramref name="source"/>, of <paramref name="type"/>, widened into <paramref name="destination"/>.</summary>
    private static void Widen(ReadOnlySpan<byte> source, PType type, Span<long> destination)
    {
        switch (type)
        {
            case PType.I8:
                Widen<sbyte>(source, destination);
                break;
            case PType.U8:
                Widen<byte>(source, destination);
                break;
            case PType.I16:
                Widen<short>(source, destination);
                break;
            case PType.U16:
                Widen<ushort>(source, destination);
                break;
            case PType.I32:
                Widen<int>(source, destination);
                break;
            case PType.U32:
                Widen<uint>(source, destination);
                break;
            case PType.I64:
                Widen<long>(source, destination);
                break;
            case PType.U64:
                Widen<ulong>(source, destination);
                break;
            default:
                ArraysThrow.Format($"A list's offsets or sizes are {type}, not integers.");
                break;
        }

        static void Widen<T>(ReadOnlySpan<byte> source, Span<long> destination)
            where T : unmanaged, IBinaryInteger<T>
        {
            ReadOnlySpan<T> values = MemoryMarshal.Cast<byte, T>(source)[..destination.Length];
            for (int i = 0; i < values.Length; i++)
            {
                destination[i] = long.CreateTruncating(values[i]);
            }
        }
    }

    /// <summary>
    /// <see cref="Expand{TShape}"/> for entries that lie at a range, when the elements of the lists there lie back to back:
    /// a range again, of which only the levels are written. False, nothing changed, when they do not, or when a list's
    /// bounds are not its elements', which the walk by rows refuses.
    /// </summary>
    private bool TryExpandRange<TShape>(TShape shape, long elementCount, ShredStep step)
        where TShape : IListShape, allows ref struct
    {
        // A first pass counts the entries the lists make, and holds each list to start where the one before it ends.
        ReadOnlySpan<byte> definition = _current.Definition[..Count];
        byte level = _level;
        long begin = -1;
        long end = 0;
        long stopped = 0;
        int row = _first;
        for (int i = 0; i < definition.Length; i++)
        {
            long length = 0;
            if (definition[i] == level)
            {
                length = shape.Length(row);
                long first = shape.First(row);
                row++;
                if ((ulong)first > (ulong)elementCount || (ulong)length > (ulong)(elementCount - first))
                {
                    return false;
                }

                if (length > 0)
                {
                    if (begin < 0)
                    {
                        begin = first;
                    }
                    else if (first != end)
                    {
                        return false;
                    }

                    end = first + length;
                }
            }

            stopped += length == 0 ? 1 : 0;
        }

        long reaching = begin < 0 ? 0 : end - begin;
        long total = reaching + stopped;
        if (total > Array.MaxLength)
        {
            return false;
        }

        // Every entry an element that repeats, then the first of each list, or the entry of one that holds none.
        _next.Ensure((int)total);
        Span<byte> nextRepetition = _next.Repetition[..(int)total];
        Span<byte> nextDefinition = _next.Definition[..(int)total];
        nextRepetition.Fill((byte)step.RepeatedAt);
        nextDefinition.Fill((byte)step.ElementsAt);
        ReadOnlySpan<byte> repetition = _current.Repetition[..Count];
        row = _first;
        int at = 0;
        for (int i = 0; i < repetition.Length; i++)
        {
            int length = definition[i] == level ? (int)shape.Length(row++) : 0;
            nextRepetition[at] = repetition[i];
            if (length == 0)
            {
                nextDefinition[at] = definition[i];
            }

            at += Math.Max(length, 1);
        }

        (_current, _next) = (_next, _current);
        Count = (int)total;
        _first = (int)Math.Max(begin, 0);
        _reaching = (int)reaching;
        _level = (byte)step.ElementsAt;
        return true;
    }

    private void Expand<TShape>(TShape shape, long elementCount, ShredStep step)
        where TShape : IListShape, allows ref struct
    {
        if (_run && TryExpandRange(shape, elementCount, step))
        {
            return;
        }

        WriteRows();
        Span<int> rows = _current.Rows[..Count];

        // A first pass counts the entries the lists make, so that the second writes them in place.
        long total = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            int row = rows[i];
            long length = row < 0 ? 0 : shape.Length(row);
            total += length > 0 ? length : 1;
        }

        if (total > Array.MaxLength)
        {
            ArraysThrow.Format($"Lists of {total} elements do not fit a batch's entries.");
        }

        // The first pass sized the next entries exactly: the second writes them without a check per
        // element, each list's bounds checked once against its elements' node.
        _next.Ensure((int)total);
        ReadOnlySpan<byte> repetition = _current.Repetition;
        ReadOnlySpan<byte> definition = _current.Definition;
        ref byte nextRepetition = ref MemoryMarshal.GetReference(_next.Repetition);
        ref byte nextDefinition = ref MemoryMarshal.GetReference(_next.Definition);
        ref int nextRows = ref MemoryMarshal.GetReference(_next.Rows);
        byte repeatedAt = (byte)step.RepeatedAt;
        byte elementsAt = (byte)step.ElementsAt;
        nint at = 0;
        for (int i = 0; i < rows.Length; i++)
        {
            int row = rows[i];
            long length = 0;
            long first = 0;
            if (row >= 0)
            {
                length = shape.Length(row);
                first = shape.First(row);
                if (length < 0 || first < 0 || first + length > elementCount)
                {
                    ArraysThrow.Format($"A list's elements at {first}, {length} of them, lie outside its {elementCount}.");
                }
            }

            if (length == 0)
            {
                Unsafe.Add(ref nextRepetition, at) = repetition[i];
                Unsafe.Add(ref nextDefinition, at) = definition[i];
                Unsafe.Add(ref nextRows, at) = -1;
                at++;
                continue;
            }

            Unsafe.Add(ref nextRepetition, at) = repetition[i];
            Unsafe.Add(ref nextDefinition, at) = elementsAt;
            int elementRow = (int)first;
            Unsafe.Add(ref nextRows, at) = elementRow;
            for (nint k = 1; k < (nint)length; k++)
            {
                Unsafe.Add(ref nextRepetition, at + k) = repeatedAt;
                Unsafe.Add(ref nextDefinition, at + k) = elementsAt;
                Unsafe.Add(ref nextRows, at + k) = elementRow + (int)k;
            }

            at += (nint)length;
        }

        (_current, _next) = (_next, _current);
        Count = (int)at;
        _level = elementsAt;
    }

    /// <summary>
    /// The leaf's rows of the entries that reach it, and whether they are a range: a first pass
    /// finds out, and only rows that are not a range are written out, which a range needs but its first.
    /// </summary>
    private void Collect()
    {
        if (_run)
        {
            Values = _reaching;
            Contiguous = true;
            ValueRoom(1)[0] = _first;
            return;
        }

        ReadOnlySpan<int> rows = _current.Rows[..Count];
        int found = 0;
        int first = -1;
        int next = 0;
        bool contiguous = true;
        for (int i = 0; i < rows.Length; i++)
        {
            int row = rows[i];
            if (row >= 0)
            {
                if (found == 0)
                {
                    first = row;
                    next = row;
                }

                contiguous &= row == next;
                next = row + 1;
                found++;
            }
        }

        Span<int> values = ValueRoom(contiguous ? 1 : found);
        Values = found;
        Contiguous = contiguous;
        if (contiguous)
        {
            values[0] = first;
            return;
        }

        int at = 0;
        foreach (int row in rows)
        {
            if (row >= 0)
            {
                values[at++] = row;
            }
        }
    }

    /// <summary>Room for the rows of <paramref name="count"/> values, one at least.</summary>
    private Span<int> ValueRoom(int count)
    {
        int bytes = Math.Max(count, 1) * sizeof(int);
        if (_valueBlock is null || _valueBlock.Length < bytes)
        {
            int size = Math.Max(bytes, 2 * (_valueBlock?.Length ?? 2048));
            _valueBlock?.Dispose();
            _valueBlock = null;
            _valueBlock = account.Rent(size, 64);
        }

        return MemoryMarshal.Cast<byte, int>(_valueBlock.WritableSpan);
    }

    /// <summary>A list's elements at a row: how many, and from which of its elements' node.</summary>
    private interface IListShape
    {
        long Length(int row);

        long First(int row);
    }

    /// <summary>A list view's offsets and sizes, both of <typeparamref name="T"/>.</summary>
    private readonly ref struct ViewShape<T>(ReadOnlySpan<byte> offsets, ReadOnlySpan<byte> sizes) : IListShape
        where T : unmanaged, IBinaryInteger<T>
    {
        private readonly ReadOnlySpan<T> _offsets = MemoryMarshal.Cast<byte, T>(offsets);
        private readonly ReadOnlySpan<T> _sizes = MemoryMarshal.Cast<byte, T>(sizes);

        public long Length(int row) => long.CreateTruncating(_sizes[row]);

        public long First(int row) => long.CreateTruncating(_offsets[row]);
    }

    /// <summary>A fixed-size list's: every row the same number of elements, back to back.</summary>
    private readonly struct FixedShape(int size) : IListShape
    {
        public long Length(int row) => size;

        public long First(int row) => (long)row * size;
    }

    /// <summary>Entries' levels and rows, in one block of the pool: repetition levels, definition levels, rows.</summary>
    private sealed class Entries(MemoryAccount account) : IDisposable
    {
        private BlockOwner? _block;
        private int _capacity;

        internal Span<byte> Repetition => _block is null ? default : _block.WritableSpan[.._capacity];

        internal Span<byte> Definition => _block is null ? default : _block.WritableSpan.Slice(_capacity, _capacity);

        internal Span<int> Rows => _block is null ? default : MemoryMarshal.Cast<byte, int>(_block.WritableSpan.Slice(2 * _capacity, _capacity * sizeof(int)));

        /// <summary>Room for <paramref name="count"/> entries, what was there not kept.</summary>
        internal void Ensure(int count)
        {
            if (count <= _capacity)
            {
                return;
            }

            // A multiple of 64, so that the rows after the two levels start aligned.
            int capacity = (Math.Max(count, Math.Max(2 * _capacity, 1024)) + 63) & ~63;
            _block?.Dispose();
            _block = null;
            _block = account.Rent(checked(capacity * (2 + sizeof(int))), 64);
            _capacity = capacity;
        }

        public void Dispose()
        {
            _block?.Dispose();
            _block = null;
            _capacity = 0;
        }
    }
}
