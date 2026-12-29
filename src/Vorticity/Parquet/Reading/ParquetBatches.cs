using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.File;
using Vorticity.IO;
using Vorticity.Parquet.Codecs;
using Vorticity.Parquet.Metadata;
using Vorticity.Parquet.Schema;
using Vorticity.Scanning;
using Vorticity.Serialization.Schemas;
using Vorticity.Types;
using Vorticity.Execution;

namespace Vorticity.Parquet.Reading;

/// <summary>
/// A Parquet file's rows as batches of the columns a scan reads, a row group after the other: every
/// column chunk of the row group read in one request, or, from a source that does not read in place,
/// a large group in windows of batches, each read while the window before it is decoded; then cut a
/// batch at a time, each borrowed until the next is asked for. From a source that does not read in
/// place, the next row group is chosen and read while one is decoded.
/// </summary>
/// <remarks>
/// A batch holds <see cref="BatchRows"/> rows, or fewer at the end of a row group, which a batch never
/// crosses: on a file this package wrote, that is one page of every column. The batches go through
/// one context, whose arena holds what a batch copies and whose caps bound what it decodes. A field
/// of lists, maps or structs is read by every column under it, and assembled from their levels. A
/// scan whose filter reads some of its fields alone decodes those first, and the others for the
/// batches the filter keeps a row of (<see cref="FilterFirst"/>).
/// </remarks>
internal sealed class ParquetBatches : IAsyncEnumerator<RecordBatch>, IFilteredBatches
{
    /// <summary>The rows of a batch: the block the writer cuts its pages on.</summary>
    internal const int BatchRows = 8_192;

    private readonly ParquetFile _file;
    private readonly RowRange? _rows;

    /// <summary>Per row group, whether the scan reads it: the plan's, which statistics may have pruned.</summary>
    private readonly bool[] _read;

    /// <summary>The column each reader reads.</summary>
    private readonly int[] _leaves;
    private readonly DType _struct;
    private readonly ScanCounters _metrics;
    private readonly CancellationToken _cancellationToken;

    /// <summary>
    /// Cancels the reads made ahead, of the next group and of the next window, when the scan is
    /// disposed: an early end waits for no transfer it no longer needs. The scan's token cancels it too.
    /// </summary>
    private readonly CancellationTokenSource _abandon;
    private readonly int _batchRows;
    private readonly ScanContext _context;

    // Whom the scan's blocks are counted for: its question's account, or its own, which it closes as it is disposed.
    private readonly MemoryAccount _account;
    private readonly WorkAccount? _ownAccount;

    /// <summary>Every column the scan reads: a flat field's own, and those under a nested field.</summary>
    private readonly ColumnChunkReader[] _readers;

    /// <summary>The fields a batch holds, each the readers of its columns.</summary>
    private readonly FieldReader[] _fields;
    private readonly int[] _nodes;

    /// <summary>Every field of a batch, in its order.</summary>
    private readonly int[] _every;

    /// <summary>The filter, judged on its own fields before the others decode; null when the scan has none, or reads no field past them.</summary>
    private readonly FilterFirst? _first;

    /// <summary>Whether the batches of the row group being read are judged by <see cref="_first"/>.</summary>
    private bool _judges;

    /// <summary>
    /// The rows before the first batch the scan reaches of the group being read, which the columns have yet to step over, when
    /// the page index rules that batch out.
    /// </summary>
    private int _before;

    /// <summary>The rows the fields past the filter's have yet to step over, those of the batches it kept no row of.</summary>
    private int _owed;

    /// <summary>The slot <see cref="_first"/> keeps the truths of the current batch in, or -1 when it did not judge it.</summary>
    private int _truths = -1;

    /// <summary>
    /// Per field, the context its readers decode into when a batch's fields decode side by side on
    /// the scan's lanes, each into an arena of its own: made for the first batch that does.
    /// </summary>
    private ScanContext[]? _fieldContexts;

    /// <summary>Whether a batch's fields may decode side by side: those of a scan of several, on several lanes.</summary>
    private readonly bool _mayDecodeAcross;

    /// <summary>The scan's degree, the threads a batch's fields decode on, the reading one included.</summary>
    private readonly int _degree;

    /// <summary>The lanes the columns decompress their next pages on, shared by every column of the scan; none on one lane.</summary>
    private readonly PageLanes? _lanes;

    /// <summary>
    /// The loops that decompress the columns' pages and decode the batches' fields beside the reading thread, ended as the scan
    /// is disposed; none on one lane.
    /// </summary>
    private LaneCrew? _crew;
    private CrewPiece? _fan;
    private FieldDecoding? _decoding;

    /// <summary>The decode of the fields past the filter's, side by side; <see cref="_decoding"/> every field's.</summary>
    private FieldDecoding? _others;

    /// <summary>The fields from which a batch's fields decode side by side whatever the batches before took.</summary>
    private const int AcrossFields = 8;

    /// <summary>
    /// The most threads a batch's fields decode on side by side, whatever the degree: a batch waits
    /// for its slowest field, and past six the wake-ups of each batch cost more than the threads
    /// share. A file of two million rows, 22 fields and six lists scanned in 31 ms on 32 lanes
    /// side by side on all of them, 27 on eight and 23.7 on six; on eight lanes, in 27.5 against 24.8.
    /// </summary>
    private const int FanLanes = 6;

    /// <summary>
    /// The ticks the batches before must take to decode, on average, for a batch of fewer fields to
    /// decode side by side, 50 microseconds: below, waking the threads costs more than the decode
    /// they would share.
    /// </summary>
    private static readonly long AcrossTicks = Stopwatch.Frequency / 20_000;

    /// <summary>
    /// The ticks the batches before took to decode, side by side or not, each weighing an eighth: the
    /// batch that begins a page takes many times the others'.
    /// </summary>
    private long _decoded;

    /// <summary>Whether the last batch's fields decoded side by side, into the fields' contexts.</summary>
    private bool _across;

    /// <summary>The pipeline a row group's batches decode in ahead of the read, made for the first group that does.</summary>
    private FieldPipeline? _pipeline;

