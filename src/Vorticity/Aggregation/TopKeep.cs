using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The best rows of an order met so far, each its value and its place in the source (spec G, 2): at most twice the rows
/// kept, trimmed back to them by a partial sort on the chain (value, place), the value ranked as <see cref="ColumnOrder"/>
/// ranks it, a null last whichever the direction, a tie to the earlier place. Once a trim has set the edge, the last row
/// kept, a row that does not beat it is passed over before it is copied; the edge is one row in an arena of its own.
/// </summary>
/// <remarks>
/// Rows may come in any order of their places: a reader that brings the best granules first fills the top sooner and
/// copies fewer rows. What it holds, its rows' values and places, is reserved under the query's memory.
/// </remarks>
internal sealed class TopKeep : IDisposable
{
    /// <summary>The rows a trim waits for past the kept ones at least, so that a small top is not trimmed at each batch.</summary>
    private const int LeastSlack = 4_096;

    private readonly VortexSession _session;
    private readonly VortexType _type;
    private readonly bool _descending;
    private readonly int _keep;
    private readonly QueryMemory? _memory;
    private readonly DType _dtype;
    private readonly DType _placeType;
    private StructStore _store;
    private CanonicalArena _arena;
    private StructStore? _edgeStore;
    private CanonicalArena? _edgeArena;
    private ColumnOrder? _edge;
    private int _edgeRoot;
    private long _edgePlace;
    private FilterLiteral? _edgeInteger;
    private ulong? _edgeFloat;
    private PType _edgeFloatType;

    /// <summary>Whether most rows of the last batch judged against the edge beat it: the batches come against the order.</summary>
    private bool _against;

    /// <summary>The store and arena a trim gave back, every buffer let go, which the next trim fills.</summary>
    private (StructStore Store, CanonicalArena Arena)? _spare;
    private ScratchBlock<int> _rows;
    private long _held;

