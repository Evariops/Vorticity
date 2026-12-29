using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Indexes;
using Vorticity.Serialization;
using Vorticity.Types;

namespace Vorticity.Writing;

/// <summary>
/// The paths a writer keeps of a list column (<see cref="PathCounts"/>), declared by the columns' names.
/// </summary>
/// <param name="By">The columns whose values name an emitter: text, binary or integers.</param>
/// <param name="Lists">The list columns walked together, one to three, of text, binary or numbers.</param>
/// <param name="End">The end of the lists the paths start from.</param>
/// <param name="Measures">The integer columns each node sums.</param>
/// <param name="MostNodes">The most nodes an emitter's tree holds in an object: past them, the emitter keeps no tree there.</param>
internal sealed record PathCountsPlan(string[] By, string[] Lists, ListEnd End, string[] Measures, int MostNodes);

/// <summary>
/// A batch's rows made ready for <see cref="PathCountsBuilder"/> to fold (<see cref="PathCountsBuilder.Prepare"/>): the canonical
/// nodes of its lists, their elements and the emitter's columns, their validities copied, its measures widened. Folding it
/// reads the arena alone.
/// </summary>
internal sealed class PathsBatch
{
    internal CanonicalArena Arena = null!;
    internal int Rows;
    internal readonly int[] Lists = new int[3];
    internal readonly int[] Elements = new int[3];
    internal readonly int[] By = new int[3];
    internal readonly ScratchBlock<ulong>[] ListValidity = new ScratchBlock<ulong>[3];
    internal readonly ScratchBlock<ulong>[] ElementValidity = new ScratchBlock<ulong>[3];
    internal readonly ScratchBlock<ulong>[] ByValidity = new ScratchBlock<ulong>[3];
    internal readonly int[] ListWords = new int[3];
    internal readonly int[] ElementWords = new int[3];
    internal readonly int[] ByWords = new int[3];
    internal ScratchBlock<Int128> Values;

    internal ReadOnlySpan<ulong> ListWordsOf(int list) => ListValidity[list].AsSpan(0, ListWords[list]);

    internal ReadOnlySpan<ulong> ElementWordsOf(int list) => ElementValidity[list].AsSpan(0, ElementWords[list]);

    internal ReadOnlySpan<ulong> ByWordsOf(int column) => ByValidity[column].AsSpan(0, ByWords[column]);

    /// <summary>Copies <paramref name="words"/> into <paramref name="into"/>: their number, 0 for a column with no null.</summary>
    internal static int Copy(ReadOnlySpan<ulong> words, ref ScratchBlock<ulong> into)
    {
        if (words.IsEmpty)
        {
            return 0;
        }

        Scratch.Grow(ref into, words.Length);
        words.CopyTo(into.AsSpan());
        return words.Length;
    }

    internal void Release()
    {
        for (int i = 0; i < 3; i++)
        {
            Scratch.Return(ref ListValidity[i]);
            Scratch.Return(ref ElementValidity[i]);
            Scratch.Return(ref ByValidity[i]);
        }

        Scratch.Return(ref Values);
        Arena = null!;
    }
}

/// <summary>
/// Builds an object's <see cref="PathCounts"/> as its rows are written, in the order they are: each row folded into the tree of
/// its emitter, a node of the prefix table the emitter's own, at depth one, and each prefix of the row's lists below it. An
/// emitter whose tree would pass <see cref="PathCountsPlan.MostNodes"/> nodes gives it up for the object: its rows are no
/// longer folded, and the region names it as an emitter of no tree, which a question reads as rows. Every other tree is kept
/// whole, and answers exactly.
/// </summary>
/// <remarks>
/// <para>
/// A row takes up the previous one's path as far as their elements agree (<see cref="PathStack"/>): rows in the key's order,
/// an emitter's in time, share their stacks' roots, and a stack met again shares all of it, each shared node then neither
/// hashed, probed nor written.
/// </para>
/// <para>
/// The table is counted in the writer's account. An account that refuses it, trees past what the table numbers, a column the
/// plan names that the file lacks or holds of another type, or a row whose lists walked together are not of one length, gives
/// the region up: the file is written without it, as a builder given up leaves nothing. An index the reader may do without
/// never refuses a row.
/// </para>
/// <para>
/// <see cref="Prepare"/> runs on the line's owner while <see cref="Feed(PathsBatch)"/> folds an earlier batch on a lane. A
/// batch belongs to whoever holds it, the tree to the folds alone, which run one at a time: giving the region up stops the
/// next preparation and lets each part go where its owner is, the tree in the fold that gave up, a batch when its fold ends,
/// and the rest in <see cref="Release"/>, once the line is done.
/// </para>
/// </remarks>
internal sealed class PathCountsBuilder
{
    private readonly PathCountsPlan _plan;
    private readonly int[] _by;
    private readonly int[] _lists;
    private readonly int[] _measures;
    private readonly MemoryAccount _account;
    private PrefixTable? _table;

