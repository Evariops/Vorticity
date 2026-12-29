using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Types;

namespace Vorticity.Keys;

/// <summary>
/// The entries of a result's column its query's memory does not hold (<see cref="MemoryKeySource"/>): in key order in the
/// scratch, a page after the other, and in memory where each page starts, with what its first key starts with. A step reads
/// a page once past the end of the one it is in, a key is found by a bisection of the pages' first keys, then of one page.
/// </summary>
/// <remarks>
/// A page holds as many entries as its bytes take, one at least: their count, then for keys of eight bytes each key and
/// its row; for texts where each starts, the rows, and their bytes. The page the cursor is on and the one last looked into
/// for a key are apart: a rank moves nothing.
/// </remarks>
internal sealed class ScratchKeySource : KeySource
{
    /// <summary>The bytes of a page's first key kept in memory at most: a longer one that starts alike is read again.</summary>
    private const int KeptBytes = 32;

    private readonly QueryMemory _memory;
    private readonly SpillScope _scope;
    private readonly SpillFile _file;
    private readonly bool _bytes;

    // Where each page starts in the file, then where the last ends; the entries before each, then all of them.
    private readonly List<long> _starts = [0];
    private readonly List<long> _before = [0];

    // The first key of each page: its eight bytes, or where its start ends among the starts of all, and its whole length.
    private readonly List<ulong> _firsts = [];
    private readonly List<byte> _kept = [];
    private readonly List<(int End, int Length)> _keptEnds = [];
    private long _held;

    // The page the cursor is on, and the one last looked into for a key: held once the entries are written.
    private Page _here = null!;
    private Page _probe = null!;
    private int _at = -1;

    private ScratchKeySource(FilterLiteralKind kind, QueryMemory memory, SpillScope scope)
    {
        KeyKind = kind;
        _bytes = kind == FilterLiteralKind.Bytes;
        _memory = memory;
        _scope = scope;
        _file = scope.NewFile();
    }

    internal override FilterLiteralKind KeyKind { get; }

    internal override long? EntryCount => _before[^1];

    internal override int Runs => 1;

    internal override bool IsValid => _at >= 0;

    internal override FilterLiteral Key => _bytes ? FilterLiteral.From(KeyBytes) : MemoryKeySource.Decode(_here.Fixed(_at), KeyKind);

    internal override ReadOnlySpan<byte> KeyBytes => _bytes ? _here.Text(_at) : default;

    internal override long Row => _here.Row(_at, _bytes);

    private int Pages => _firsts.Count;

    private long Position => _before[_here.Number] + _at;

    /// <summary>The columns an entry is sorted by: its key, as eight bytes in the order of integers or as its own, and its row.</summary>
    internal static VortexSchema SchemaOf(FilterLiteralKind kind) => VortexSchema.Create([
        new VortexField("key", kind == FilterLiteralKind.Bytes ? VortexType.Binary : VortexType.UInt64), new VortexField("row", VortexType.Int64)]);

