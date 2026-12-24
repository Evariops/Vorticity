using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Layouts;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>
/// The batches a key-ordered read gives of its merge: a long run where it lies, as the window of its input's batch it is, and
/// short ones, one after the other, gathered into a batch of their own.
/// </summary>
/// <remarks>
/// <para>
/// Objects whose keys interleave give runs of a row or two. Handed out a run at a time, a read of 2M rows over seven objects
/// spent four fifths of its 1.6 s cutting a window, projecting it and passing it through the scan's streams, a row at a time.
/// </para>
/// <para>
/// Nothing is read for the sake of a longer batch: the runs gathered are those the merge gives without taking an input's next
/// batch nor opening an object (<see cref="KeyOrderedMerge.TryStep"/>), whose rows it holds already, and a batch goes out
/// before it does. A consumer that stops early makes the merge read what it read a run at a time. The first batches hold few
/// rows, each up to twice those of the one before, for one that wants the first rows alone.
/// </para>
/// </remarks>
internal sealed class MergedBatches : IDisposable
{
    /// <summary>The rows of a run handed out where it lies: a window costs what the gather of some tens of rows does.</summary>
    internal const int LongRun = 128;

    /// <summary>The rows the first batch gathers at most.</summary>
    internal const int FirstRows = 256;

    /// <summary>The rows a batch gathers at most, a block's.</summary>
    internal const int MostRows = 8_192;

    /// <summary>The bytes the rows gathered name, past which no other run joins them: a read of long texts holds no second copy of many.</summary>
    private const long MostBytes = 4 << 20;

    private readonly KeyOrderedMerge _merge;
    private readonly MemoryAccount _account;
    private readonly Func<RecordBatch, RecordBatch>? _project;
    private readonly int _most;

    // The runs of the batch under way and the inputs' batches they lie in; the next run to hand out by itself when they are not
    // gathered.
    private readonly List<CanonicalRuns.Run> _runs = [];
    private readonly List<Source> _sources = [];
    private int _next;

    // Whether the merge is on a run no batch holds yet, one that did not join the runs before it.
    private bool _held;

    // Whether the rows are of a type a gather takes, as far as the read knows.
    private bool _gathers = true;
    private int _rows = FirstRows;

    private ScanContext? _context;
    private CanonicalArena? _windows;
    private RecordBatch? _view;

    // The input's batch that is the current one, whole, by its place among the sources; -1 when the view is.
    private int _whole = -1;

    /// <param name="merge">The merge, which this reads and its maker disposes.</param>
    /// <param name="account">Whom the rows gathered are counted for.</param>
    /// <param name="mostRows">The most rows a batch holds, 0 for no word on it.</param>
    /// <param name="project">The columns of an input's batch the read shows, in the batch's arena; null for all.</param>
    internal MergedBatches(KeyOrderedMerge merge, MemoryAccount account, int mostRows, Func<RecordBatch, RecordBatch>? project)
    {
        _merge = merge;
        _account = account;
        _project = project;
        _most = mostRows > 0 ? Math.Min(mostRows, MostRows) : MostRows;
    }

    /// <summary>The batch, valid until the next one is asked for.</summary>
    internal RecordBatch Current => _whole >= 0 ? _sources[_whole].Batch : _view ?? throw new InvalidOperationException("The read is not on a batch.");

    /// <summary>
    /// Where the rows of the object the batch's first run comes from start among the dataset's: what the batch's
    /// <see cref="RecordBatch.StartRow"/>, that run's, is counted from. The rows of the runs after it lie elsewhere.
    /// </summary>
    internal long FirstRow { get; private set; }

    /// <summary>Moves to the next batch.</summary>
    internal async ValueTask<bool> MoveNextAsync()
    {
        LetGo();
        if (_next < _runs.Count)
        {
            Show(_runs[_next++]);
            return true;
        }

        if (!_held && !await _merge.MoveNextAsync().ConfigureAwait(false))
        {
            return false;
        }

        _held = false;
        int rows = TakeRuns();
        if (_runs.Count > 1)
        {
            int root = Gathered(rows);
            if (root >= 0)
            {
                Source first = _sources[_runs[0].Source];
                FirstRow = first.FirstRow;
                _view = RecordBatch.Over(_context!.Canonical, root, first.Batch.StartRow + _runs[0].Row, _view);
                _next = _runs.Count;
                _rows = Math.Min(2 * _rows, _most);
                return true;
            }

            _gathers = false;
        }

        Show(_runs[_next++]);
        return true;
    }