    // Per emitter node, the nodes its tree holds, and the emitters that gave theirs up.
    private Dictionary<int, int> _made = [];
    private HashSet<int> _givenUp = [];
    private ScratchBlock<byte> _composed;

    // The batches made ready and folded, taken back for the next, and every one made, which the builder's release gives back
    // whether a flight folded its own or not.
    private readonly Stack<PathsBatch> _spare = new Stack<PathsBatch>();
    private readonly List<PathsBatch> _batches = [];
    private PathStack? _stack;

    // The elements of the batch folded, by what names them there.
    private MetElements? _met;

    // The numbers of the elements a row does not share with the one before it, and the hash of the path each ends.
    private ScratchBlock<int> _numbers;
    private ScratchBlock<ulong> _hashes;

    // Written by a fold on a lane, read by the preparation on the line's owner.
    private volatile string? _abandoned;

    private PathCountsBuilder(PathCountsPlan plan, int[] by, int[] lists, int[] measures, MemoryAccount account)
    {
        _plan = plan;
        _by = by;
        _lists = lists;
        _measures = measures;
        _account = account;
    }

    /// <summary>The most nodes the builder's table holds, every emitter's tree together: a table's own bound, which a test sets lower.</summary>
    internal int MostTableNodes { get; set; } = PrefixTable.MostNodes;

    /// <summary>Why the region was given up; null while it lives.</summary>
    internal string? Abandoned => _abandoned;

    /// <summary>The list column the region is written on: its first list.</summary>
    internal int Field => _lists[0];

    /// <summary>The builder of <paramref name="plan"/> over a file of <paramref name="schema"/>; null when its columns are not the file's, or not of a type it reads.</summary>
    internal static PathCountsBuilder? For(PathCountsPlan plan, DType schema, MemoryAccount account)
    {
        if (plan.Lists.Length is < 1 or > PrefixQuery.MostLists || plan.By.Length is < 1 or > 3)
        {
            return null;
        }

        int[]? by = Resolve(schema, plan.By, static type => type.Kind is DTypeKind.Utf8 or DTypeKind.Binary || (type.Kind == DTypeKind.Primitive && type.PType.IsInteger()));
        int[]? lists = Resolve(schema, plan.Lists, static type =>
            type.Kind == DTypeKind.List && type.ElementType is { } element
            && (element.Kind is DTypeKind.Utf8 or DTypeKind.Binary || element.Kind == DTypeKind.Primitive));
        int[]? measures = Resolve(schema, plan.Measures, static type => type.Kind == DTypeKind.Primitive && type.PType.IsInteger());
        return by is null || lists is null || measures is null ? null : new PathCountsBuilder(plan, by, lists, measures, account);
    }

    private static int[]? Resolve(DType schema, string[] names, Func<DType, bool> reads)
    {
        int[] fields = new int[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            int field = schema.IndexOfField(names[i]);
            if (field < 0 || !reads(schema.GetField(field)))
            {
                return null;
            }

            fields[i] = field;
        }

        return fields;
    }

    /// <summary>Folds <paramref name="rows"/> rows of a batch, its top-level columns at <paramref name="fieldNodes"/>, into their emitters' trees, here and now.</summary>
    internal void Feed(CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int rows)
    {
        if (Prepare(arena, fieldNodes, rows) is { } batch)
        {
            Feed(batch);
        }
    }