    /// <summary>The row group's batch the pipeline hands out next, or -1 while the group's batches decode as they are asked for.</summary>
    private int _piped = -1;

    /// <summary>The batches the pipeline decodes, those the page index leaves.</summary>
    private readonly List<BatchStep> _steps = [];

    /// <summary>The filter's columns the page index may bound, or null when the scan prunes nothing.</summary>
    private readonly FilterColumns? _pruning;

    /// <summary>Whether the filter asks equalities Bloom filters may answer, and the scan reads indexes.</summary>
    private readonly bool _bloom;
    private readonly SegmentRequestSet _indexes = new();

    /// <summary>The pruning of row groups by the dictionaries of the filter's columns, or null when no part of it reads one alone.</summary>
    private readonly DictionaryPruning? _dictionaries;

    /// <summary>The batches of the row group being read that the page index and the rows taken leave, or null when they rule none out.</summary>
    private BlockMask? _live;

    /// <summary>The places of the rows the scan takes, ascending, or null for every row its filter keeps.</summary>
    private readonly ReadOnlyMemory<long>? _take;
    private readonly SegmentRequestSet _offsets = new();

    /// <summary>Per reader, what decrypts its column's pages, made the first time a chunk of it is encrypted.</summary>
    private readonly Encryption.PageDecryption?[] _decryptions;
    private readonly List<(int Start, VortexBuffer Bytes)> _runs = [];
    private readonly List<(long From, long To)> _ranges = [];

    /// <summary>The row group being read, and the one chosen and read while it is decoded.</summary>
    private GroupRead _group;
    private GroupRead _spare;

    /// <summary>
    /// The choice and read of the row group after the one being read, in flight while it is decoded:
    /// false when none is left. Only from a source that does not read in place, and for a scan that
    /// takes no number of rows, which a group past it would read for nothing.
    /// </summary>
    private Task<bool>? _planned;
    private readonly bool _readsAhead;

    /// <summary>The last row group chosen, to be read or being read.</summary>
    private int _chosen = -1;

    /// <summary>Per window past the first, the request that reads it, released with the group.</summary>
    private readonly List<SegmentRequestSet> _windowReads = [];

    /// <summary>The next window whose pages the readers are given, and its read in flight.</summary>
    private int _window;
    private Task? _ahead;

    /// <summary>The first window past the first not given back yet: those before it every reader was past.</summary>
    private int _released;

    /// <summary>Per reader, where its chunk of the row group being read starts in the file.</summary>
    private readonly long[] _chunkStarts;

    private RecordBatch? _current;
    private int _rowGroup = -1;
    private long _groupStart;
    private long _groupRows;
    private long _groupRead;
    private bool _anticipated;

    /// <summary>
    /// The batches of <paramref name="columns"/>, or every field, in the row groups
    /// <paramref name="groups"/> marks; a variant as its group of the columns the file holds when
    /// <paramref name="storage"/>, as a check of the columns' own values reads it.
    /// </summary>
    internal ParquetBatches(ParquetFile file, ScanSpec spec, int[]? columns, bool[] groups, ScanCounters metrics, CancellationToken cancellationToken, bool storage = false)
    {
        _file = file;
        _rows = spec.Rows;
        _take = spec.Take;
        _read = groups;
        _metrics = metrics;
        _cancellationToken = cancellationToken;
        _abandon = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _batchRows = RowsOf(spec);

        // The question's account when the scan serves one; else one of the scan's own, closed as it is disposed.
        if (spec.Account is { } given)
        {
            _account = given;
        }
        else
        {
            _ownAccount = new WorkAccount(QueryMemoryBudget.Of(file.Session), "Parquet scan", refuses: false);
            _account = _ownAccount;
        }

        _indexes.Account = _account;
        _offsets.Account = _account;
        ParquetSchema schema = file.Compiled;
        int[] fields = columns ?? Every(schema.Fields.Length);
        VortexField[] read = new VortexField[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            ParquetField field = schema.Fields[fields[i]];
            read[i] = new VortexField(field.Name, storage ? field.StorageType : field.Type);
        }

        DTypeArena types = new();
        _struct = VortexTypes.ToDType(VortexSchema.Create(read), types);
        DType validity = types.Bool(Nullability.NonNullable);
        long cap = file.Options.MaxDecompressedBytes;
        MemoryAccount pool = _account;
        _context = new ScanContext([], new VortexReadOptions { MaxDecompressedBytes = cap }) { Account = _account };
        List<ColumnChunkReader> readers = [];
        _fields = new FieldReader[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            ParquetField field = schema.Fields[fields[i]];
            if (field.Column >= 0)
            {
                // A scan that keeps encodings reads a flat column's dictionary pages as dictionary nodes.
                _fields[i] = new FieldReader(new ColumnChunkReader(schema.Columns[field.Column], _struct.GetField(i), validity, pool, cap) { KeepEncodings = spec.KeepEncodings });
            }
            else
            {
                _fields[i] = new FieldReader(new NestedFieldReader(field, _struct.GetField(i), schema, types, validity, pool, cap, storage));
            }

            readers.AddRange(_fields[i].Columns);
        }

        _readers = readers.ToArray();

        // A scan given lanes decompresses each column's next pages on them while the pages before are
        // read: as many at once as its degree, shared by the columns.
        int degree = spec.Options.DegreeOfParallelism > 0 ? spec.Options.DegreeOfParallelism : file.Session.Options.MaxDegreeOfParallelism;
        _crew = degree > 1 ? new LaneCrew(file.Session.Lanes, degree - 1) : null;
        PageLanes? lanes = _crew is { } crew ? new PageLanes(degree, crew) : null;
        _lanes = lanes;
        _degree = degree;
        _mayDecodeAcross = degree > 1 && fields.Length > 1;
        foreach (ColumnChunkReader reader in _readers)
        {
            reader.VerifyChecksums = file.Options.VerifyChecksums;
            reader.Counters = file.Counters;
            reader.Lanes = lanes;
        }

        _leaves = new int[_readers.Length];
        for (int i = 0; i < _readers.Length; i++)
        {
            _leaves[i] = _readers[i].Column.Ordinal;
        }

        _decryptions = new Encryption.PageDecryption?[_readers.Length];
        _chunkStarts = new long[_readers.Length];
        _group = new GroupRead(schema.Columns.Length, _readers.Length);
        _spare = new GroupRead(schema.Columns.Length, _readers.Length);
        _group.Chunks.Account = _account;
        _spare.Chunks.Account = _account;
        _readsAhead = !file.Reader.ReadsInPlace && spec.Take is null;
        _nodes = new int[fields.Length];
        _every = Every(fields.Length);
        _first = FilterFirst.For(spec.Filter, _struct, types);
        _pruning = FilterColumns.For(file, spec);
        _bloom = _pruning is not null && spec.Options.UseIndexes && BloomPruning.Asks(spec.Filter!);

        // A group chosen while another is decoded decodes its dictionaries apart from the batch's arena.
        _dictionaries = DictionaryPruning.For(_pruning, _account, _readsAhead ? null : _context);
    }