    /// <param name="session">The session whose pool the rows are held in.</param>
    /// <param name="type">The type of the order's column.</param>
    /// <param name="descending">Whether the largest comes first.</param>
    /// <param name="keep">The rows kept, at least one.</param>
    /// <param name="memory">What the rows held are reserved under; null for none.</param>
    internal TopKeep(VortexSession session, VortexType type, bool descending, int keep, QueryMemory? memory)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(keep);
        _session = session;
        _type = type;
        _descending = descending;
        _keep = keep;
        _memory = memory;
        DTypeArena types = new DTypeArena();
        _dtype = VortexTypes.ToDType(VortexSchema.Create([new VortexField("value", type), new VortexField("place", VortexType.Int64)]), types);
        _placeType = VortexTypes.ToDType(VortexType.Int64, types);
        (_store, _arena) = Create();
    }

    /// <summary>The rows kept.</summary>
    internal int Keep => _keep;

    /// <summary>
    /// The value of the last row kept, once the top holds every row it keeps: what a reader may push into its filter, a row
    /// past it entering no more. Null before, or when that value is null, or of a type no filter compares.
    /// </summary>
    internal FilterLiteral? Edge =>
        _edge is not null && LiteralReader.TryRead(_edgeArena!, _edgeArena!.GetNode(_edgeRoot).GetFieldIndex(0), 0, out FilterLiteral edge) ? edge : null;

    /// <summary>
    /// Adds the rows of <paramref name="node"/>, the order's column of a batch whose row <c>i</c> lies at place
    /// <paramref name="startRow"/> + <c>i</c>, that <paramref name="selection"/> keeps (every row when empty) and that may
    /// enter the top.
    /// </summary>
    internal void Add(CanonicalArena arena, int node, int rows, ReadOnlySpan<ulong> selection, long startRow, CancellationToken cancellationToken)
    {
        Scratch.Grow(ref _rows, rows);

        // Against an integer edge, the rows that beat it are judged on vectors; against a float edge, by their keys in a loop
        // of their type; otherwise one comparison a row.
        bool vectors = _edgeInteger is not null && IsInteger(arena, node);
        int floats = vectors || _edgeFloat is null ? -1 : FloatBeating(arena, node, rows, selection, startRow, _edgeFloat.Value);
        bool judged = vectors || floats >= 0;
        ColumnOrder? order = _edge is null || judged ? null : ColumnOrder.For(arena, node, _type, _descending);
        int count = vectors ? Beating(arena, node, rows, selection, startRow, _edgeInteger!.Value) : Math.Max(floats, 0);
        for (int row = 0; !judged && row < rows; row++)
        {
            if (!selection.IsEmpty && ((selection[row >> 6] >> (row & 63)) & 1) == 0)
            {
                continue;
            }

            if (order is not null)
            {
                int against = order.CompareAcross(row, _edge!, 0);
                if (against > 0 || (against == 0 && startRow + row > _edgePlace))
                {
                    continue;
                }
            }

            _rows[count++] = row;
        }

        order?.Release();

        // Most rows of a batch beating the edge: the batches come against the order, and the next trim ranks every row.
        _against = _edge is not null && 2 * count > rows;
        if (count == 0)
        {
            return;
        }

        int values = count == rows ? node : CanonicalFilter.Apply(arena, node, _rows.AsSpan(0, count));
        Buffers.VortexBuffer placesBuffer = arena.AllocateUninitialized(count * sizeof(long), sizeof(long), out Span<byte> placeBytes);
        Span<long> places = MemoryMarshal.Cast<byte, long>(placeBytes);
        for (int i = 0; i < count; i++)
        {
            places[i] = startRow + _rows[i];
        }

        int placeNode = arena.AddPrimitive(_placeType, count, Validity.NonNullable, PType.I64, placesBuffer);
        Span<int> children = [values, placeNode];
        int root = arena.AddStruct(_dtype, count, Validity.NonNullable, children);
        StoreRows.Append(_store, arena, root, validated: true);
        _store.Commit();
        Reserve();
        if (_store.Rows >= (2 * _keep) + LeastSlack)
        {
            Trim(cancellationToken);
        }
    }

    /// <summary>How many edges the top set: another than the last one read when it moved.</summary>
    internal int Edges { get; private set; }

    /// <summary>Trims the rows held back to those kept, when they are as many at least, which sets the edge.</summary>
    internal void Settle(CancellationToken cancellationToken)
    {
        if (_store.Rows >= _keep && (_edge is null || _store.Rows > _keep))
        {
            Trim(cancellationToken);
        }
    }

    /// <summary>The places of the rows kept, ascending: the best <c>keep</c> rows met, fewer when fewer were.</summary>
    internal long[] Places(CancellationToken cancellationToken)
    {
        if (_store.Rows > _keep)
        {
            Trim(cancellationToken);
        }

        int rows = _store.Rows;
        _arena.ResetKeepingBlocks();
        int root = _store.Build(_arena, rows);
        long[] places = new long[rows];
        _arena.GetNode(_arena.GetNode(root).GetFieldIndex(1)).Values.Cast<long>()[..rows].CopyTo(places);
        Array.Sort(places);
        return places;
    }

    public void Dispose()
    {
        _store.Release();
        _arena.Reset();
        _edgeStore?.Release();
        _edgeArena?.Reset();
        _edge?.Release();
        _memory?.LetGo(_held);
        _held = 0;
        Scratch.Return(ref _rows);
    }

    /// <summary>The store's rows ranked, the best <c>keep</c> kept in a store of their own; the last of them the edge.</summary>
    private void Trim(CancellationToken cancellationToken)
    {
        int rows = _store.Rows;
        _arena.ResetKeepingBlocks();
        int root = _store.Build(_arena, rows);
        CanonicalNode built = _arena.GetNode(root);
        ColumnOrder values = ColumnOrder.For(_arena, built.GetFieldIndex(0), _type, _descending);
        ColumnOrder places = ColumnOrder.For(_arena, built.GetFieldIndex(1), VortexType.Int64, descending: false);
        Scratch.Grow(ref _rows, rows);
        for (int i = 0; i < rows; i++)
        {
            _rows[i] = i;
        }

        // A heap of the kept rows, each other row compared with its top, costs a comparison a row while few rows enter it.
        // When the batches come against the order, nearly every row enters it, at a dozen comparisons each: the rows are
        // then sorted whole by radix over keys of their values and places, where the value's order gives keys and the
        // query's budget grants them.
        ColumnOrder[] chain = [values, places];
        int kept = _against && GroupSort.TrySortByKeys(_rows, rows, chain, _memory, cancellationToken)
            ? Math.Min(rows, _keep)
            : GroupSort.Sort(_rows, rows, new ChainOrder(chain), _keep, _memory, cancellationToken);
        values.Release();
        places.Release();
        int gathered = CanonicalFilter.Apply(_arena, root, _rows.AsSpan(0, kept));

        // The store the trim before gave back, its buffers let go, or a new one.
        (StructStore store, CanonicalArena arena) = _spare ?? Create();
        _spare = null;
        StoreRows.Append(store, _arena, gathered, validated: true);
        store.Commit();
        if (kept == _keep)
        {
            SetEdge(_arena, gathered, kept - 1);
        }

        _store.Release();
        _arena.Reset();
        _spare = (_store, _arena);
        (_store, _arena) = (store, arena);
        Reserve();
    }

    /// <summary>Row <paramref name="row"/> of <paramref name="root"/>, the last row kept, copied apart as the edge.</summary>
    private void SetEdge(CanonicalArena arena, int root, int row)
    {
        Edges++;
        _edge?.Release();
        if (_edgeStore is null)
        {
            VortexSessionOptions options = _session.Options;
            _edgeStore = (StructStore)ColumnStores.Create(_dtype, QueryMemory.AccountOf(_memory), options.Extensions);
            _edgeArena = new CanonicalArena(8, QueryMemory.AccountOf(_memory));
        }
        else
        {
            // The edge before, one row, emptied: its store and arena serve the next.
            _edgeStore.Truncate(0);
            _edgeArena!.ResetKeepingBlocks();
        }

        StoreRows.Append(_edgeStore, arena, CanonicalFilter.Apply(arena, root, [row]), validated: true);
        _edgeStore.Commit();
        _edgeRoot = _edgeStore.Build(_edgeArena, 1);
        CanonicalNode edge = _edgeArena.GetNode(_edgeRoot);
        _edge = ColumnOrder.For(_edgeArena, edge.GetFieldIndex(0), _type, _descending);
        _edgePlace = _edgeArena.GetNode(edge.GetFieldIndex(1)).Values.Cast<long>()[0];

        // An integer edge, the literal the rows are compared with on vectors (Beating); null for another, or a null value.
        _edgeInteger = IsInteger(_edgeArena, edge.GetFieldIndex(0))
            && LiteralReader.TryRead(_edgeArena, edge.GetFieldIndex(0), 0, out FilterLiteral literal) && literal.Kind != FilterLiteralKind.Null
                ? literal
                : null;

        // A float edge, the key of its value in the order (FloatBeating); null for another, or a null value.
        _edgeFloat = null;
        int value = Unwrapped(_edgeArena, edge.GetFieldIndex(0));
        ref readonly CanonicalRecord record = ref _edgeArena.RecordRef(value);
        if (record.Kind == CanonicalKind.Primitive && ArenaWords.IsValid(_edgeArena, value, 0))
        {
            _edgeFloatType = record.PType;
            _edgeFloat = record.PType switch
            {
                PType.F64 => ColumnOrder.FloatKey(record.BufferA.Cast<double>()[0]) ^ ColumnOrder.FloatKeyFlip<double>(_descending),
                PType.F32 => ColumnOrder.FloatKey(record.BufferA.Cast<float>()[0]) ^ ColumnOrder.FloatKeyFlip<float>(_descending),
                PType.F16 => ColumnOrder.FloatKey(record.BufferA.Cast<Half>()[0]) ^ ColumnOrder.FloatKeyFlip<Half>(_descending),
                _ => null,
            };
        }
    }

    /// <summary>
    /// <paramref name="node"/> with its extension unwrapped and its encoding decoded where it has one, as
    /// <see cref="ColumnOrder.For"/> reads it.
    /// </summary>
    private static int Unwrapped(CanonicalArena arena, int node)
    {
        while (arena.RecordRef(node).Kind == CanonicalKind.Extension)
        {
            node = arena.GetNode(node).StorageIndex;
        }

        return EncodedForms.Canonical(arena, node);
    }

    /// <summary>
    /// Writes into <see cref="_rows"/> the rows of <paramref name="node"/>, a column of floats of the edge's width, that
    /// <paramref name="selection"/> keeps and that beat the edge, whose key in the order is <paramref name="edge"/>: a key
    /// below it, or the edge's own at a place no later, as <see cref="ColumnOrder.CompareAcross"/> would judge them. A null
    /// row does not beat a value. Returns how many; -1 when the column is not one of such floats.
    /// </summary>
    private int FloatBeating(CanonicalArena arena, int node, int rows, ReadOnlySpan<ulong> selection, long startRow, ulong edge)
    {
        node = Unwrapped(arena, node);
        ref readonly CanonicalRecord record = ref arena.RecordRef(node);
        if (record.Kind != CanonicalKind.Primitive || record.PType != _edgeFloatType)
        {
            return -1;
        }

        ReadOnlySpan<ulong> validity = ArenaWords.Validity(arena, node);
        int tied = (int)Math.Clamp(_edgePlace - startRow + 1, 0, rows);
        Span<int> into = _rows.AsSpan(0, rows);
        return _edgeFloatType switch
        {
            PType.F64 => FloatBeating(record.BufferA.Cast<double>()[..rows], validity, selection, edge, tied, _descending, into),
            PType.F32 => FloatBeating(record.BufferA.Cast<float>()[..rows], validity, selection, edge, tied, _descending, into),
            _ => FloatBeating(record.BufferA.Cast<Half>()[..rows], validity, selection, edge, tied, _descending, into),
        };
    }

    private static int FloatBeating<T>(
        ReadOnlySpan<T> values, ReadOnlySpan<ulong> validity, ReadOnlySpan<ulong> selection, ulong edge, int tied, bool descending, Span<int> into)
        where T : unmanaged, IFloatingPointIeee754<T>
    {
        // The rows the selection keeps and that hold a value, a word of 64 at a time: a filter the edge was pushed into
        // leaves few, whose keys alone are made.
        ulong flip = ColumnOrder.FloatKeyFlip<T>(descending);
        int count = 0;
        int rows = values.Length;
        int words = (rows + 63) >> 6;
        for (int w = 0; w < words; w++)
        {
            ulong candidates = w == words - 1 && (rows & 63) != 0 ? (1UL << (rows & 63)) - 1 : ulong.MaxValue;
            candidates &= selection.IsEmpty ? ulong.MaxValue : selection[w];
            candidates &= validity.IsEmpty ? ulong.MaxValue : validity[w];
            while (candidates != 0)
            {
                int row = (w << 6) + BitOperations.TrailingZeroCount(candidates);
                candidates &= candidates - 1;
                ulong key = ColumnOrder.FloatKey(values[row]) ^ flip;
                into[count] = row;
                count += key < edge || (key == edge && row < tied) ? 1 : 0;
            }
        }

        return count;
    }

    /// <summary>Whether <paramref name="node"/>, its extension unwrapped, is a column of integers: its comparison with a literal is its order's.</summary>
    private static bool IsInteger(CanonicalArena arena, int node)
    {
        CanonicalNode unwrapped = arena.GetNode(ComparisonKernels.Unwrap(arena, node));
        return unwrapped.Kind == CanonicalKind.Primitive && unwrapped.PType is PType.I8 or PType.I16 or PType.I32 or PType.I64
            or PType.U8 or PType.U16 or PType.U32 or PType.U64;
    }

    /// <summary>
    /// Writes into <see cref="_rows"/> the rows of <paramref name="node"/> that <paramref name="selection"/> keeps and that
    /// beat the edge: a value before the edge's in the order, or the edge's own at a place no later, as the comparison by
    /// <see cref="ColumnOrder.CompareAcross"/> keeps them; judged on vectors against the edge as a literal, the ties only
    /// over the rows at places no later than the edge's. A null row does not beat a value. Returns how many.
    /// </summary>
    private int Beating(CanonicalArena arena, int node, int rows, ReadOnlySpan<ulong> selection, long startRow, FilterLiteral edge)
    {
        // The verdicts a byte a row, then a bit a row: the ties and the selection joined a word of 64 rows at a time.
        int wordCount = (rows + 63) >> 6;
        Block<byte> states = Blocks.Rent<byte>(rows);
        Block<ulong> held = Blocks.Rent<ulong>(2 * wordCount);
        try
        {
            Span<byte> verdicts = states;
            Span<ulong> words = held.AsSpan(0, wordCount);
            ComparisonKernels.Compare(arena, node, _descending ? ComparisonOp.Greater : ComparisonOp.Less, edge, verdicts);
            Trilean.ToWords(verdicts, Trilean.True, equal: true, words);

            // The rows that tie with the edge beat it at a place no later than its: the first rows of the batch alone.
            int tied = (int)Math.Clamp(_edgePlace - startRow + 1, 0, rows);
            if (tied > 0)
            {
                Span<byte> equal = verdicts[..tied];
                Span<ulong> ties = held.AsSpan(wordCount, (tied + 63) >> 6);
                ComparisonKernels.Compare(arena, node, ComparisonOp.Equal, edge, equal);
                Trilean.ToWords(equal, Trilean.True, equal: true, ties);
                for (int w = 0; w < ties.Length; w++)
                {
                    words[w] |= ties[w];
                }
            }

            for (int w = 0; !selection.IsEmpty && w < wordCount; w++)
            {
                words[w] &= selection[w];
            }

            return RowIndices.FromBits(MemoryMarshal.AsBytes(words), 0, default, 0, allValid: true, rows, _rows);
        }
        finally
        {
            Blocks.Return(states);
            Blocks.Return(held);
        }
    }

    private (StructStore Store, CanonicalArena Arena) Create()
    {
        VortexSessionOptions options = _session.Options;
        MemoryAccount account = QueryMemory.AccountOf(_memory);
        return ((StructStore)ColumnStores.Create(_dtype, account, options.Extensions), new CanonicalArena(64, account));
    }

    /// <summary>What the store holds, reserved under the query's memory: its buffers grown by doubling.</summary>
    private void Reserve()
    {
        long reserved = 2 * _store.CommittedBytes;
        if (reserved > _held)
        {
            _memory?.HoldOn(reserved - _held);
        }
        else
        {
            _memory?.LetGo(_held - reserved);
        }

        _held = reserved;
    }
}
