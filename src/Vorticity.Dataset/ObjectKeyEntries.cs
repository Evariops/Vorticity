using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Keys;
using Vorticity.RowEncoding;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>
/// The key tuples of a dataset's object as its entries in key order (<see cref="ISortedEntries"/>): its writer sorted its
/// rows by them, nulls last, so every row is an entry and its rank its row. A key is the row encoding of a row's tuple, as
/// a composite sorted run held it. A bound bisects the granules by the first keys its sparse index holds, reading a
/// granule's first tuples only where a key shorter than the sought one leaves the order open, then the tuples of one
/// granule, read by its rows alone.
/// </summary>
internal sealed class ObjectKeyEntries : ISortedEntries
{
    /// <summary>The rows a part holds when the object keeps no sparse index to say its granules.</summary>
    private const int DefaultGranuleRows = 8192;

    private readonly VortexFile _file;
    private readonly string[] _paths;
    private readonly SortKey _key;
    private readonly GranuleKeys? _index;

    // The reader of its index's keys, whose buffer the entries give back when disposed.
    private GranuleKeys.KeyReader _reader;
    private readonly int _granuleRows;
    private readonly long _rows;

    // The granules loaded, one or those a walk comes to next: their first row, their rows, their tuples end to end and where
    // each ends.
    private long _loadedStart = -1;
    private int _loadedRows;
    private byte[] _keys = [];
    private int[] _ends = [];

    // The walk under way: the way its last load went, 0 for one that was no step, and the granules loaded for it.
    private int _way;
    private long _walked;

    /// <summary>
    /// The entries of <paramref name="file"/>, whose rows are in the order of the tuple of <paramref name="paths"/>, as the
    /// object names them, nulls last; <paramref name="index"/> its sparse index, which the entries own and give back when
    /// disposed, or null to bisect its granules by reading them.
    /// </summary>
    internal ObjectKeyEntries(VortexFile file, string[] paths, GranuleKeys? index)
    {
        _file = file;
        _paths = paths;
        _key = SortKey.OfColumns(file.DType, paths, descending: false);
        _index = index is { Rows: var rows } && rows == file.RowCount ? index : null;
        if (_index is null)
        {
            index?.Dispose();
        }

        _granuleRows = _index?.GranuleRows ?? DefaultGranuleRows;
        _rows = file.RowCount;
        RowSortField[] fields = new RowSortField[paths.Length];
        Array.Fill(fields, KeyOrderedMerge.Field(descending: false));
        KeyFormat = new RowKeyEncoder(fields).Format;
    }

    public FilterLiteralKind KeyKind => FilterLiteralKind.Bytes;

    public string? KeyFormat { get; }

    public long EntryCount => _rows;

    public long RowOf(long entry) => entry;

    public int Compare(FilterLiteral left, FilterLiteral right) => Math.Sign(left.BytesValue.SequenceCompareTo(right.BytesValue));

    /// <summary>Its keys are read through its own scans: nothing to share.</summary>
    public void Share(ScanSegments held, Arrays.RetainedChunks retained)
    {
    }

    public ValueTask EnsureEntryAsync(long entry, CancellationToken cancellationToken) =>
        _loadedStart >= 0 && entry >= _loadedStart && entry < _loadedStart + _loadedRows
            ? ValueTask.CompletedTask
            : LoadAsync(entry / _granuleRows, cancellationToken);

    public FilterLiteral LoadedKey(long entry) => FilterLiteral.From(BytesAt(entry));

    public ReadOnlySpan<byte> BytesAt(long entry)
    {
        int at = (int)(entry - _loadedStart);
        return (uint)at < (uint)_loadedRows ? Loaded(at) : default;
    }

    public long PastKeyInZone(long entry, bool forward)
    {
        int at = (int)(entry - _loadedStart);
        ReadOnlySpan<byte> key = Loaded(at);
        if (forward)
        {
            int past = Bound(key, strict: true, at, _loadedRows);
            return past < _loadedRows ? _loadedStart + past : -1;
        }

        int first = Bound(key, strict: false, 0, at);
        return first > 0 ? _loadedStart + first - 1 : -1;
    }

    public ValueTask<long> LowerBoundAsync(FilterLiteral key, CancellationToken cancellationToken) =>
        BoundAsync(key.BytesValue.ToArray(), strict: false, cancellationToken);

    public ValueTask<long> UpperBoundAsync(FilterLiteral key, CancellationToken cancellationToken) =>
        BoundAsync(key.BytesValue.ToArray(), strict: true, cancellationToken);

    public ValueTask<long> BoundOfAsync(KeySource lender, bool strict, CancellationToken cancellationToken) =>
        BoundAsync(lender.KeyBytes.ToArray(), strict, cancellationToken);