    /// <summary>
    /// <paramref name="rows"/> rows of a batch, its top-level columns at <paramref name="fieldNodes"/>, made ready to fold: the
    /// lists, the emitter's columns and the measures in canonical form, which may add nodes to the batch's arena, their
    /// validities copied and the measures widened. Folding them after only reads the arena, and may run on another lane while
    /// the batch is written (<see cref="Feed(PathsBatch)"/>). Null for a builder given up.
    /// </summary>
    internal PathsBatch? Prepare(CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int rows)
    {
        if (_abandoned is not null || rows == 0)
        {
            return null;
        }

        PathsBatch batch = Spare();
        batch.Arena = arena;
        batch.Rows = rows;
        for (int i = 0; i < _lists.Length; i++)
        {
            (batch.Lists[i], batch.Elements[i]) = PrefixList.Canonical(arena, fieldNodes[_lists[i]]);
            batch.ListWords[i] = PathsBatch.Copy(ArenaWords.Validity(arena, batch.Lists[i]), ref batch.ListValidity[i]);
            batch.ElementWords[i] = PathsBatch.Copy(ArenaWords.Validity(arena, batch.Elements[i]), ref batch.ElementValidity[i]);
        }

        for (int i = 0; i < _by.Length; i++)
        {
            int canonical = EncodedForms.Canonical(arena, fieldNodes[_by[i]]);
            CanonicalKind kind = arena.RecordRef(canonical).Kind;
            if (kind is not (CanonicalKind.VarBinView or CanonicalKind.Primitive))
            {
                _abandoned = $"its emitter is named by text, binary or numbers, and a column decodes to {kind}";
                batch.Release();
                lock (_spare)
                {
                    _spare.Push(batch);
                }

                return null;
            }

            batch.By[i] = canonical;
            batch.ByWords[i] = PathsBatch.Copy(ArenaWords.Validity(arena, canonical), ref batch.ByValidity[i]);
        }

        // The measures, each widened to 128 bits once a batch, row by row, a null as nothing added.
        int width = _measures.Length;
        Scratch.Grow(ref batch.Values, Math.Max(1, rows * width));
        Span<Int128> values = batch.Values.AsSpan(0, Math.Max(1, rows * width));
        for (int m = 0; m < width; m++)
        {
            int node = fieldNodes[_measures[m]];
            PrefixQuery.Measure(arena, node, arena.GetNode(EncodedForms.Canonical(arena, node)).PType, values, m, width, rows);
        }

        return batch;
    }

    /// <summary>
    /// Folds a batch <see cref="Prepare"/> made ready into its emitters' trees, then takes it back; one batch at a time, in the
    /// order the file holds them. A region given up lets its tree go here, where nothing else reads it, and the batch's blocks.
    /// </summary>
    internal void Feed(PathsBatch batch)
    {
        try
        {
            if (_abandoned is null)
            {
                PrefixTable table = _table ??= new PrefixTable(_measures.Length, _account, MostTableNodes);
                if (Fold(table, batch) is { } why)
                {
                    _abandoned = why;
                }
            }
        }
        catch (VortexMemoryException)
        {
            _abandoned = "the writer's account refused its tree";
        }
        catch (VortexUnsupportedException)
        {
            // The table numbers its nodes and its elements' bytes in 32 bits: past them, the index is given up, not the file.
            _abandoned = "the trees passed what a prefix table numbers";
        }
        finally
        {
            if (_abandoned is not null)
            {
                ReleaseTree();
                batch.Release();
            }

            lock (_spare)
            {
                _spare.Push(batch);
            }
        }
    }

    /// <summary>A batch of the builder's own, made or taken back.</summary>
    private PathsBatch Spare()
    {
        lock (_spare)
        {
            if (_spare.TryPop(out PathsBatch? spare))
            {
                return spare;
            }

            PathsBatch made = new PathsBatch();
            _batches.Add(made);
            return made;
        }
    }