    /// <summary>
    /// Takes the run the merge is on and, as long as they are short and the merge gives them without a read, those after it:
    /// how many rows they are.
    /// </summary>
    private int TakeRuns()
    {
        foreach (Source source in _sources)
        {
            source.Window.Gathered = -1;
        }

        _runs.Clear();
        _sources.Clear();
        _next = 0;
        int most = Math.Min(_rows, _most);
        int rows = 0;
        double bytes = 0;
        do
        {
            int count = _merge.CurrentRows;
            if (rows > 0 && (count >= LongRun || rows + count > most))
            {
                _held = true;
                break;
            }

            (KeyOrderedMerge.Window window, int row) = _merge.CurrentWindow;
            if (window.Gathered < 0)
            {
                window.Gathered = _sources.Count;
                RecordBatch batch = _project is null ? window.Batch! : window.Shown ??= _project(window.Batch!);
                _sources.Add(new Source(window, batch, _merge.CurrentFirstRow, row));
            }

            CollectionsMarshal.AsSpan(_sources)[window.Gathered].End = row + count;
            _runs.Add(new CanonicalRuns.Run(window.Gathered, row, count));
            rows += count;
            if (!_gathers || count >= LongRun)
            {
                break;
            }

            bytes += count * window.RowBytes();
        }
        while (rows < most && bytes < MostBytes && _merge.TryStep());

        return rows;
    }

    /// <summary>The rows of the runs taken, one node of the read's own arena; -1 when they are not to be gathered.</summary>
    private int Gathered(int rows)
    {
        Types.DType dtype = _sources[0].Batch.DType;
        if (!CanonicalRuns.Takes(dtype))
        {
            return -1;
        }

        _context ??= ScanContexts.Shared.Rent(_sources[0].Window.Input!.File, _account);
        return CanonicalRuns.Gather<Source>(_context.Decode, dtype, CollectionsMarshal.AsSpan(_sources), CollectionsMarshal.AsSpan(_runs), rows);
    }

    /// <summary>Makes the run <paramref name="run"/> the batch, where it lies: its input's batch when it is all of it, else a window of it.</summary>
    private void Show(CanonicalRuns.Run run)
    {
        Source source = _sources[run.Source];
        FirstRow = source.FirstRow;
        if (run.Row == 0 && run.Rows == source.Batch.RowCount)
        {
            _whole = run.Source;
            return;
        }

        // Cut into an arena of the read's own, reset at the next batch: cut into the input's, the windows' records would stay
        // there until it is given back, a handful a run.
        _windows ??= new CanonicalArena(64, _account);
        int root = CanonicalSlice.SliceAcross(source.Batch.Arena, _windows, source.Batch.RootIndex, run.Row, run.Rows);
        _view = RecordBatch.Over(_windows, root, source.Batch.StartRow + run.Row, _view);
    }

    private void LetGo()
    {
        _whole = -1;
        _view?.Dispose();
        _windows?.Reset();
        _context?.ResetBatch();
    }

    /// <summary>Gives back what the batches were gathered in.</summary>
    public void Dispose()
    {
        LetGo();
        _windows = null;
        if (_context is { } context)
        {
            _context = null;
            ScanContexts.Shared.Return(context);
        }
    }

    /// <summary>An input's batch some runs lie in, as the read shows it, and the rows they span.</summary>
    private struct Source(KeyOrderedMerge.Window window, RecordBatch batch, long firstRow, int first) : CanonicalRuns.ISource
    {
        internal readonly KeyOrderedMerge.Window Window = window;
        internal readonly RecordBatch Batch = batch;
        internal readonly long FirstRow = firstRow;
        internal readonly int First = first;
        internal int End;

        readonly CanonicalArena CanonicalRuns.ISource.Arena => Batch.Arena;

        readonly int CanonicalRuns.ISource.Node => Batch.RootIndex;

        readonly int CanonicalRuns.ISource.First => First;

        readonly int CanonicalRuns.ISource.End => End;
    }
}