    public RecordBatch Current => _current ?? throw new InvalidOperationException("The stream has no current batch.");

    /// <inheritdoc/>
    public Span<byte> Truths => _truths < 0 ? default : _first!.Truths(_truths, _current!.RowCount);

    public async ValueTask<bool> MoveNextAsync()
    {
        // The batch handed out last is dead: what it read goes back before the next is cut.
        _current?.Dispose();
        ResetContexts();

        // The batch just dead frees its slot of the pipeline for the batch a pipeline's depth on.
        if (_piped > 0)
        {
            _pipeline!.Release(_piped - 1);
        }

        while (true)
        {
            // The windows every reader is past go back as soon as the batch that held their last pages
            // is dead: a group holds a few windows of its reads, not all of them.
            if (_released < _window)
            {
                ReleasePassed();
            }

            while (_groupRead == _groupRows)
            {
                if (_piped >= 0)
                {
                    await _pipeline!.FinishAsync().ConfigureAwait(false);
                    _piped = -1;
                }

                if (!await NextRowGroupAsync().ConfigureAwait(false))
                {
                    return false;
                }

                Pipe();
            }

            if (_piped >= 0 && _judges)
            {
                // The next batch the filter keeps a row of, judged and decoded ahead; the group ends when it keeps no more.
                int kept = await _pipeline!.WaitAsync(_piped, _cancellationToken).ConfigureAwait(false);
                if (!_pipeline.TryBatch(_piped, out BatchStep step))
                {
                    Passed(_groupRows);
                    continue;
                }

                Passed(step.Start);
                _piped++;
                Reference(kept);
                _truths = kept;
                Deliver(step.Rows);
                return true;
            }

            int rows = (int)Math.Min(_batchRows, _groupRows - _groupRead);
            if (_live is not null && !_live.IsLive((int)(_groupRead / _batchRows)))
            {
                // The batches the page index rules out, as many as follow one another: every column steps
                // over their rows at once, so that a page they cover whole, which a sparse read did not
                // read, is stepped over whole.
                long from = _groupRead;
                int pruned = 0;
                while (_groupRead < _groupRows && !_live.IsLive((int)(_groupRead / _batchRows)))
                {
                    _groupRead += Math.Min(_batchRows, _groupRows - _groupRead);
                    pruned++;
                }

                // A skip that ends inside a page reads it: the windows up to the batch it ends at come first.
                int given = _window;
                if (_window < _group.Windows.Count && _groupRead < _groupRows)
                {
                    await WindowsAsync((int)(_groupRead / _batchRows)).ConfigureAwait(false);
                }

                // Fields that decode ahead step over the batches pruned before each of theirs themselves. None steps to the
                // group's end, where nothing is left to read: the end of the scan's rows may lie inside a page no batch needs.
                if (_piped < 0 && _groupRead < _groupRows)
                {
                    SkipRows(checked((int)(_groupRead - from) + _before));
                    _before = 0;
                }

                if (given != _window)
                {
                    StepOver();
                }

                _metrics.AddBlocksPruned(pruned);
                continue;
            }

            if (_window < _group.Windows.Count)
            {
                int given = _window;
                await WindowsAsync((int)(_groupRead / _batchRows)).ConfigureAwait(false);
                if (given != _window)
                {
                    // The fields past the filter's catch up with it once a window, so that the windows behind go back.
                    StepOver();
                }
            }

            _truths = -1;
            if (_piped >= 0)
            {
                // Decoded ahead, a field at a time: the batch's arena references their nodes where they lie.
                long asked = Stopwatch.GetTimestamp();
                Reference(await _pipeline!.WaitAsync(_piped++, _cancellationToken).ConfigureAwait(false));
                Took(asked);
                Deliver(rows);
                return true;
            }

            // The filter's fields first, and the filter judged on them, unless the fields may decode side by side and the
            // filter keeps most batches: the others would then wait for it for nothing, and it is judged past them all.
            bool ahead = _judges && !(_mayDecodeAcross && _first!.MostlyKeeps);
            if (ahead)
            {
                int[] filter = _first!.Fields;
                await PagesReadyAsync(filter, rows, running: false).ConfigureAwait(false);
                foreach (int field in filter)
                {
                    _nodes[field] = _fields[field].Read(_context, rows);
                }

                if (!_first.Judge(_context.Canonical, _nodes, rows, 0))
                {
                    _owed = checked(_owed + rows);
                    RuledOut(rows);
                    continue;
                }
            }

            long began = Stopwatch.GetTimestamp();
            int[] fields = ahead ? _first!.Others : _every;
            if (_first is not null)
            {
                // The others' next pages decompress ahead while the filter keeps most batches, or no filter is judged.
                ReadOthersAhead();
            }

            if (_mayDecodeAcross && fields.Length > 1 && (fields.Length >= AcrossFields || _decoded >= AcrossTicks))
            {
                ScanContext[] fieldContexts = _fieldContexts ??= FieldContexts();
                // The fields side by side, each into its own arena, whose nodes the batch's then
                // references: their bytes stay where they were decoded, until the batch is dead.
                CrewPiece fan = _fan ??= CrewPiece.Rent(_crew, Math.Min(_degree, FanLanes));
                FieldDecoding decoding = fields.Length == _every.Length ? _decoding ??= new FieldDecoding(this, fields) : _others ??= new FieldDecoding(this, fields);
                await PagesReadyAsync(fields, rows, running: true).ConfigureAwait(false);
                decoding.Order(fan.Items(fields.Length));
                await fan.RunAsync(decoding, fields.Length, null, rows).ConfigureAwait(false);
                foreach (int field in fields)
                {
                    _nodes[field] = _context.Canonical.ReferenceFrom(fieldContexts[field].Canonical, _nodes[field]);
                }

                _across = true;
            }
            else
            {
                await PagesReadyAsync(fields, rows, running: false).ConfigureAwait(false);
                foreach (int field in fields)
                {
                    _nodes[field] = Read(_context, field, rows);
                }
            }

            _owed = 0;
            Took(began);
            if (_judges)
            {
                if (!ahead && !_first!.Judge(_context.Canonical, _nodes, rows, 0))
                {
                    RuledOut(rows);
                    continue;
                }

                _truths = 0;
            }

            Deliver(rows);
            return true;
        }
    }