    /// <summary>Folds the batch's rows into their emitters' trees: null, or why the region is given up.</summary>
    private string? Fold(PrefixTable table, PathsBatch batch)
    {
        CanonicalArena arena = batch.Arena;
        int rows = batch.Rows;
        int lists = _lists.Length;
        PrefixList first = new PrefixList(arena, batch.Lists[0], batch.Elements[0], batch.ListWordsOf(0), batch.ElementWordsOf(0));
        PrefixList second = lists > 1 ? new PrefixList(arena, batch.Lists[1], batch.Elements[1], batch.ListWordsOf(1), batch.ElementWordsOf(1)) : default;
        PrefixList third = lists > 2 ? new PrefixList(arena, batch.Lists[2], batch.Elements[2], batch.ListWordsOf(2), batch.ElementWordsOf(2)) : default;
        PrefixValues by0 = new PrefixValues(arena, batch.By[0], batch.ByWordsOf(0));
        PrefixValues by1 = _by.Length > 1 ? new PrefixValues(arena, batch.By[1], batch.ByWordsOf(1)) : default;
        PrefixValues by2 = _by.Length > 2 ? new PrefixValues(arena, batch.By[2], batch.ByWordsOf(2)) : default;

        int width = _measures.Length;
        ReadOnlySpan<Int128> values = batch.Values.AsSpan(0, Math.Max(1, rows * width));
        bool fromLast = _plan.End == ListEnd.Last;

        // The row folded last in the batch, its emitter, its lists and its path's levels, the emitter's node the first, which the
        // next row takes up as far as their elements agree.
        PathStack stack = _stack ??= new PathStack(width);
        MetElements met = _met ??= new MetElements(lists);
        met.Next();
        int previous = -1;
        int emitter = 0;
        bool givenUp = false;
        int previousStart0 = 0;
        int previousStart1 = 0;
        int previousStart2 = 0;
        int previousCount = 0;
        for (int r = 0; r < rows; r++)
        {
            ReadOnlySpan<Int128> row = values.Slice(r * width, width);

            // The emitter: its columns' values composed as a path's element is, a node at depth one; the last row's when its
            // values are the same, its tree's levels left open.
            bool sameEmitter = previous >= 0 && by0.Same(r, previous)
                && (_by.Length < 2 || by1.Same(r, previous)) && (_by.Length < 3 || by2.Same(r, previous));
            previous = r;
            if (!sameEmitter)
            {
                stack.CloseTo(table, 0);
                emitter = table.Child(0, Key(r, in by0, in by1, in by2));
                givenUp = _givenUp.Contains(emitter);
                if (!givenUp)
                {
                    stack.Push(emitter);
                }
            }

            // An emitter that gave its tree up is not folded: its rows are read as rows.
            if (givenUp)
            {
                continue;
            }

            (int start0, int count) = first.Range(r);
            (int start1, int count1) = lists > 1 ? second.Range(r) : (0, count);
            (int start2, int count2) = lists > 2 ? third.Range(r) : (0, count);
            if (count1 != count || count2 != count)
            {
                stack.CloseTo(table, 0);
                return $"its lists are walked together, element by element, and a row holds lists of {count}, {count1} and {count2} elements";
            }

            // The elements this row shares with the last one of its emitter: their levels stay open.
            int d = 0;
            if (sameEmitter)
            {
                int shared = Math.Min(count, stack.Levels - 1);
                while (d < shared)
                {
                    int at = fromLast ? count - 1 - d : d;
                    int was = fromLast ? previousCount - 1 - d : d;
                    if (!first.Same(start0 + at, previousStart0 + was) || (lists > 1 && !second.Same(start1 + at, previousStart1 + was))
                        || (lists > 2 && !third.Same(start2 + at, previousStart2 + was)))
                    {
                        break;
                    }

                    d++;
                }

                stack.CloseTo(table, 1 + d);
            }

            previousStart0 = start0;
            previousStart1 = start1;
            previousStart2 = start2;
            previousCount = count;
            ref int made = ref CollectionsMarshal.GetValueRefOrAddDefault(_made, emitter, out _);
            stack.Reserve(count - d);

            // The row's other elements numbered, and their paths' nodes asked for, before the first of them is looked for.
            int more = count - d;
            Scratch.Grow(ref _numbers, more);
            Scratch.Grow(ref _hashes, more);
            ulong path = table.PathHash(stack.Top);
            for (int i = 0; i < more; i++)
            {
                int at = fromLast ? count - 1 - d - i : d + i;
                int slot = met.Slot(first.Name(start0 + at), lists > 1 ? second.Name(start1 + at) : default, lists > 2 ? third.Name(start2 + at) : default, out bool known);
                ulong hash;
                int element;
                if (known)
                {
                    (hash, element) = met.At(slot);
                }
                else
                {
                    int size = PrefixTable.Compose(ref _composed, 0, start0 + at, start1 + at, start2 + at, in first, in second, in third, lists);
                    ReadOnlySpan<byte> bytes = _composed.AsSpan(0, size);
                    hash = PrefixTable.HashOf(bytes);
                    element = table.Number(hash, bytes);
                    met.Set(slot, hash, element);
                }

                path = PrefixTable.HashOf(path, hash);
                _numbers[i] = element;
                _hashes[i] = path;
            }

            table.Fetch(_hashes.AsSpan(0, more));
            for (int i = 0; i < more; i++)
            {
                // A tree past its most nodes is given up for the object: what it folded stays, unwritten.
                int before = table.Count;
                int child = made < _plan.MostNodes ? table.Child(stack.Top, _hashes[i], _numbers[i]) : table.Find(stack.Top, _hashes[i], _numbers[i]);
                if (child < 0)
                {
                    _givenUp.Add(emitter);
                    givenUp = true;
                    stack.CloseTo(table, 0);
                    break;
                }

                made += table.Count - before;
                stack.Push(child);
            }

            // Through every level, written as each closes, and ending at the deepest.
            if (!givenUp)
            {
                stack.Add(row);
                table.FoldEnding(stack.Top, row);
            }
        }

        stack.CloseTo(table, 0);
        return null;
    }

    /// <summary>Row <paramref name="row"/>'s emitter: its columns' values composed as a path's element is.</summary>
    private ReadOnlySpan<byte> Key(int row, in PrefixValues by0, in PrefixValues by1, in PrefixValues by2)
    {
        int size = Size(by0, row) + (_by.Length > 1 ? Size(by1, row) : 0) + (_by.Length > 2 ? Size(by2, row) : 0);
        Scratch.Grow(ref _composed, size);
        PrefixTable.Composer key = new PrefixTable.Composer(_composed.AsSpan(0, size));
        bool valid0 = by0.Value(row, out ReadOnlySpan<byte> b0);
        key.Add(valid0, b0);
        if (_by.Length > 1)
        {
            bool valid1 = by1.Value(row, out ReadOnlySpan<byte> b1);
            key.Add(valid1, b1);
        }

        if (_by.Length > 2)
        {
            bool valid2 = by2.Value(row, out ReadOnlySpan<byte> b2);
            key.Add(valid2, b2);
        }

        return key.Written;
    }

