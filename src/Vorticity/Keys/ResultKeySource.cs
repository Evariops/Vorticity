using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Paging;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Keys;

/// <summary>
/// The entries of a column of a query's result, which has no zone map nor index to walk: its non-null values in the cursor's
/// total order, ties by their row -- their place in the result. They are sorted once (<see cref="ExternalSort"/>), and set
/// aside in pages in that order, which stay in memory for as long as there is room for them. A key is found by a bisection of
/// the pages' first keys, then of one page.
/// </summary>
/// <remarks>
/// <para>
/// A page holds as many entries as it takes, one at least: keys of eight bytes each with its row; texts their bytes end to
/// end, then the rows, and where each text ends. Each lies in a queue of its own, and is taken from it only for as long as it
/// is looked into.
/// </para>
/// <para>
/// Who walks the cursor reads its key and its row at any time, between two calls: the entries around the cursor's are copied
/// out of their page (<see cref="Window"/>), so that nothing has to stay in memory for a reader that does not come back.
/// </para>
/// </remarks>
internal sealed class ResultKeySource : KeySource, ISpillable
{
    /// <summary>The bytes of a page's first key kept in memory at most: a longer one that starts alike is read again.</summary>
    private const int KeptBytes = 32;

    private const ulong SignBit = 1UL << 63;

    // Ends the query, for a cursor nobody disposes of too.
    private readonly WorkOwner _owner;
    private readonly Workspace _space;
    private readonly bool _isBytes;

    // The pages, each what reads it back out of its queue; the entries before each, then all of them.
    private readonly List<(Spool Pages, ChunkReader Reader)> _pages = [];
    private readonly List<long> _before = [0];

    // The first key of each page: its eight bytes, or where its start ends among the starts of all, and its whole length.
    private readonly List<ulong> _firsts = [];
    private readonly List<byte> _kept = [];
    private readonly List<(int End, int Length)> _keptEnds = [];

    // The entries around the cursor's, and which of them it is on, -1 for none.
    private readonly Window _window = new Window();
    private int _at = -1;

    // The page taken from its queue and not back in it yet, -1 for none.
    private int _taken = -1;

    // While nothing is asked of it, the cursor is its caller's.
    private Work.Visit _away;
    private bool _disposed;

    private ResultKeySource(FilterLiteralKind kind, Work work)
    {
        KeyKind = kind;
        _isBytes = kind == FilterLiteralKind.Bytes;
        _owner = new WorkOwner(work);
        _space = work.Open(this);
    }

    internal override FilterLiteralKind KeyKind { get; }

    internal override long? EntryCount => _before[^1];

    internal override int Runs => 1;

    internal override bool IsValid => _at >= 0;

    internal override FilterLiteral Key => _isBytes ? FilterLiteral.From(KeyBytes) : Decode(_window.Key(_at), KeyKind);

    internal override ReadOnlySpan<byte> KeyBytes => _isBytes ? _window.Text(_at) : default;

    internal override long Row => _window.Row(_at);

    private long Position => _window.First + _at;

    private Work Work => _owner.Work;