    /// <summary>Resets the contexts the batch decoded last filled, dead.</summary>
    private void ResetContexts()
    {
        _context.ResetBatch();
        if (_across)
        {
            foreach (ScanContext context in _fieldContexts!)
            {
                context.ResetBatch();
            }

            _across = false;
        }
    }

    /// <summary>The nodes of the batch decoded ahead into <paramref name="slot"/>, referenced where they lie.</summary>
    private void Reference(int slot)
    {
        _file.Counters.AddPiped();
        for (int i = 0; i < _nodes.Length; i++)
        {
            int node = _pipeline!.Node(i, slot, out ScanContext context);
            _nodes[i] = _context.Canonical.ReferenceFrom(context.Canonical, node);
        }
    }

    /// <summary>Counts a batch's decode, begun at <paramref name="began"/>, among those before it.</summary>
    private void Took(long began) => _decoded += (Stopwatch.GetTimestamp() - began - _decoded) / 8;

    /// <summary>The batch whose fields' nodes are decoded, its <paramref name="rows"/> rows the group's next, as the current one.</summary>
    private void Deliver(int rows)
    {
        // A batch is a block: what a pruned one is not.
        _metrics.AddBlocksDecoded(1);
        int root = _context.Canonical.AddStruct(_struct, rows, Validity.NonNullable, _nodes);
        _current = RecordBatch.Over(_context.Canonical, root, _groupStart + _groupRead, _current);
        _groupRead += rows;
    }