    private static int Size(in PrefixValues column, int row) =>
        PrefixTable.Composer.Size(column.Value(row, out ReadOnlySpan<byte> bytes) ? bytes.Length : 0);

    /// <summary>The region's bytes: each emitter's tree whole, or its key alone for one that gave its tree up; null when the builder was given up or saw no row.</summary>
    internal byte[]? Finish()
    {
        try
        {
            return _abandoned is null && _table is { } table ? PathTrees.Write(table, _by, _lists, _measures, _plan.End, _givenUp) : null;
        }
        finally
        {
            Release();
        }
    }

    /// <summary>The tree and what the folds keep beside it, given back: only by a fold, or once the line is done.</summary>
    private void ReleaseTree()
    {
        _table?.Release();
        _table = null;
        _made = [];
        _givenUp = [];
        Scratch.Return(ref _composed);
        Scratch.Return(ref _numbers);
        Scratch.Return(ref _hashes);
        _stack?.Release();
        _stack = null;
        _met?.Release();
        _met = null;
    }

    /// <summary>Gives the tree's blocks back, and those of every batch made ready: once no preparation nor fold runs.</summary>
    internal void Release()
    {
        ReleaseTree();
        lock (_spare)
        {
            foreach (PathsBatch batch in _batches)
            {
                batch.Release();
            }

            _batches.Clear();
            _spare.Clear();
        }
    }
}

/// <summary>
/// What the writer and the rollups share of a list's paths (<see cref="PathCounts"/>): a tree folded into a prefix table, and a
/// table whose nodes at depth one are emitters written as a region.
/// </summary>
internal static class PathTrees
{
    /// <summary>
    /// Folds <paramref name="tree"/>, an emitter's tree of <paramref name="counts"/>, into <paramref name="table"/> below
    /// <paramref name="root"/>, its own node: each node found by its parent's and its element, its ending rows and sums added
    /// where it ends, and its total, its own, its others' and its descendants', where the rows pass through it. Measure
    /// <c>m</c> of the table is measure <c>measureOf[m]</c> of the tree. <paramref name="numbers"/> keeps the numbers of the
    /// elements from one tree of <paramref name="counts"/> to the next.
    /// </summary>
    internal static void Fold(PrefixTable table, int root, PathCounts counts, PathTree tree, ReadOnlySpan<int> measureOf, ref PathNumbers numbers) =>
        _ = Fold(table, root, counts, tree, measureOf, ref numbers, first: 0, room: null, out _);

    /// <summary>
    /// <see cref="Fold(PrefixTable, int, PathCounts, PathTree, ReadOnlySpan{int}, ref PathNumbers)"/> from node
    /// <paramref name="first"/> on, those before it folded into another table, as far as <paramref name="room"/> lets the table
    /// grow: the node to go on from, the tree's count once done, and what the table lacked otherwise.
    /// </summary>
    internal static int Fold(
        PrefixTable table, int root, PathCounts counts, PathTree tree, ReadOnlySpan<int> measureOf, ref PathNumbers numbers, int first, PrefixRoom? room, out long lacked)
    {
        lacked = 0;
        int nodes = tree.Count;
        int measures = measureOf.Length;
        int kept = tree.Measures;
        long[] rows = new long[nodes];
        Int128[] sums = new Int128[Math.Max(1, nodes * measures)];
        Int128[] ending = new Int128[Math.Max(1, measures)];

        // The totals, from the leaves: a child after its parent, so each node's children add to it before it adds to its own.
        for (int node = nodes - 1; node >= 0; node--)
        {
            rows[node] += tree.EndingRows[node] + tree.OtherRows[node];
            for (int m = 0; m < measures; m++)
            {
                int at = (node * kept) + measureOf[m];
                sums[(node * measures) + m] += tree.EndingSums[at] + tree.OtherSums[at];
            }

            if (tree.Parent[node] is int parent and >= 0)
            {
                rows[parent] += rows[node];
                for (int m = 0; m < measures; m++)
                {
                    sums[(parent * measures) + m] += sums[(node * measures) + m];
                }
            }
        }

        // Each node's paths hashed from its parent's, and its node in the table asked for, a run of nodes ahead of the first
        // of them being looked for.
        numbers.Of(counts);
        int[] map = new int[nodes];
        ulong[] paths = new ulong[nodes];
        paths[0] = table.PathHash(root);
        map[0] = root;
        map.AsSpan(1).Fill(-1);
        for (int node = 1; node < first; node++)
        {
            paths[node] = PrefixTable.HashOf(paths[tree.Parent[node]], PrefixTable.HashOf(counts.Element(tree.Element[node])));
        }

        for (int start = first; start < nodes; start += FoldedNodes)
        {
            int stop = Math.Min(start + FoldedNodes, nodes);
            if (room is not null && !HasRoom(table, counts, tree, paths, start, stop, room, out lacked))
            {
                return start;
            }

            // The nodes that lead to these, folded into another table, are made in this one as they are met.
            for (int node = Math.Max(start, 1); first > 0 && node < stop; node++)
            {
                if (tree.Parent[node] < start)
                {
                    Lead(table, counts, tree, map, tree.Parent[node], ref numbers);
                }
            }

            for (int node = Math.Max(start, 1); node < stop; node++)
            {
                map[node] = numbers.Number(table, tree.Element[node]);
                paths[node] = PrefixTable.HashOf(paths[tree.Parent[node]], table.ElementHash(map[node]));
            }

            table.Fetch(paths.AsSpan(start, stop - start));
            for (int node = start; node < stop; node++)
            {
                map[node] = node == 0 ? root : table.Child(map[tree.Parent[node]], paths[node], map[node]);
                table.Add(map[node], rows[node], sums.AsSpan(node * measures, measures), ending: false);
                for (int m = 0; m < measures; m++)
                {
                    ending[m] = tree.EndingSums[(node * kept) + measureOf[m]];
                }

                table.Add(map[node], tree.EndingRows[node], ending.AsSpan(0, measures), ending: true);
            }

            room?.Taken();
        }

        return nodes;
    }