    /// <summary>The entries of <paramref name="sorted"/>, batches of <see cref="SchemaOf"/> in key order, ties by row, written: the source disposes <paramref name="memory"/>.</summary>
    internal static async ValueTask<ScratchKeySource> WriteAsync(
        IAsyncEnumerator<RecordBatch> sorted, FilterLiteralKind kind, VortexSession session, QueryMemory memory, CancellationToken cancellationToken)
    {
        SpillScope scope = new SpillScope(session.Options, memory);
        SpillBuffer page = SpillBuffer.Writing(memory);
        try
        {
            ScratchKeySource source = new ScratchKeySource(kind, memory, scope);
            List<int> ends = [];
            List<long> rows = [];
            FieldExpr key = new ColumnFieldExpr("key");
            FieldExpr row = new ColumnFieldExpr("row");
            while (await sorted.MoveNextAsync().ConfigureAwait(false))
            {
                RecordBatch batch = sorted.Current;
                int keys = Unwrapped(batch, key);
                int places = Unwrapped(batch, row);
                int next = 0;
                while ((next = source.Gather(batch.Arena, keys, places, next, batch.RowCount, page, ends, rows)) < batch.RowCount)
                {
                    await source.WritePageAsync(page, ends, rows, cancellationToken).ConfigureAwait(false);
                }
            }

            if (rows.Count > 0)
            {
                await source.WritePageAsync(page, ends, rows, cancellationToken).ConfigureAwait(false);
            }

            scope.Ran(source._file.Length);
            source._here = new Page(SpillBuffer.Reading(memory, lanes: 1));
            source._probe = new Page(SpillBuffer.Reading(memory, lanes: 1));
            return source;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
        finally
        {
            page.Release();
        }

        static int Unwrapped(RecordBatch batch, FieldExpr column) =>
            EncodedForms.Canonical(batch.Arena, ComparisonKernels.Unwrap(batch.Arena, FilterEvaluator.Resolve(batch.Arena, batch.RootIndex, column, batch.RowCount)));
    }

    /// <summary>The entries of a batch from <paramref name="from"/> on written to the page until it is full: the first not written.</summary>
    private int Gather(CanonicalArena arena, int keys, int places, int from, int count, SpillBuffer page, List<int> ends, List<long> rows)
    {
        CanonicalNode key = arena.GetNode(keys);
        ReadOnlySpan<long> row = MemoryMarshal.Cast<byte, long>(arena.GetNode(places).Values.Span);
        ReadOnlySpan<ulong> values = _bytes ? default : MemoryMarshal.Cast<byte, ulong>(key.Values.Span);
        int at = from;
        for (; at < count && (rows.Count == 0 || page.Length + ((long)rows.Count * (_bytes ? sizeof(int) + sizeof(long) : sizeof(long))) < page.Page); at++)
        {
            if (_bytes)
            {
                ReadOnlySpan<byte> text = LiteralReader.ViewAt(key, at);
                text.CopyTo(page.Take(text.Length));
                ends.Add(page.Length);
            }
            else
            {
                page.Write(values[at]);
            }

            rows.Add(row[at]);
        }

        return at;
    }

    /// <summary>The entries gathered written as a page: its keys, then their rows and where each text ends.</summary>
    private async ValueTask WritePageAsync(SpillBuffer page, List<int> ends, List<long> rows, CancellationToken cancellationToken)
    {
        long held = sizeof(long) * 3;
        if (_bytes)
        {
            ReadOnlySpan<byte> first = page.Written.Span[..ends[0]];
            _kept.AddRange(first[..Math.Min(first.Length, KeptBytes)]);
            _keptEnds.Add((_kept.Count, first.Length));
            _firsts.Add(0);
            held += Math.Min(first.Length, KeptBytes) + sizeof(long);
        }
        else
        {
            _firsts.Add(MemoryMarshal.Read<ulong>(page.Written.Span));
        }

        MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(rows)).CopyTo(page.Take(rows.Count * sizeof(long)));
        if (_bytes)
        {
            MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(ends)).CopyTo(page.Take(ends.Count * sizeof(int)));
        }

        // The lists double as they grow.
        _memory.HoldOn(2 * held);
        _held += 2 * held;
        _ = await _file.AppendAsync(page.Written, cancellationToken).ConfigureAwait(false);
        _starts.Add(_starts[^1] + page.Length);
        _before.Add(_before[^1] + rows.Count);
        page.Clear();
        ends.Clear();
        rows.Clear();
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

    internal override ValueTask<bool> NextAsync(CancellationToken cancellationToken)
    {
        if (_at + 1 < _here.Count)
        {
            _at++;
            return new ValueTask<bool>(true);
        }

        return SeekRankAsync(Position + 1, cancellationToken);
    }

    internal override ValueTask<bool> PreviousAsync(CancellationToken cancellationToken)
    {
        if (_at > 0)
        {
            _at--;
            return new ValueTask<bool>(true);
        }

        return SeekRankAsync(Position - 1, cancellationToken);
    }

    internal override ValueTask<bool> NextKeyAsync(CancellationToken cancellationToken) =>
        _at + 1 < _here.Count && !_here.Same(_at, _at + 1, _bytes) ? NextAsync(cancellationToken) : SeekAsync(Key, SeekMode.After, cancellationToken);

    internal override ValueTask<bool> PreviousKeyAsync(CancellationToken cancellationToken) =>
        _at > 0 && !_here.Same(_at, _at - 1, _bytes) ? PreviousAsync(cancellationToken) : SeekAsync(Key, SeekMode.Before, cancellationToken);

    internal override ValueTask<long> RankAsync(FilterLiteral key, CancellationToken cancellationToken) => BoundAsync(key, upper: false, cancellationToken);

    internal override ValueTask<long> UpperRankAsync(FilterLiteral key, CancellationToken cancellationToken) => BoundAsync(key, upper: true, cancellationToken);

    internal override ValueTask<long> RankOfAsync(KeySource other, bool upper, CancellationToken cancellationToken) => BoundAsync(other.Key, upper, cancellationToken);