    /// <summary>
    /// A source over the values of <paramref name="column"/> in <paramref name="batches"/>, each entry's row its place among
    /// them; the batches are read to their end and disposed.
    /// </summary>
    /// <param name="batches">The result's batches, in the order it delivers them.</param>
    /// <param name="column">The column.</param>
    /// <param name="kind">Its key domain: integers, floats or bytes.</param>
    /// <param name="session">The session whose types the entries are of.</param>
    /// <param name="work">The query whose memory the entries are held in, which the source ends.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    internal static async ValueTask<KeySource> ReadAsync(
        IAsyncEnumerator<RecordBatch> batches, FieldExpr column, FilterLiteralKind kind, VortexSession session, Work work, CancellationToken cancellationToken)
    {
        ResultKeySource source = new ResultKeySource(kind, work);
        try
        {
            VortexSchema schema = VortexSchema.Create([
                new VortexField("key", kind == FilterLiteralKind.Bytes ? VortexType.Binary : VortexType.UInt64), new VortexField("row", VortexType.Int64)]);
            SortKey key = new SortKey(new ColumnFieldExpr(schema[0].Name), schema[0].Type, Descending: false);
            ExternalSort sort = new ExternalSort(session, schema, [key], [0, 1], work, GroupBatches.Rows);
            await using (sort.ConfigureAwait(false))
            {
                await GatherAsync(batches, column, new Slices(kind, schema, session), sort, cancellationToken).ConfigureAwait(false);
                IAsyncEnumerator<RecordBatch> sorted = sort.SortedAsync(cancellationToken);
                await using (sorted.ConfigureAwait(false))
                {
                    await source.FillAsync(sorted, cancellationToken).ConfigureAwait(false);
                }
            }

            source._away = work.AtCaller();
            return source;
        }
        catch
        {
            await source.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The entries of <paramref name="column"/> added to <paramref name="sort"/>, a slice of them at a time.</summary>
    private static async ValueTask GatherAsync(
        IAsyncEnumerator<RecordBatch> batches, FieldExpr column, Slices slices, ExternalSort sort, CancellationToken cancellationToken)
    {
        await using (batches.ConfigureAwait(false))
        {
            using (slices)
            {
                while (await batches.MoveNextAsync().ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    RecordBatch batch = batches.Current;
                    CanonicalArena arena = batch.Arena;
                    int rows = batch.RowCount;
                    int node = ComparisonKernels.Unwrap(arena, FilterEvaluator.Resolve(arena, batch.RootIndex, column, rows));
                    for (int from = 0; from < rows;)
                    {
                        from = slices.Take(arena, node, from, rows, batch.StartRow, out int root);
                        if (root >= 0)
                        {
                            await sort.AddAsync(slices.Arena, root, cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
    }

    /// <summary>The entries of <paramref name="sorted"/>, in key order, set aside in pages.</summary>
    private async ValueTask FillAsync(IAsyncEnumerator<RecordBatch> sorted, CancellationToken cancellationToken)
    {
        FieldExpr key = new ColumnFieldExpr("key");
        FieldExpr row = new ColumnFieldExpr("row");
        using Filling filling = new Filling(this);
        while (await sorted.MoveNextAsync().ConfigureAwait(false))
        {
            RecordBatch batch = sorted.Current;
            int keys = Unwrapped(batch, key);
            int places = Unwrapped(batch, row);
            for (int next = 0; next < batch.RowCount;)
            {
                using Step step = await _space.StepAsync(cancellationToken);
                next = filling.Add(in step, batch.Arena, keys, places, next, batch.RowCount);
            }
        }

        for (bool isDone = false; !isDone;)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            isDone = filling.TryEnd(in step);
        }

        static int Unwrapped(RecordBatch batch, FieldExpr column) =>
            EncodedForms.Canonical(batch.Arena, ComparisonKernels.Unwrap(batch.Arena, FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, column, batch.RowCount)));
    }

    /// <summary>A page of <paramref name="entries"/> entries, whose first key is <paramref name="key"/> or <paramref name="text"/>, comes after the others.</summary>
    private void AddPage(Spool pages, int entries, ulong key, ReadOnlySpan<byte> text)
    {
        _pages.Add((pages, new ChunkReader(pages)));
        _before.Add(_before[^1] + entries);
        _firsts.Add(key);
        if (_isBytes)
        {
            _kept.AddRange(text[..Math.Min(text.Length, KeptBytes)]);
            _keptEnds.Add((_kept.Count, text.Length));
        }
    }

    internal override async ValueTask<bool> SeekAsync(FilterLiteral key, SeekMode op, CancellationToken cancellationToken)
    {
        if (op == SeekMode.Exact)
        {
            long first = await BoundAsync(key, upper: false, cancellationToken).ConfigureAwait(false);
            return await SeekRankAsync(first < await BoundAsync(key, upper: true, cancellationToken).ConfigureAwait(false) ? first : -1, cancellationToken).ConfigureAwait(false);
        }

        bool upper = op is SeekMode.After or SeekMode.AtOrBefore;
        long bound = await BoundAsync(key, upper, cancellationToken).ConfigureAwait(false);
        return await SeekRankAsync(op is SeekMode.AtOrAfter or SeekMode.After ? bound : bound - 1, cancellationToken).ConfigureAwait(false);
    }

    internal override ValueTask<bool> SeekFirstAsync(CancellationToken cancellationToken) => SeekRankAsync(0, cancellationToken);

    internal override ValueTask<bool> SeekLastAsync(CancellationToken cancellationToken) => SeekRankAsync(_before[^1] - 1, cancellationToken);

    internal override ValueTask<bool> NextAsync(CancellationToken cancellationToken) => SeekRankAsync(Position + 1, cancellationToken);

    internal override ValueTask<bool> PreviousAsync(CancellationToken cancellationToken) => SeekRankAsync(Position - 1, cancellationToken);

    internal override ValueTask<bool> NextKeyAsync(CancellationToken cancellationToken) =>
        _at + 1 < _window.Count && !IsSame(_at, _at + 1) ? NextAsync(cancellationToken) : SeekAsync(Key, SeekMode.After, cancellationToken);

    internal override ValueTask<bool> PreviousKeyAsync(CancellationToken cancellationToken) =>
        _at > 0 && !IsSame(_at, _at - 1) ? PreviousAsync(cancellationToken) : SeekAsync(Key, SeekMode.Before, cancellationToken);

    internal override ValueTask<long> RankAsync(FilterLiteral key, CancellationToken cancellationToken) => BoundAsync(key, upper: false, cancellationToken);

    internal override ValueTask<long> UpperRankAsync(FilterLiteral key, CancellationToken cancellationToken) => BoundAsync(key, upper: true, cancellationToken);

    internal override ValueTask<long> RankOfAsync(KeySource other, bool upper, CancellationToken cancellationToken) => BoundAsync(other.Key, upper, cancellationToken);

    internal override ValueTask<bool> SeekRankAsync(long rank, CancellationToken cancellationToken)
    {
        if (rank < 0 || rank >= _before[^1])
        {
            _at = -1;
            return new ValueTask<bool>(false);
        }

        if (rank >= _window.First && rank < _window.First + _window.Count)
        {
            _at = (int)(rank - _window.First);
            return new ValueTask<bool>(true);
        }

        return MoveAsync(rank, cancellationToken);
    }

    internal override async ValueTask<long> CountAtKeyAsync(CancellationToken cancellationToken)
    {
        FilterLiteral key = Key;
        long first = await BoundAsync(key, upper: false, cancellationToken).ConfigureAwait(false);
        return await BoundAsync(key, upper: true, cancellationToken).ConfigureAwait(false) - first;
    }

    internal override void Invalidate() => _at = -1;

    public override ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return ValueTask.CompletedTask;
        }

        _disposed = true;
        _at = -1;
        _away.Dispose();
        _space.Dispose();
        foreach ((Spool pages, _) in _pages)
        {
            pages.Dispose();
        }

        _window.Dispose();
        _owner.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The page a look left out of its queue goes back to it: a long text its pages were put together for, most of all.</summary>
    bool ISpillable.ToPages(in Step step) => TryPutBack(in step);

    private bool TryPutBack(in Step step)
    {
        if (_taken >= 0 && !_pages[_taken].Reader.TryPutBack(in step))
        {
            return false;
        }

        _taken = -1;
        return true;
    }

    private bool IsSame(int left, int right) => _isBytes ? _window.Text(left).SequenceEqual(_window.Text(right)) : _window.Key(left) == _window.Key(right);

    /// <summary>Puts the cursor on entry <paramref name="rank"/>, which the window does not hold.</summary>
    private async ValueTask<bool> MoveAsync(long rank, CancellationToken cancellationToken)
    {
        _at = -1;
        int page = _before.BinarySearch(rank);
        page = page >= 0 ? page : ~page - 1;
        await LookAsync(page, new Look((int)(rank - _before[page])), cancellationToken).ConfigureAwait(false);
        _at = (int)(rank - _window.First);
        return true;
    }

    /// <summary>The entries whose key is below <paramref name="key"/>, or at or below it when <paramref name="upper"/>.</summary>
    private async ValueTask<long> BoundAsync(FilterLiteral key, bool upper, CancellationToken cancellationToken)
    {
        // The pages whose first key is such an entry's: the last of them holds the bound.
        ulong fixedKey = _isBytes ? 0 : Encode(key);
        int low = 0;
        int high = _pages.Count;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            int order = FirstOrder(middle, fixedKey, key)
                ?? await LookAsync(middle, new Look(key, fixedKey, LookFor.FirstOrder), cancellationToken).ConfigureAwait(false);
            if (order < 0 || (upper && order == 0))
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low == 0
            ? 0
            : _before[low - 1] + await LookAsync(low - 1, new Look(key, fixedKey, upper ? LookFor.Past : LookFor.Bound), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The order of the first key of a page to a key, as the start of it kept in memory tells it; null when it does not.</summary>
    private int? FirstOrder(int page, ulong fixedKey, FilterLiteral key)
    {
        if (!_isBytes)
        {
            return _firsts[page].CompareTo(fixedKey);
        }

        int start = page == 0 ? 0 : _keptEnds[page - 1].End;
        (int end, int length) = _keptEnds[page];
        ReadOnlySpan<byte> first = CollectionsMarshal.AsSpan(_kept)[start..end];
        ReadOnlySpan<byte> bytes = key.BytesValue;
        return length > first.Length && bytes.StartsWith(first) ? (bytes.Length == first.Length ? 1 : null) : first.SequenceCompareTo(bytes);
    }

    /// <summary>What <paramref name="look"/> finds in page <paramref name="number"/>, taken from its queue for it, and put back.</summary>
    private async ValueTask<int> LookAsync(int number, Look look, CancellationToken cancellationToken)
    {
        _away.Dispose();
        try
        {
            while (true)
            {
                Task? landing;
                using (Step step = await _space.StepAsync(cancellationToken))
                {
                    if (TryLook(in step, number, in look, out landing, out int found))
                    {
                        return found;
                    }
                }

                if (landing is not null)
                {
                    await HeldLane.AwaitAsync(new ValueTask(landing.WaitAsync(cancellationToken))).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _away = Work.AtCaller();
        }
    }

    private bool TryLook(in Step step, int number, in Look look, out Task? landing, out int found)
    {
        landing = null;
        found = 0;
        if (_taken != number && !TryPutBack(in step))
        {
            return false;
        }

        _taken = number;
        ChunkReader reader = _pages[number].Reader;
        int entries = reader.TryRead(in step, out landing);
        if (entries <= 0)
        {
            return false;
        }

        Page page = new Page(reader.Chunk(in step), entries, _isBytes);
        if (look.For == LookFor.Entry)
        {
            _window.Take(in page, look.Entry, _before[number]);
        }
        else
        {
            found = look.In(in page);
        }

        // Refused the room to cut a long text in pages again, it does so at the next step, or as someone asks for the room.
        TryPutBack(in step);
        return true;
    }

    /// <summary>A key in the order of unsigned integers: an integer's sign bit flipped, a float's bits the way the total order reads them.</summary>
    private static ulong Encode(FilterLiteral key) => key.Kind switch
    {
        FilterLiteralKind.Signed => (ulong)key.SignedValue ^ SignBit,
        FilterLiteralKind.Unsigned => key.UnsignedValue,
        _ => KeyOrder.Ordered(BitConverter.DoubleToUInt64Bits(key.FloatValue)),
    };

    /// <summary><see cref="Encode(FilterLiteral)"/> for a value of a primitive column, its type resolved once a slice.</summary>
    private static ulong Encode<T>(T value)
        where T : INumberBase<T>
    {
        if (typeof(T) == typeof(Half) || typeof(T) == typeof(float) || typeof(T) == typeof(double))
        {
            return KeyOrder.Ordered(BitConverter.DoubleToUInt64Bits(double.CreateTruncating(value)));
        }

        return typeof(T) == typeof(sbyte) || typeof(T) == typeof(short) || typeof(T) == typeof(int) || typeof(T) == typeof(long)
            ? (ulong)long.CreateTruncating(value) ^ SignBit
            : ulong.CreateTruncating(value);
    }

    /// <summary>The key <see cref="Encode(FilterLiteral)"/> gives <paramref name="key"/> for.</summary>
    private static FilterLiteral Decode(ulong key, FilterLiteralKind kind) => kind switch
    {
        FilterLiteralKind.Signed => FilterLiteral.From((long)(key ^ SignBit)),
        FilterLiteralKind.Unsigned => FilterLiteral.From(key),
        _ => FilterLiteral.From(BitConverter.UInt64BitsToDouble(key ^ ((key >> 63) == 0 ? ulong.MaxValue : SignBit))),
    };

    /// <summary>An entry of a page of keys of eight bytes.</summary>
    private readonly record struct Fixed(ulong Key, long Row);

    /// <summary>What is looked for in a page.</summary>
    private enum LookFor
    {
        /// <summary>The entries around one, for the cursor to be on it.</summary>
        Entry,

        /// <summary>The first entry whose key is at or after a key.</summary>
        Bound,

        /// <summary>The first entry whose key is after a key.</summary>
        Past,

        /// <summary>The order of the page's first key to a key.</summary>
        FirstOrder,
    }

    /// <summary>A look into a page.</summary>
    private readonly struct Look
    {
        private readonly FilterLiteral _key;
        private readonly ulong _fixed;

        /// <summary>For the entries around <paramref name="entry"/>.</summary>
        internal Look(int entry) => Entry = entry;

        internal Look(FilterLiteral key, ulong fixedKey, LookFor what)
        {
            _key = key;
            _fixed = fixedKey;
            For = what;
        }

        internal LookFor For { get; }

        internal int Entry { get; }

        /// <summary>What it finds in <paramref name="page"/>.</summary>
        internal int In(in Page page)
        {
            if (For == LookFor.FirstOrder)
            {
                return OrderAt(in page, 0);
            }

            int low = 0;
            int high = page.Count;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                int order = OrderAt(in page, middle);
                (low, high) = order < 0 || (For == LookFor.Past && order == 0) ? (middle + 1, high) : (low, middle);
            }

            return low;
        }

        private int OrderAt(in Page page, int entry) =>
            page.IsBytes ? page.Text(entry).SequenceCompareTo(_key.BytesValue) : page.Entries[entry].Key.CompareTo(_fixed);
    }

    /// <summary>A page's entries, within a step.</summary>
    private readonly ref struct Page
    {
        private readonly ReadOnlySpan<byte> _bytes;

        internal Page(ReadOnlySpan<byte> bytes, int count, bool isBytes)
        {
            _bytes = bytes;
            Count = count;
            IsBytes = isBytes;
        }

        internal int Count { get; }

        internal bool IsBytes { get; }

        /// <summary>The entries of a page of keys of eight bytes.</summary>
        internal ReadOnlySpan<Fixed> Entries => MemoryMarshal.Cast<byte, Fixed>(_bytes);

        /// <summary>The rows of a page of texts, after them.</summary>
        internal ReadOnlySpan<long> Rows => MemoryMarshal.Cast<byte, long>(_bytes[^(Count * (sizeof(long) + sizeof(int)))..^(Count * sizeof(int))]);

        /// <summary>Where each text of a page ends, last.</summary>
        internal ReadOnlySpan<int> Ends => MemoryMarshal.Cast<byte, int>(_bytes[^(Count * sizeof(int))..]);

        internal ReadOnlySpan<byte> Text(int entry) => Texts(entry, entry + 1);

        /// <summary>The texts from <paramref name="from"/> to before <paramref name="to"/>, end to end.</summary>
        internal ReadOnlySpan<byte> Texts(int from, int to)
        {
            ReadOnlySpan<int> ends = Ends;
            return _bytes[(from == 0 ? 0 : ends[from - 1])..ends[to - 1]];
        }
    }

    /// <summary>The entries around the cursor's, copied out of their page.</summary>
    private sealed class Window : IDisposable
    {
        /// <summary>The entries copied at a time at most, and the bytes of their texts past which no other is.</summary>
        private const int Most = 4_096;

        /// <inheritdoc cref="Most"/>
        private const int MostBytes = 64 * 1_024;

        private Block<Fixed> _entries;
        private Block<byte> _texts;
        private Block<int> _ends;
        private bool _isBytes;

        /// <summary>The place of the first among all entries.</summary>
        internal long First { get; private set; }

        internal int Count { get; private set; }

        internal ulong Key(int entry) => _entries[entry].Key;

        internal long Row(int entry) => _entries[entry].Row;

        internal ReadOnlySpan<byte> Text(int entry)
        {
            int start = entry == 0 ? 0 : _ends[entry - 1];
            return _texts.AsSpan(start, _ends[entry] - start);
        }

        /// <summary>Copies the entries of <paramref name="page"/> around <paramref name="entry"/>, <paramref name="before"/> entries lying before the page.</summary>
        internal void Take(in Page page, int entry, long before)
        {
            Count = 0;
            int from = entry & -Most;
            int to = Math.Min(page.Count, from + Most);
            _isBytes = page.IsBytes;
            if (_isBytes)
            {
                TakeTexts(in page, entry, ref from, ref to);
            }
            else
            {
                Blocks.Ensure(ref _entries, to - from);
                page.Entries[from..to].CopyTo(_entries.AsSpan());
            }

            First = before + from;
            Count = to - from;
        }

        private void TakeTexts(in Page page, int entry, ref int from, ref int to)
        {
            // Those before the entry only while they are few bytes: a walk goes back by itself too.
            from = page.Texts(from, entry + 1).Length > MostBytes ? entry : from;
            int most = to;
            for (to = entry + 1; to < most && page.Texts(from, to + 1).Length <= MostBytes; to++)
            {
            }

            int count = to - from;
            Blocks.Ensure(ref _entries, count);
            Blocks.Ensure(ref _ends, count);
            ReadOnlySpan<byte> texts = page.Texts(from, to);
            Blocks.Ensure(ref _texts, Math.Max(1, texts.Length));
            texts.CopyTo(_texts.AsSpan());
            ReadOnlySpan<long> rows = page.Rows;
            int start = from == 0 ? 0 : page.Ends[from - 1];
            for (int e = 0; e < count; e++)
            {
                _entries[e] = new Fixed(0, rows[from + e]);
                _ends[e] = page.Ends[from + e] - start;
            }
        }

        public void Dispose()
        {
            Count = 0;
            Blocks.Return(_entries);
            Blocks.Return(_texts);
            Blocks.Return(_ends);
            _entries = default;
            _texts = default;
            _ends = default;
        }
    }

    /// <summary>The page being filled, which goes on from one step to the next.</summary>
    private sealed class Filling(ResultKeySource source) : IDisposable
    {
        private readonly ChunkPager _pager = new ChunkPager();

        // The rows of the page's texts and where each ends, written after them.
        private readonly List<long> _rows = [];
        private readonly List<int> _ends = [];
        private Spool? _pages;
        private int _entries;
        private ulong _first;
        private byte[] _firstText = [];
        private bool _isBegun;
        private bool _isWritten;

        /// <summary>Adds entries from <paramref name="from"/> on, to before <paramref name="count"/>: the first not added, for want of a page.</summary>
        internal int Add(in Step step, CanonicalArena arena, int keys, int places, int from, int count)
        {
            CanonicalNode key = arena.GetNode(keys);
            ReadOnlySpan<long> rows = MemoryMarshal.Cast<byte, long>(arena.GetNode(places).Values.Span);
            ReadOnlySpan<ulong> values = source._isBytes ? default : MemoryMarshal.Cast<byte, ulong>(key.Values.Span);
            int at = from;
            while (at < count)
            {
                ReadOnlySpan<byte> text = source._isBytes ? LiteralReader.ViewAt(key, at) : default;
                if (_entries > 0 && !Holds(text.Length) && !TryEnd(in step))
                {
                    break;
                }

                if (!TryBegin(in step))
                {
                    break;
                }

                if (source._isBytes)
                {
                    text.CopyTo(_pager.Buffer.Take(text.Length));
                    _ends.Add(_pager.Buffer.Length);
                    _rows.Add(rows[at]);
                    if (_entries == 0)
                    {
                        _firstText = text.ToArray();
                    }
                }
                else
                {
                    _pager.Buffer.Write(new Fixed(values[at], rows[at]));
                    _first = _entries == 0 ? values[at] : _first;
                }

                _entries++;
                at++;
            }

            return at;
        }

        /// <summary>The page is the source's, if there is one; false when a page is refused, and it goes on at the next step.</summary>
        internal bool TryEnd(in Step step)
        {
            if (!_isBegun)
            {
                return true;
            }

            if (!_isWritten)
            {
                if (source._isBytes)
                {
                    MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_rows)).CopyTo(_pager.Buffer.Take(_rows.Count * sizeof(long)));
                    MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(_ends)).CopyTo(_pager.Buffer.Take(_ends.Count * sizeof(int)));
                    _rows.Clear();
                    _ends.Clear();
                }

                _pager.End(in step, _pages!, _entries);
                _isWritten = true;
            }

            if (!_pager.TryFinish(in step, _pages!))
            {
                return false;
            }

            source.AddPage(_pages!, _entries, _first, _firstText);
            (_pages, _entries, _isBegun, _isWritten) = (null, 0, false, false);
            return true;
        }

        private bool TryBegin(in Step step)
        {
            _pages ??= source.Work.NewSpool();
            return _isBegun || (_isBegun = _pager.TryBegin(in step, _pages));
        }

        /// <summary>Whether the page holds another entry, its text of <paramref name="length"/> bytes.</summary>
        private bool Holds(int length)
        {
            long bytes = source._isBytes
                ? _pager.Buffer.Length + (long)length + ((_entries + 1L) * (sizeof(long) + sizeof(int)))
                : _pager.Buffer.Length + (2L * sizeof(long));
            return bytes <= source.Work.PageBytes - ChunkPager.Head;
        }

        public void Dispose()
        {
            _pager.Buffer.Release();
            _pages?.Dispose();
        }
    }

    /// <summary>The entries of a column, a slice at a time, as rows a sort gathers: a key, eight bytes in the order of integers or its own, and its row.</summary>
    private sealed class Slices : IDisposable
    {
        /// <summary>The rows of a slice at most, and the bytes of its texts past which no other is added.</summary>
        private const int Most = 1_024;

        /// <inheritdoc cref="Most"/>
        private const int MostBytes = 16 * 1_024;

        private readonly ulong[] _keys = new ulong[Most];
        private readonly long[] _rows = new long[Most];
        private readonly StructStore _store;
        private readonly bool _isBytes;
        private int _count;

        internal Slices(FilterLiteralKind kind, VortexSchema schema, VortexSession session)
        {
            _isBytes = kind == FilterLiteralKind.Bytes;
            _store = (StructStore)ColumnStores.Create(VortexTypes.ToDType(schema, new DTypeArena()), MemoryAccount.Kept, session.Options.Extensions);
        }

        internal CanonicalArena Arena { get; } = new CanonicalArena(8, MemoryAccount.Kept);

        /// <summary>
        /// The non-null values of node <paramref name="node"/> from row <paramref name="from"/> on, to before
        /// <paramref name="rows"/>, a slice of them, its row 0 being row <paramref name="start"/>: the first row not taken, and
        /// the slice's node, -1 when it holds none.
        /// </summary>
        internal int Take(CanonicalArena arena, int node, int from, int rows, long start, out int root)
        {
            _store.Truncate(0);
            Arena.ResetKeepingBlocks();
            _count = 0;
            int next = _isBytes ? TakeTexts(arena, node, from, rows, start) : TakeFixed(arena, node, from, Math.Min(rows, from + Most), start);
            if (!_isBytes)
            {
                ElementWriter.Append(_store.Children[0].Leaf, (ReadOnlySpan<ulong>)_keys.AsSpan(0, _count));
            }

            ElementWriter.Append(_store.Children[1].Leaf, (ReadOnlySpan<long>)_rows.AsSpan(0, _count));
            root = _count == 0 ? -1 : _store.Build(Arena, _count);
            return next;
        }

        public void Dispose()
        {
            _store.Release();
            Arena.Reset();
        }

        private int TakeTexts(CanonicalArena arena, int node, int from, int rows, long start)
        {
            VarBinStore texts = (VarBinStore)_store.Children[0].Leaf;
            CanonicalNode values = arena.GetNode(node);
            bool isViews = values.Kind == CanonicalKind.VarBinView;
            ValidityMask valid = ValidityMask.From(arena, values.Validity);
            int row = from;
            for (int bytes = 0; row < rows && _count < Most && bytes < MostBytes; row++)
            {
                FilterLiteral key = default;
                if (isViews ? !valid.IsValid(row) : !LiteralReader.TryRead(arena, node, row, out key))
                {
                    continue;
                }

                ReadOnlySpan<byte> text = isViews ? LiteralReader.ViewAt(values, row) : key.BytesValue;
                texts.AppendValidated(text);
                _rows[_count++] = start + row;
                bytes += text.Length;
            }

            return row;
        }

        private int TakeFixed(CanonicalArena arena, int node, int from, int to, long start)
        {
            CanonicalNode values = arena.GetNode(node);
            if (values.Kind != CanonicalKind.Primitive)
            {
                for (int row = from; row < to; row++)
                {
                    if (LiteralReader.TryRead(arena, node, row, out FilterLiteral key))
                    {
                        Take(Encode(key), start + row);
                    }
                }

                return to;
            }

            ValidityMask valid = ValidityMask.From(arena, values.Validity);
            ReadOnlySpan<byte> bytes = values.Values.Span;
            switch (values.PType)
            {
                case PType.I8:
                    Take<sbyte>(bytes, valid, from, to, start);
                    break;
                case PType.I16:
                    Take<short>(bytes, valid, from, to, start);
                    break;
                case PType.I32:
                    Take<int>(bytes, valid, from, to, start);
                    break;
                case PType.I64:
                    Take<long>(bytes, valid, from, to, start);
                    break;
                case PType.U8:
                    Take<byte>(bytes, valid, from, to, start);
                    break;
                case PType.U16:
                    Take<ushort>(bytes, valid, from, to, start);
                    break;
                case PType.U32:
                    Take<uint>(bytes, valid, from, to, start);
                    break;
                case PType.U64:
                    Take<ulong>(bytes, valid, from, to, start);
                    break;
                case PType.F16:
                    Take<Half>(bytes, valid, from, to, start);
                    break;
                case PType.F32:
                    Take<float>(bytes, valid, from, to, start);
                    break;
                default:
                    Take<double>(bytes, valid, from, to, start);
                    break;
            }

            return to;
        }

        private void Take<T>(ReadOnlySpan<byte> bytes, ValidityMask valid, int from, int to, long start)
            where T : unmanaged, INumberBase<T>
        {
            ReadOnlySpan<T> values = MemoryMarshal.Cast<byte, T>(bytes);
            for (int row = from; row < to; row++)
            {
                if (valid.IsValid(row))
                {
                    Take(Encode(values[row]), start + row);
                }
            }
        }

        private void Take(ulong key, long row)
        {
            _keys[_count] = key;
            _rows[_count++] = row;
        }
    }
}