    /// <summary>
    /// Whether <paramref name="table"/> has the room for nodes [<paramref name="start"/>, <paramref name="stop"/>) of
    /// <paramref name="tree"/>, or for those it does not hold, looked for once there is not for all of them; the hashes of their
    /// paths then in <paramref name="paths"/>.
    /// </summary>
    private static bool HasRoom(PrefixTable table, PathCounts counts, PathTree tree, ulong[] paths, int start, int stop, PrefixRoom room, out long lacked)
    {
        long bytes = 0;
        for (int node = Math.Max(start, 1); node < stop; node++)
        {
            bytes += counts.Element(tree.Element[node]).Length;
        }

        if (room.For(table.GrowthFor(stop - start, stop - start, bytes)))
        {
            lacked = 0;
            return true;
        }

        int elements = 0;
        bytes = 0;
        for (int node = Math.Max(start, 1); node < stop; node++)
        {
            ReadOnlySpan<byte> element = counts.Element(tree.Element[node]);
            ulong hash = PrefixTable.HashOf(element);
            paths[node] = PrefixTable.HashOf(paths[tree.Parent[node]], hash);
            if (!table.HoldsElement(hash))
            {
                elements++;
                bytes += element.Length;
            }
        }

        int first = Math.Max(start, 1);
        lacked = table.GrowthFor(first < stop ? table.NotHeld(paths.AsSpan(first, stop - first)) : 0, elements, bytes);
        return room.For(lacked);
    }

    /// <summary>The nodes of the path that leads to <paramref name="node"/>, itself the last, made in <paramref name="table"/> where they are not mapped yet, with no row.</summary>
    private static void Lead(PrefixTable table, PathCounts counts, PathTree tree, int[] map, int node, ref PathNumbers numbers)
    {
        Stack<int> path = [];
        for (; map[node] < 0; node = tree.Parent[node])
        {
            path.Push(node);
        }

        int at = map[node];
        while (path.TryPop(out int below))
        {
            at = table.Child(at, numbers.Number(table, tree.Element[below]));
            map[below] = at;
        }
    }

    /// <summary>The nodes of a tree asked for at a time as it folds.</summary>
    private const int FoldedNodes = 256;