    internal override async ValueTask<bool> SeekRankAsync(long rank, CancellationToken cancellationToken)
    {
        _at = -1;
        if (rank < 0 || rank >= _before[^1])
        {
            return false;
        }

        int page = _before.BinarySearch(rank);
        page = page >= 0 ? page : ~page - 1;
        if (_here.Number != page && _probe.Number == page)
        {
            (_here, _probe) = (_probe, _here);
        }

        await ReadAsync(_here, page, cancellationToken).ConfigureAwait(false);
        _at = (int)(rank - _before[page]);
        return true;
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
        _at = -1;
        _here.Bytes.Release();
        _probe.Bytes.Release();
        _memory.LetGo(_held);
        _held = 0;
        _file.Dispose();
        _scope.Dispose();
        _memory.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>The entries whose key is below <paramref name="key"/>, or at or below it when <paramref name="upper"/>.</summary>
    private async ValueTask<long> BoundAsync(FilterLiteral key, bool upper, CancellationToken cancellationToken)
    {
        // The pages whose first key is such an entry's: the last of them holds the bound.
        ulong fixedKey = _bytes ? 0 : MemoryKeySource.Encode(key);
        int low = 0;
        int high = Pages;
        while (low < high)
        {
            int middle = (low + high) >>> 1;
            if (FirstOrder(middle, fixedKey, key) is not { } order)
            {
                Page read = await PageAsync(middle, cancellationToken).ConfigureAwait(false);
                order = read.Text(0).SequenceCompareTo(key.BytesValue);
            }

            if (order < 0 || (upper && order == 0))
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        if (low == 0)
        {
            return 0;
        }

        Page page = await PageAsync(low - 1, cancellationToken).ConfigureAwait(false);
        return _before[low - 1] + (_bytes ? page.Bound(key.BytesValue, upper) : page.Bound(fixedKey, upper));
    }

    /// <summary>The order of the first key of a page to a key, as the start of it kept in memory tells it; null when it does not.</summary>
    private int? FirstOrder(int page, ulong fixedKey, FilterLiteral key)
    {
        if (!_bytes)
        {
            return _firsts[page].CompareTo(fixedKey);
        }

        int start = page == 0 ? 0 : _keptEnds[page - 1].End;
        (int end, int length) = _keptEnds[page];
        ReadOnlySpan<byte> first = CollectionsMarshal.AsSpan(_kept)[start..end];
        ReadOnlySpan<byte> bytes = key.BytesValue;
        return length > first.Length && bytes.StartsWith(first) ? (bytes.Length == first.Length ? 1 : null) : first.SequenceCompareTo(bytes);
    }

    /// <summary>Page <paramref name="number"/>: the cursor's when it is the one, or read where the cursor is not.</summary>
    private async ValueTask<Page> PageAsync(int number, CancellationToken cancellationToken)
    {
        if (_here.Number == number)
        {
            return _here;
        }

        await ReadAsync(_probe, number, cancellationToken).ConfigureAwait(false);
        return _probe;
    }

    private async ValueTask ReadAsync(Page page, int number, CancellationToken cancellationToken)
    {
        if (page.Number == number)
        {
            return;
        }

        // No page until it is read whole: a read cancelled half way leaves another's bytes over this one's.
        page.Number = -1;
        int length = (int)(_starts[number + 1] - _starts[number]);
        await _file.ReadAsync(_starts[number], page.Bytes.Ensure(length), cancellationToken).ConfigureAwait(false);
        page.Length = length;
        page.Count = (int)(_before[number + 1] - _before[number]);
        page.Number = number;
    }

    /// <summary>A page read back.</summary>
    private sealed class Page(SpillBuffer bytes)
    {
        internal SpillBuffer Bytes { get; } = bytes;

        /// <summary>Which page it is; -1 for none.</summary>
        internal int Number { get; set; } = -1;

        internal int Length { get; set; }

        internal int Count { get; set; }

        private ReadOnlySpan<ulong> Keys => MemoryMarshal.Cast<byte, ulong>(Bytes.Span(Count * sizeof(ulong)));

        private ReadOnlySpan<int> Ends => MemoryMarshal.Cast<byte, int>(Bytes.Span(Length)[^(Count * sizeof(int))..]);

        internal ulong Fixed(int entry) => Keys[entry];

        internal ReadOnlySpan<byte> Text(int entry)
        {
            ReadOnlySpan<int> ends = Ends;
            int start = entry == 0 ? 0 : ends[entry - 1];
            return Bytes.Span(ends[entry])[start..];
        }

        internal long Row(int entry, bool texts)
        {
            int rows = Length - (Count * (texts ? sizeof(long) + sizeof(int) : sizeof(long)));
            return MemoryMarshal.Read<long>(Bytes.Span(Length)[(rows + (entry * sizeof(long)))..]);
        }

        internal bool Same(int left, int right, bool texts) => texts ? Text(left).SequenceEqual(Text(right)) : Fixed(left) == Fixed(right);

        /// <summary>The first entry whose key is at or after <paramref name="key"/>, or after it when <paramref name="upper"/>.</summary>
        internal int Bound(ulong key, bool upper)
        {
            ReadOnlySpan<ulong> keys = Keys;
            int low = 0;
            int high = keys.Length;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                (low, high) = keys[middle] < key || (upper && keys[middle] == key) ? (middle + 1, high) : (low, middle);
            }

            return low;
        }

        internal int Bound(ReadOnlySpan<byte> key, bool upper)
        {
            int low = 0;
            int high = Count;
            while (low < high)
            {
                int middle = (low + high) >>> 1;
                int order = Text(middle).SequenceCompareTo(key);
                (low, high) = order < 0 || (upper && order == 0) ? (middle + 1, high) : (low, middle);
            }

            return low;
        }
    }
}