    /// <summary>The group's next batch, of <paramref name="rows"/> rows, holds none the filter keeps: read past, its filter's fields decoded.</summary>
    private void RuledOut(int rows)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        ResetContexts();
        _metrics.AddBlocksDecoded(1);
        _file.Counters.AddRuledOut();
        _groupRead += rows;
    }

    /// <summary>
    /// Counts the group's batches from the next one to the one that starts at row <paramref name="to"/>, which the pipeline
    /// passed: those the page index rules out, and those the filter kept no row of.
    /// </summary>
    private void Passed(long to)
    {
        int pruned = 0;
        int judged = 0;
        for (; _groupRead < to; _groupRead += Math.Min(_batchRows, _groupRows - _groupRead))
        {
            if (_live is null || _live.IsLive((int)(_groupRead / _batchRows)))
            {
                judged++;
                _file.Counters.AddRuledOut();
            }
            else
            {
                pruned++;
            }
        }

        if (pruned > 0)
        {
            _metrics.AddBlocksPruned(pruned);
        }

        if (judged > 0)
        {
            _metrics.AddBlocksDecoded(judged);
        }
    }

    /// <summary>
    /// Field <paramref name="field"/>'s next <paramref name="rows"/> rows, decoded into <paramref name="context"/>, past those
    /// it owes when the filter was judged before it.
    /// </summary>
    private int Read(ScanContext context, int field, int rows)
    {
        if (_owed > 0 && !_first!.Reads(field))
        {
            _fields[field].Skip(context, _owed);
        }

        return _fields[field].Read(context, rows);
    }

    /// <summary>Has the fields past the filter's step over the rows they owe.</summary>
    private void StepOver()
    {
        if (_owed > 0)
        {
            foreach (int field in _first!.Others)
            {
                _fields[field].Skip(_context, _owed);
            }

            _owed = 0;
        }
    }

    /// <summary>
    /// Has the fields past the filter's decompress their next pages ahead of their read, unless the filter is judged before
    /// them and mostly keeps no row: they step over most of their pages then, and read each as they come to it.
    /// </summary>
    private void ReadOthersAhead()
    {
        bool ahead = !_judges || _first!.MostlyKeeps;
        foreach (int field in _first!.Others)
        {
            _fields[field].ReadAhead(ahead);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _abandon.CancelAsync().ConfigureAwait(false);
        _current?.Dispose();

        // The lanes still decoding batches ahead are awaited before their readers go, and so are the lanes still
        // decompressing a page of theirs, which reads the group's bytes.
        if (_piped >= 0)
        {
            await _pipeline!.FinishAsync().ConfigureAwait(false);
            _piped = -1;
        }

        _pipeline?.Dispose();
        _first?.Dispose();
        foreach (ColumnChunkReader reader in _readers)
        {
            await reader.QuiesceAsync().ConfigureAwait(false);
            reader.Dispose();
        }

        // The crew's loops, which have nothing left to decode, stop, each awaited.
        if (_crew is { } crew)
        {
            _crew = null;
            await crew.EndAsync().ConfigureAwait(false);
        }

        await DropWindowsAsync().ConfigureAwait(false);
        foreach (SegmentRequestSet set in _windowReads)
        {
            set.Dispose();
        }

        // The group chosen ahead, and its read, waited for: their bytes go back with their requests.
        if (_planned is { } planned)
        {
            _planned = null;

            // A read nobody waits for has no one to report to: its failure is counted.
            await ((Task)planned).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            VortexTelemetry.Ended(planned, "parquet.read_ahead");
        }

        await _group.SettleAsync().ConfigureAwait(false);
        await _spare.SettleAsync().ConfigureAwait(false);
        _group.Dispose();
        _spare.Dispose();

        foreach (Encryption.PageDecryption? decryption in _decryptions)
        {
            decryption?.Dispose();
        }

        _indexes.Release();
        _indexes.Dispose();
        _offsets.Release();
        _offsets.Dispose();
        _dictionaries?.Dispose();
        _context.Dispose();
        if (_fieldContexts is { } contexts)
        {
            foreach (ScanContext context in contexts)
            {
                DetachedContexts.Shared.Return(context);
            }
        }

        if (_fan is { } fan)
        {
            _fan = null;
            CrewPiece.Return(fan);
        }

        _abandon.Dispose();

        // Last: what the scan's blocks still hold goes back to its budget; a batch the caller keeps is the caller's.
        _ownAccount?.Dispose();
    }

    /// <summary>
    /// Starts the row group's batches decoding ahead of the read, a field at a time, when its fields
    /// would decode side by side and its rows are read in place: the batches the page index leaves,
    /// each field stepping over those it rules out before each of its own.
    /// </summary>
    private void Pipe()
    {
        if (!_mayDecodeAcross || _group.Windowed || _groupRead == _groupRows
            || !(_nodes.Length >= AcrossFields || _decoded >= AcrossTicks))
        {
            return;
        }

        // The batches as the read will ask for them, each after the rows pruned before it.
        _steps.Clear();
        int skip = _before;
        for (long at = _groupRead; at < _groupRows;)
        {
            int rows = (int)Math.Min(_batchRows, _groupRows - at);
            if (_live is null || _live.IsLive((int)(at / _batchRows)))
            {
                _steps.Add(new BatchStep(skip, rows, at));
                skip = 0;
            }
            else
            {
                skip = checked(skip + rows);
            }

            at += rows;
        }

        if (_steps.Count == 0)
        {
            return;
        }

        _pipeline ??= new FieldPipeline(_fields, _context.Options, PipelineLanes(_degree), _lanes, _crew!, _account);
        _pipeline.Start(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_steps), _judges ? _first : null, _owed);
        _owed = 0;
        _before = 0;
        _piped = 0;
    }

    /// <summary>
    /// The lanes a row group's fields decode on ahead of the read: the scan's degree, one for two of the
    /// machine's threads at most. The read waits on the chains of its slowest fields, not on the sum of
    /// their work, and where a core runs two threads a chain that shares its core runs slower:
    /// ClickBench's first file scanned in 31 ms on 32 lanes against 27 on 16. The pages, most of the
    /// work, still decompress on every lane of the degree.
    /// </summary>
    private static int PipelineLanes(int degree) => Math.Min(degree, Math.Max(1, Environment.ProcessorCount / 2));

    /// <summary>A context a field, with the batch's read options, taken from the pool of detached contexts.</summary>
    private ScanContext[] FieldContexts()
    {
        ScanContext[] contexts = new ScanContext[_nodes.Length];
        for (int i = 0; i < contexts.Length; i++)
        {
            contexts[i] = DetachedContexts.Shared.RentDetached(_context.Options, _account);
        }

        return contexts;
    }

    /// <summary>
    /// Joins the pages decompressing ahead that the reads of <paramref name="fields"/> for a batch of <paramref name="rows"/> rows take first: a read
    /// cannot await a lane, and would decompress such a page again. When <paramref name="running"/>, the fields decoding
    /// side by side, those a lane runs alone, each other one left to the thread that decodes its field; else every one
    /// not yet decompressed, here, as the read on this thread would.
    /// </summary>
    private ValueTask PagesReadyAsync(int[] fields, int rows, bool running)
    {
        if (_lanes is not null)
        {
            foreach (int field in fields)
            {
                if (PageToJoin(field, rows, running) is not null)
                {
                    return JoinPagesAsync(fields, rows, running);
                }
            }
        }

        return default;
    }

    private async ValueTask JoinPagesAsync(int[] fields, int rows, bool running)
    {
        foreach (int field in fields)
        {
            while (PageToJoin(field, rows, running) is { } page)
            {
                if (page.Running)
                {
                    _file.Counters.AddAwaited();
                }

                await page.JoinAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The page decompressing ahead, not yet decompressed, that field <paramref name="field"/>'s read of
    /// <paramref name="rows"/> rows takes first; when <paramref name="running"/>, only one a lane runs. Null for none.
    /// </summary>
    private LaneWork? PageToJoin(int field, int rows, bool running)
    {
        LaneWork? page = _fields[field].Unready(_owed > 0 && !_first!.Reads(field) ? _owed + rows : rows);
        return page is null || (running && !page.Running) ? null : page;
    }

    /// <summary>
    /// A batch's fields decoded by the scan crew's loops beside the reading thread, a field an item, each
    /// into its own context, on whichever of the scan's lanes claims it.
    /// </summary>
    /// <remarks>
    /// The items go longest first, by what each field's took the batch before: the reading thread
    /// claims the first while the others wake, and the field that holds every batch is not the one
    /// that waits for a thread.
    /// </remarks>
    private sealed class FieldDecoding(ParquetBatches batches, int[] fields) : IPieceWork
    {
        /// <summary>Per field, the ticks its item took the last time it ran.</summary>
        private readonly long[] _took = new long[fields.Length];

        private readonly Execution.LongestFirst _order = new(fields.Length);

        /// <summary>Lays the fields out in <paramref name="order"/>, longest first.</summary>
        internal void Order(Span<int> order) => _order.Order(_took, order);

        public void Run(CrewPiece fan, int item)
        {
            int at = fan.Item(item);
            int field = fields[at];
            long began = Stopwatch.GetTimestamp();
            batches._nodes[field] = batches.Read(batches._fieldContexts![field], field, fan.Value);
            _took[at] = Stopwatch.GetTimestamp() - began;
        }
    }

    /// <summary>
    /// Starts the next row group the scan's rows reach: the one chosen and read while the last was
    /// decoded, or chosen and read now; then, from a source that does not read in place, the choice
    /// and read of the one after it.
    /// </summary>
    private async ValueTask<bool> NextRowGroupAsync()
    {
        // A lane still decompressing a page reads the group's bytes, which go back below: awaited first.
        foreach (ColumnChunkReader reader in _readers)
        {
            await reader.QuiesceAsync().ConfigureAwait(false);
            reader.Release();
        }

        await DropWindowsAsync().ConfigureAwait(false);
        _group.Release();
        bool chosen;
        if (_planned is { } planned)
        {
            _planned = null;
            chosen = await planned.ConfigureAwait(false);
            (_group, _spare) = (_spare, _group);
        }
        else
        {
            chosen = await ChooseAsync(_group, _cancellationToken).ConfigureAwait(false);
        }

        if (!chosen)
        {
            return false;
        }

        GroupRead read = _group;
        ParquetFooter footer = _file.Footer;
        _rowGroup = read.RowGroup;
        _live = read.Live;
        Task reading = read.Reading!;
        read.Reading = null;
        await reading.ConfigureAwait(false);
        _judges = Judges();
        _owed = 0;
        if (_first is not null)
        {
            ReadOthersAhead();
        }

        int next = 0;
        for (int i = 0; i < _readers.Length; i++)
        {
            ColumnChunkMetadata chunk = footer.Chunk(_rowGroup, _leaves[i]);
            _chunkStarts[i] = _file.ChunkRange(chunk).Start;
            _readers[i].Encrypted(chunk.IsEncrypted ? Decryption(i, chunk) : null);
            if (read.Maps[i] is not { } map)
            {
                _readers[i].Start(read.Chunks.GetBuffer(read.RunSlots[next++].Slot), chunk.Codec, read.Group.RowCount);
                _dictionaries?.Hand(_leaves[i], _readers[i]);
                continue;
            }

            _runs.Clear();
            for (; next < read.RunSlots.Count && read.RunSlots[next].Reader == i; next++)
            {
                _runs.Add((read.RunSlots[next].Start, read.Chunks.GetBuffer(read.RunSlots[next].Slot)));
            }

            _readers[i].Start(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_runs), _file.ChunkRange(chunk).Length, map, chunk.Codec, read.Group.RowCount);
            _dictionaries?.Hand(_leaves[i], _readers[i]);
        }

        if (read.Windowed)
        {
            _window = 1;
            _released = 1;
            _ahead = read.Windows.Count > 1 ? ReadAheadAsync(read.Windows[1], WindowRead(1)) : null;
        }

        // The next group chosen and read now, on a thread of the pool, while this one is decoded: a
        // read the source completes before it returns, from the system's cache, then delays no batch.
        // Its dictionaries handed over above, the pruning holds none of this one's.
        if (_readsAhead)
        {
            GroupRead spare = _spare;
            CancellationToken abandon = _abandon.Token;
            _planned = Execution.Waits.StartAsync(() => new ValueTask<bool>(ChooseAsync(spare, abandon)));
        }

        _groupStart = read.Group.FirstRow;
        _groupRows = read.End;
        _groupRead = read.First;
        _before = 0;
        if (_live is not null && !_live.IsLive((int)(read.First / _batchRows)))
        {
            // The first batch may start inside a page only batches the page index rules out touch, which was not read: the
            // rows before it are stepped over with theirs.
            _before = (int)read.First;
        }
        else if (read.First > 0)
        {
            SkipRows((int)read.First);
        }

        return true;
    }

    /// <summary>
    /// Chooses the next row group the scan's rows reach that its statistics, page index, Bloom
    /// filters and dictionaries leave rows of, into <paramref name="read"/>, and starts the read of
    /// its chunks, or of the first of its windows: false when none is left.
    /// </summary>
    private async Task<bool> ChooseAsync(GroupRead read, CancellationToken cancellationToken)
    {
        ParquetFooter footer = _file.Footer;
        RowGroupEntry group;
        BlockMask? live;
        while (true)
        {
            do
            {
                if (++_chosen >= footer.RowGroups.Length)
                {
                    return false;
                }

                group = footer.RowGroups[_chosen];
            }
            while (!_read[_chosen] || group.RowCount == 0 || (_rows is { } range && (group.FirstRow >= range.End || group.FirstRow + group.RowCount <= range.Start)));

            if (!_anticipated)
            {
                // A file the session maps is mapped now, so that the chunks are read in place.
                (_file.Reader as IReadAnticipation)?.AnticipateData();
                _anticipated = true;
            }

            // The page index of the filter's columns rules batches out; a group it leaves none of
            // is not read. The offset indexes it reads place those columns' pages for the read.
            Array.Clear(read.Locations);
            live = _pruning is null ? null
                : await PagePruning.LiveAsync(_pruning, _chosen, group.RowCount, _batchRows, _indexes, _metrics, cancellationToken, read.Locations).ConfigureAwait(false);
            live = Taken(live, group);
            if (live is { LiveCount: 0 })
            {
                _metrics.AddBlocksPruned(live.BlockCount);
                continue;
            }

            // Then the Bloom filters of the columns the filter's equalities ask about, and the
            // dictionaries of the columns it reads, each of which rules a group out whole.
            if (_bloom && await BloomPruning.RulesOutAsync(_pruning!, _chosen, _indexes, _metrics, cancellationToken).ConfigureAwait(false))
            {
                _metrics.AddBlocksPruned((int)((group.RowCount + _batchRows - 1) / _batchRows));
                continue;
            }

            if (_dictionaries is not null && await _dictionaries.RulesOutAsync(_chosen, _metrics, cancellationToken).ConfigureAwait(false))
            {
                _metrics.AddBlocksPruned((int)((group.RowCount + _batchRows - 1) / _batchRows));
                continue;
            }

            break;
        }

        // A range of rows that starts or ends inside the group: the batches before it stepped over,
        // and none read past it. Its first and last batches hold rows outside it, which the scan trims.
        (long first, long end) = ChunkReads.Window(_rows, group.FirstRow, group.RowCount, _batchRows);
        read.RowGroup = _chosen;
        read.Group = group;
        read.Live = live;
        read.First = first;
        read.End = end;
        bool sparse = ChunkReads.Sparse(_file, first, end, group.RowCount, live);
        read.Windowed = false;
        read.Windows.Clear();
        if (sparse || ChunkReads.MayWindow(_file, _chosen, _leaves))
        {
            await ChunkReads.OffsetsAsync(_file, _chosen, _leaves, read.Locations, _offsets, _metrics, cancellationToken).ConfigureAwait(false);
            read.Windowed = ChunkReads.Windows(_file, _chosen, _leaves, read.Locations, live, first, end, _batchRows, group.RowCount, read.Windows, read.Maps);
        }

        long bytes = 0;
        read.RunSlots.Clear();
        for (int i = 0; i < _readers.Length; i++)
        {
            ColumnChunkMetadata chunk = footer.Chunk(_chosen, _leaves[i]);
            if (chunk.Hidden)
            {
                throw new ParquetUnsupportedException("column key", ParquetComponentKind.Encryption,
                    $"The column '{footer.ColumnPaths[_leaves[i]]}' is encrypted with {Encryption.FileDecryptor.Describe(chunk.KeyMetadata.Of(footer.Bytes))}, whose key is not given.");
            }

            if (read.Windowed)
            {
                // Its ranges are the windows'.
                continue;
            }

            _ranges.Clear();
            read.Maps[i] = ChunkReads.Plan(_file, chunk, read.Locations[_leaves[i]], sparse, live, first, end, _batchRows, group.RowCount, _ranges);
            long start = _file.ChunkRange(chunk).Start;
            foreach ((long from, long to) in _ranges)
            {
                int slot = read.Chunks.Add(new SegmentSpec((ulong)from, (uint)(to - from), 0, 0, 0));
                read.RunSlots.Add((i, (int)(from - start), slot));
                bytes += to - from;
            }
        }

        if (read.Windowed)
        {
            // The first window with the group; the next read once the group starts, while the first is decoded.
            foreach ((int reader, long from, long to) in read.Windows[0].Runs)
            {
                int slot = read.Chunks.Add(new SegmentSpec((ulong)from, (uint)(to - from), 0, 0, 0));
                read.RunSlots.Add((reader, (int)(from - _file.ChunkRange(footer.Chunk(_chosen, _leaves[reader])).Start), slot));
                bytes += to - from;
            }
        }

        ScanCounters.Note(_metrics, read.RunSlots.Count, bytes);
        read.Reading = _file.Reader.ReadManyAsync(read.Chunks, cancellationToken).AsTask();
        return true;
    }

    /// <summary>The batches of <paramref name="live"/>, of every batch when null, that hold a row the scan takes.</summary>
    private BlockMask? Taken(BlockMask? live, in RowGroupEntry group)
    {
        if (_take is not { } take)
        {
            return live;
        }

        BlockMask taken = live ?? new BlockMask(group.RowCount, _batchRows);
        for (int batch = taken.NextLive(0); batch < taken.BlockCount; batch = taken.NextLive(batch + 1))
        {
            RowRange rows = taken.BlockRange(batch);
            if (!RowGroupPlan.Takes(take.Span, group.FirstRow + rows.Start, group.FirstRow + rows.End))
            {
                taken.Kill(batch);
            }
        }

        return taken;
    }

    /// <summary>
    /// Gives the readers the pages of every window up to the one that serves batch
    /// <paramref name="batch"/>, each read ahead while the one before it was decoded, and starts the
    /// read of the window after the last given.
    /// </summary>
    private async ValueTask WindowsAsync(int batch)
    {
        List<ReadWindow> windows = _group.Windows;
        while (_window < windows.Count && windows[_window].FirstBatch <= batch)
        {
            ReadWindow window = windows[_window];
            SegmentRequestSet read = _windowReads[_window - 1];
            Task ahead = _ahead!;
            _ahead = null;
            await ahead.ConfigureAwait(false);
            int run = 0;
            for (int i = 0; i < _readers.Length; i++)
            {
                _runs.Clear();
                long start = _chunkStarts[i];
                for (; run < window.Runs.Count && window.Runs[run].Reader == i; run++)
                {
                    _runs.Add(((int)(window.Runs[run].From - start), read.GetBuffer(window.Slots[run])));
                }

                if (_runs.Count > 0)
                {
                    _readers[i].Extend(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_runs));
                }
            }

            _window++;
            if (_window < windows.Count)
            {
                _ahead = ReadAheadAsync(windows[_window], WindowRead(_window));
            }
        }
    }

    /// <summary>The read of <paramref name="window"/> into <paramref name="read"/>, started now and counted as the scan's.</summary>
    private Task ReadAheadAsync(ReadWindow window, SegmentRequestSet read)
    {
        long bytes = 0;
        window.Slots.Clear();
        foreach ((int _, long from, long to) in window.Runs)
        {
            window.Slots.Add(read.Add(new SegmentSpec((ulong)from, (uint)(to - from), 0, 0, 0)));
            bytes += to - from;
        }

        // On a thread of the pool: a read the source completes before it returns, from the system's
        // cache, then runs beside the decoding of the window before it.
        ScanCounters.Note(_metrics, window.Runs.Count, bytes);
        CancellationToken abandon = _abandon.Token;
        ISegmentReader source = _file.Reader;
        return Execution.Waits.StartAsync(() => source.ReadManyAsync(read, abandon));
    }

    /// <summary>The request that reads window <paramref name="window"/>, past the first, made the first time a group has so many.</summary>
    private SegmentRequestSet WindowRead(int window)
    {
        while (_windowReads.Count < window)
        {
            _windowReads.Add(new SegmentRequestSet { Account = _account });
        }

        return _windowReads[window - 1];
    }

    /// <summary>
    /// Waits for a window read ahead the scan no longer needs, its failure dropped, and gives back what
    /// the group's windows read.
    /// </summary>
    private async ValueTask DropWindowsAsync()
    {
        if (_ahead is { } ahead)
        {
            _ahead = null;

            // A read nobody waits for has no one to report to: its failure is counted.
            await ahead.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            VortexTelemetry.Ended(ahead, "parquet.read_ahead");
        }

        foreach (SegmentRequestSet read in _windowReads)
        {
            read.Release();
        }

        _window = 0;
        _released = 0;
    }

    /// <summary>
    /// Gives back, in order, the windows past the first whose every range each reader is past, its
    /// next byte and every page it holds beyond the range's end.
    /// </summary>
    private void ReleasePassed()
    {
        List<ReadWindow> windows = _group.Windows;
        while (_released < _window)
        {
            foreach ((int reader, long _, long to) in windows[_released].Runs)
            {
                if (_readers[reader].Earliest < to - _chunkStarts[reader])
                {
                    return;
                }
            }

            _windowReads[_released - 1].Release();
            _released++;
        }
    }

    /// <summary>
    /// A row group chosen and read: where it is, the batches its page index leaves, its chunks'
    /// pages placed, its windows, and the request that reads its chunks, or the first of its windows.
    /// </summary>
    private sealed class GroupRead(int leaves, int readers) : IDisposable
    {
        internal int RowGroup { get; set; }

        internal RowGroupEntry Group { get; set; }

        /// <summary>The rows of the group the scan reads, from the first batch they reach to the end of the last.</summary>
        internal long First { get; set; }

        internal long End { get; set; }

        /// <summary>The batches the page index leaves, or null when it rules none out.</summary>
        internal BlockMask? Live { get; set; }

        /// <summary>Per leaf of the file, the offset index of its chunk, where one was read.</summary>
        internal PageLocation[]?[] Locations { get; } = new PageLocation[]?[leaves];

        /// <summary>Per reader, the pages of its chunk placed for a read of some of them; null for a chunk read whole.</summary>
        internal PageLocation[]?[] Maps { get; } = new PageLocation[]?[readers];

        /// <summary>Whether the group is read in windows, and the windows: the first read with the group.</summary>
        internal bool Windowed { get; set; }

        internal List<ReadWindow> Windows { get; } = [];

        /// <summary>The request that reads the group's chunks, or its first window.</summary>
        internal SegmentRequestSet Chunks { get; } = new();

        /// <summary>The ranges of the chunks the request reads: whose they are, where each starts in its chunk, and its slot.</summary>
        internal List<(int Reader, int Start, int Slot)> RunSlots { get; } = [];

        /// <summary>The request's read, in flight until the group starts.</summary>
        internal Task? Reading { get; set; }

        /// <summary>Waits for a read the scan no longer needs, its failure dropped.</summary>
        internal async ValueTask SettleAsync()
        {
            if (Reading is { } reading)
            {
                Reading = null;

                // A read nobody waits for has no one to report to: its failure is counted.
                await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                VortexTelemetry.Ended(reading, "parquet.read_ahead");
            }
        }

        /// <summary>Gives back what the group read, for the next group it is chosen for.</summary>
        internal void Release() => Chunks.Release();

        public void Dispose() => Chunks.Dispose();
    }

    /// <summary>
    /// What decrypts the pages of reader <paramref name="reader"/>'s chunk <paramref name="chunk"/> of
    /// the row group being read: the reader's own, made again only where the chunk's key is another.
    /// </summary>
    private Encryption.PageDecryption Decryption(int reader, in ColumnChunkMetadata chunk)
    {
        ParquetFooter footer = _file.Footer;
        Encryption.FileDecryptor decryptor = footer.Decryptor!;
        int leaf = _leaves[reader];
        Sealing.SecretBytes key = decryptor.ColumnKey(footer.ColumnPaths[leaf], chunk.KeyMetadata.Of(footer.Bytes), chunk.Crypto == ChunkCrypto.FooterKey)
            ?? throw new ParquetUnsupportedException("column key", ParquetComponentKind.Encryption,
                $"The column '{footer.ColumnPaths[leaf]}' is encrypted with {Encryption.FileDecryptor.Describe(chunk.KeyMetadata.Of(footer.Bytes))}, whose key is not given.");
        Encryption.PageDecryption? decryption = _decryptions[reader];
        if (decryption is null || !decryption.Under(key))
        {
            decryption?.Dispose();
            decryption = new Encryption.PageDecryption(key, decryptor);
            _decryptions[reader] = decryption;
        }

        bool dictionary = chunk.DictionaryPageOffset > 0 && chunk.DictionaryPageOffset < chunk.DataPageOffset;
        decryption.Start(footer.Ordinal(_rowGroup), leaf, dictionary);
        return decryption;
    }

    /// <summary>
    /// Steps every column over its next <paramref name="rows"/> rows, a page they cover whole by its header alone; those past
    /// the filter's, where it is judged before them, when a batch it keeps a row of has them read on.
    /// </summary>
    private void SkipRows(int rows)
    {
        foreach (int field in _judges ? _first!.Fields : _every)
        {
            _fields[field].Skip(_context, rows);
        }

        if (_judges)
        {
            _owed = checked(_owed + rows);
        }
    }

    /// <summary>
    /// Whether the filter is judged before the other fields decode in the row group being read. Its fields decode one after
    /// the other then: on several lanes, several of them only when they are the lesser half of the group's bytes, which side by
    /// side with the others would decode in less time than on their own.
    /// </summary>
    private bool Judges()
    {
        if (_first is not { } first || _degree <= 1 || first.Fields.Length == 1)
        {
            return _first is not null;
        }

        long filter = 0;
        long others = 0;
        for (int field = 0; field < _fields.Length; field++)
        {
            foreach (ColumnChunkReader column in _fields[field].Columns)
            {
                long bytes = _file.Footer.Chunk(_rowGroup, column.Column.Ordinal).TotalUncompressedSize;
                if (first.Reads(field))
                {
                    filter += bytes;
                }
                else
                {
                    others += bytes;
                }
            }
        }

        return filter <= others;
    }

    /// <summary>The rows of a batch of <paramref name="spec"/>: <see cref="BatchRows"/>, or fewer when the scan asks for fewer.</summary>
    internal static int RowsOf(ScanSpec spec) => spec.Options.BatchRows is > 0 and < BatchRows ? spec.Options.BatchRows : BatchRows;

    private static int[] Every(int count)
    {
        int[] all = new int[count];
        for (int i = 0; i < count; i++)
        {
            all[i] = i;
        }

        return all;
    }
}