    /// <summary>
    /// The region of <paramref name="table"/>, whose nodes at depth one are emitters: each emitter's tree whole, or its key alone
    /// for one of <paramref name="givenUp"/>, which keeps no tree.
    /// </summary>
    internal static byte[] Write(PrefixTable table, int[] by, int[] lists, int[] measureFields, ListEnd end, ISet<int> givenUp)
    {
        int count = table.Count;
        int measures = measureFields.Length;
        int[] emitterOf = new int[count];
        emitterOf[0] = -1;

        // Each node's emitter, a parent made before its children; the nodes of an emitter that gave its tree up are not written.
        List<int> emitters = [];
        bool[] kept = new bool[count];
        for (int node = 1; node < count; node++)
        {
            int parent = table.Parent(node);
            emitterOf[node] = parent == 0 ? node : emitterOf[parent];
            if (parent == 0)
            {
                emitters.Add(node);
            }

            kept[node] = !givenUp.Contains(emitterOf[node]);
        }

        // The rows and sums of each node's children, which its others leave out.
        long[] childRows = new long[count];
        Int128[] childSums = new Int128[Math.Max(1, count * measures)];
        for (int node = count - 1; node >= 1; node--)
        {
            int parent = table.Parent(node);
            if (!kept[node] || parent == 0)
            {
                continue;
            }

            childRows[parent] += table.Rows(node);
            ReadOnlySpan<Int128> sums = table.Sums(node);
            for (int m = 0; m < measures; m++)
            {
                childSums[(parent * measures) + m] += sums[m];
            }
        }

        // The elements, each once, numbered as first met; the emitters by their keys.
        int[] written = new int[table.Elements];
        written.AsSpan().Fill(-1);
        List<int> elements = [];
        for (int node = 1; node < count; node++)
        {
            if (kept[node] && table.Parent(node) != 0 && written[table.NumberOf(node)] < 0)
            {
                written[table.NumberOf(node)] = elements.Count;
                elements.Add(table.NumberOf(node));
            }
        }

        emitters.Sort((a, b) => table.Element(a).SequenceCompareTo(table.Element(b)));

        // Each kept emitter's block: its own node, then its nodes in the order they were made, a parent before its children.
        List<byte>[] blocks = new List<byte>[emitters.Count];
        int[] nodeCounts = new int[emitters.Count];
        int[] rank = new int[count];
        Dictionary<int, int> blockOf = [];
        for (int i = 0; i < emitters.Count; i++)
        {
            blocks[i] = [];
            if (!kept[emitters[i]])
            {
                continue;
            }

            blockOf.Add(emitters[i], i);
            nodeCounts[i] = 1;
            Node(blocks[i], table, emitters[i], -1, -1, childRows, childSums, measures);
        }

        int emitter = 0;
        int e = 0;
        for (int node = 1; node < count; node++)
        {
            if (!kept[node] || table.Parent(node) == 0)
            {
                continue;
            }

            // The nodes a run of rows made are one emitter's.
            if (emitterOf[node] != emitter)
            {
                emitter = emitterOf[node];
                e = blockOf[emitter];
            }

            rank[node] = nodeCounts[e]++;
            Node(blocks[e], table, node, rank[table.Parent(node)], written[table.NumberOf(node)], childRows, childSums, measures);
        }

        List<byte> head = [PathCounts.Version];
        Fields(head, by);
        Fields(head, lists);
        Fields(head, measureFields);
        head.Add(end == ListEnd.Last ? (byte)1 : (byte)0);
        Span<byte> share = stackalloc byte[sizeof(double)];
        System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(share, 0);
        head.AddRange(share);
        PathCounts.WriteCount(head, (ulong)elements.Count);
        foreach (int number in elements)
        {
            ReadOnlySpan<byte> element = table.ElementBytes(number);
            PathCounts.WriteCount(head, (ulong)element.Length);
            head.AddRange(element);
        }

        PathCounts.WriteCount(head, (ulong)emitters.Count);
        long length = 0;
        for (int i = 0; i < emitters.Count; i++)
        {
            ReadOnlySpan<byte> key = table.Element(emitters[i]);
            PathCounts.WriteCount(head, (ulong)key.Length);
            head.AddRange(key);
            head.Add(kept[emitters[i]] ? (byte)1 : (byte)0);
            PathCounts.WriteCount(head, (ulong)nodeCounts[i]);
            PathCounts.WriteCount(head, (ulong)blocks[i].Count);
            length += blocks[i].Count;
        }

        byte[] region = new byte[checked(head.Count + length)];
        head.CopyTo(region);
        int at = head.Count;
        foreach (List<byte> block in blocks)
        {
            block.CopyTo(region, at);
            at += block.Count;
        }

        return region;
    }

    /// <summary>A node: its parent's rank and its element's number, each plus one, its ending rows and sums, its others'.</summary>
    private static void Node(List<byte> block, PrefixTable table, int node, int parentRank, int element, long[] childRows, Int128[] childSums, int measures)
    {
        int start = block.Count;
        CollectionsMarshal.SetCount(block, checked(start + (4 * Varint.MaxLength64) + (2 * measures * PathCounts.MaxSumLength)));
        Span<byte> into = CollectionsMarshal.AsSpan(block)[start..];
        int at = Varint.Write(into, (ulong)(parentRank + 1));
        at += Varint.Write(into[at..], (ulong)(element + 1));
        at += Varint.Write(into[at..], (ulong)table.EndingRows(node));
        ReadOnlySpan<Int128> ending = table.EndingSums(node);
        for (int m = 0; m < measures; m++)
        {
            at += PathCounts.WriteSum(into[at..], ending[m]);
        }

        at += Varint.Write(into[at..], (ulong)(table.Rows(node) - table.EndingRows(node) - childRows[node]));
        ReadOnlySpan<Int128> through = table.Sums(node);
        for (int m = 0; m < measures; m++)
        {
            at += PathCounts.WriteSum(into[at..], through[m] - ending[m] - childSums[(node * measures) + m]);
        }

        CollectionsMarshal.SetCount(block, start + at);
    }