    public ValueTask DisposeAsync()
    {
        _loadedStart = -1;
        _loadedRows = 0;
        _reader.Dispose();
        _index?.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// The first row whose tuple lies at or past <paramref name="key"/>, or strictly past it: the granules bisected for the
    /// first whose first tuple is, the bound lying in the one before, or at its start.
    /// </summary>
    private async ValueTask<long> BoundAsync(byte[] key, bool strict, CancellationToken cancellationToken)
    {
        if (_rows == 0)
        {
            return 0;
        }

        int granules = (int)((_rows + _granuleRows - 1) / _granuleRows);
        byte[]? coded = Coded(key);
        int low = 0;
        int high = granules;
        while (low < high)
        {
            int middle = low + ((high - low) >> 1);
            if (await FirstPastAsync(middle, key, coded, strict, cancellationToken).ConfigureAwait(false))
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        if (low == 0)
        {
            return 0;
        }

        await LoadAsync(low - 1, cancellationToken).ConfigureAwait(false);
        return _loadedStart + Bound(key, strict, 0, _loadedRows);
    }

    /// <summary>
    /// Whether granule <paramref name="granule"/>'s first tuple lies at or past <paramref name="key"/>, or strictly past it:
    /// by its key in the sparse index when that decides, a prefix of the tuple that is no prefix of the sought key
    /// <paramref name="coded"/> as the index codes it, and by its first row otherwise.
    /// </summary>
    private async ValueTask<bool> FirstPastAsync(int granule, byte[] key, byte[]? coded, bool strict, CancellationToken cancellationToken)
    {
        if (_index is { } index && coded is not null)
        {
            ReadOnlySpan<byte> first = _reader.Key(index, granule);
            if (!coded.AsSpan().StartsWith(first))
            {
                return first.SequenceCompareTo(coded) > 0;
            }
        }

        await LoadAsync(granule, cancellationToken).ConfigureAwait(false);
        int order = Loaded((int)((granule * (long)_granuleRows) - _loadedStart)).SequenceCompareTo(key);
        return strict ? order > 0 : order >= 0;
    }

    /// <summary>
    /// <paramref name="key"/> as the sparse index codes its keys, to compare with them: itself for keys row-encoded, its
    /// leading components unpadded for an index that codes its texts so; null with no index, or one whose components the
    /// key cannot be coded by.
    /// </summary>
    private byte[]? Coded(byte[] key)
    {
        if (_index is not { } index)
        {
            return null;
        }

        ReadOnlySpan<int> widths = _key.Widths[..Math.Min(index.Components, _key.Count)];
        return index.Coding == KeyCoding.Rows ? key : UnpaddedKeys.Codes(widths) ? UnpaddedKeys.Narrow(key, widths) : null;
    }

    /// <summary>The first loaded row from <paramref name="from"/> to <paramref name="to"/> whose tuple lies at or past <paramref name="key"/>, or past it.</summary>
    private int Bound(ReadOnlySpan<byte> key, bool strict, int from, int to)
    {
        while (from < to)
        {
            int middle = from + ((to - from) >> 1);
            int order = Loaded(middle).SequenceCompareTo(key);
            if (strict ? order <= 0 : order < 0)
            {
                from = middle + 1;
            }
            else
            {
                to = middle;
            }
        }

        return from;
    }

    private ReadOnlySpan<byte> Loaded(int at) => _keys.AsSpan(at == 0 ? 0 : _ends[at - 1], _ends[at] - (at == 0 ? 0 : _ends[at - 1]));

    /// <summary>
    /// Reads granule <paramref name="granule"/>'s tuples, by its rows alone, unless it is loaded; and, where a read is a round
    /// trip, with it those a walk that goes on from the granules loaded comes to next: as many as it has loaded, so that it
    /// waits for a number of reads that grows with the logarithm of its length, and one that stops has read no more than
    /// twice what it walked.
    /// </summary>
    private async ValueTask LoadAsync(long granule, CancellationToken cancellationToken)
    {
        long start = granule * _granuleRows;
        long end = Math.Min(start + _granuleRows, _rows);
        if (_loadedStart >= 0 && start >= _loadedStart && start < _loadedStart + _loadedRows)
        {
            return;
        }

        int way = _loadedStart < 0 ? 0 : start == _loadedStart + _loadedRows ? 1 : end == _loadedStart ? -1 : 0;
        if (way == 0 || (_way != 0 && way != _way))
        {
            _walked = 0;
        }

        _way = way;
        if (way != 0 && !_file.Source.CostsNoRoundTrip)
        {
            // The loaded tuples say what one weighs.
            long most = KeySource.AheadBytes / Math.Max((long)_ends[_loadedRows - 1] * _granuleRows / _loadedRows, 1);
            long others = Math.Max(Math.Min(_walked, most) - 1, 0) * _granuleRows;
            start = way > 0 ? start : Math.Max(start - others, 0);
            end = way > 0 ? Math.Min(end + others, _rows) : end;
        }

        int rows = (int)(end - start);
        _walked += (rows + _granuleRows - 1) / _granuleRows;
        if (_ends.Length < rows)
        {
            _ends = new int[Math.Max(rows, _granuleRows)];
        }

        _loadedStart = -1;
        int at = 0;
        int count = 0;
        ScanBuilder scan = _file.ScanBuilder().Project(_paths).Rows(new RowRange(start, end));
        await foreach (RecordBatch batch in scan.ExecuteAsync().WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            using RowKeys keys = _key.Encode(batch);
            for (int row = 0; row < batch.RowCount; row++)
            {
                ReadOnlySpan<byte> tuple = keys.Row(row);
                if (at + tuple.Length > _keys.Length)
                {
                    Array.Resize(ref _keys, Math.Max(2 * _keys.Length, at + tuple.Length + 4096));
                }

                tuple.CopyTo(_keys.AsSpan(at));
                at += tuple.Length;
                _ends[count++] = at;
            }
        }

        _loadedStart = start;
        _loadedRows = count;
    }
}