    private static void Fields(List<byte> into, int[] fields)
    {
        PathCounts.WriteCount(into, (ulong)fields.Length);
        foreach (int field in fields)
        {
            PathCounts.WriteCount(into, (ulong)field);
        }
    }
}

/// <summary>The numbers a <see cref="PrefixTable"/> gave the elements of one region of paths, each asked for once, as a tree first names it.</summary>
internal struct PathNumbers
{
    private PathCounts? _counts;
    private int[]? _numbers;

    /// <summary>The region the elements are of from now on: what was known is kept when it is the same.</summary>
    internal void Of(PathCounts counts)
    {
        if (!ReferenceEquals(_counts, counts))
        {
            _counts = counts;
            _numbers = new int[counts.Elements];
        }
    }

    /// <summary>The number in <paramref name="table"/> of element <paramref name="element"/> of the region.</summary>
    internal readonly int Number(PrefixTable table, int element)
    {
        ref int number = ref _numbers![element];
        if (number == 0)
        {
            number = table.Number(_counts!.Element(element)) + 1;
        }

        return number - 1;
    }
}

/// <summary>
/// The paths of a list summed over the objects or rollups a rollup covers, with no row read: each child's tree of an emitter
/// folded into the rollup's, the emitter's own node at depth one. An emitter whose tree a child gave up, or whose tree passes
/// the most nodes, keeps none; children whose paths are of other columns break the merge.
/// </summary>
/// <remarks>
/// An emitter's summed tree only grows as children are folded into it: one that passes the most nodes is given up at once,
/// and no child's tree of it is folded after, so that the table holds at most the most nodes and one child's tree an
/// emitter, where it held the sum of every child's.
/// </remarks>
internal sealed class PathMerge(int mostNodes)
{
    private PrefixTable? _table;
    private PathCounts? _shape;
    private readonly HashSet<int> _givenUp = [];
    private readonly Dictionary<int, int> _sizes = [];
    private bool _broken;

    /// <summary>The nodes the merge holds, the root and the emitters' own included: what it costs, for a test.</summary>
    internal int Nodes => _table?.Count ?? 0;

    /// <summary>Adds a child's paths.</summary>
    internal void Add(PathCounts counts)
    {
        if (_broken)
        {
            return;
        }

        if (_shape is not { } shape)
        {
            _shape = counts;
            _table = new PrefixTable(counts.MeasureFields.Length, (QueryMemory?)null);
        }
        else if (shape.End != counts.End || !shape.ByFields.AsSpan().SequenceEqual(counts.ByFields)
            || !shape.ListFields.AsSpan().SequenceEqual(counts.ListFields) || !shape.MeasureFields.AsSpan().SequenceEqual(counts.MeasureFields))
        {
            _broken = true;
            return;
        }

        PrefixTable table = _table!;
        PathNumbers numbers = default;
        int[] identity = new int[counts.MeasureFields.Length];
        for (int m = 0; m < identity.Length; m++)
        {
            identity[m] = m;
        }

        for (int e = 0; e < counts.Emitters; e++)
        {
            int emitter = table.Child(0, counts.KeyOf(e));
            if (!counts.IsComplete(e))
            {
                _givenUp.Add(emitter);
            }
            else if (!_givenUp.Contains(emitter))
            {
                int before = table.Count;
                PathTrees.Fold(table, emitter, counts, counts.TreeOf(e), identity, ref numbers);
                ref int size = ref CollectionsMarshal.GetValueRefOrAddDefault(_sizes, emitter, out _);
                size += table.Count - before;
                if (size > mostNodes)
                {
                    _givenUp.Add(emitter);
                }
            }
        }
    }

    /// <summary>The rollup's region of these paths; null when the merge broke or saw none. Its table given back.</summary>
    internal byte[]? Finish()
    {
        if (_broken || _table is not { } table || _shape is not { } shape)
        {
            Release();
            return null;
        }

        try
        {
            // An emitter whose summed tree passed the most nodes keeps none, given up as it passed them: a question on it
            // descends to the children.
            return PathTrees.Write(table, shape.ByFields, shape.ListFields, shape.MeasureFields, shape.End, _givenUp);
        }
        finally
        {
            Release();
        }
    }

    internal void Release()
    {
        _table?.Release();
        _table = null;
    }
}
