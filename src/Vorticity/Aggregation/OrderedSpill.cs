using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// Entries of one size put in order under a query's memory: gathered in a block while the budget holds them, sorted there,
/// and written to the scratch as a sorted run each time it holds no more of them; read back in order, a page of each run at a
/// time (<see cref="OrderedEntries{T, TOrder}"/>). One flow at a time adds to it.
/// </summary>
/// <typeparam name="T">An entry, written as its bytes lie.</typeparam>
/// <typeparam name="TOrder">The order: nothing tells apart two entries it holds equal.</typeparam>
/// <param name="memory">What the entries are held under; null for none, and nothing is written then.</param>
/// <param name="scope">The query's scratch, where the runs go; null with no memory.</param>
/// <param name="most">The bytes it holds of the query's memory at most, beside what feeds it.</param>
internal sealed class OrderedSpill<T, TOrder>(QueryMemory? memory, SpillScope? scope, long most) : IDisposable
    where T : unmanaged
    where TOrder : struct, IComparer<T>
{
    private Block<T> _block;
    private SpillFile? _file;
    private bool _sorted;

    /// <summary>The runs written.</summary>
    internal List<OrderedRun> Runs { get; } = [];

    /// <summary>The block of the entries held in memory, the first <see cref="Held"/> of it.</summary>
    internal Block<T> Block => _block;

    /// <summary>The entries held in memory.</summary>
    internal int Held { get; private set; }

    /// <summary>
    /// Room for <paramref name="count"/> entries more, every one of which the caller writes; false when the budget does not
    /// hold them beside those held, which <see cref="WriteAsync"/> then writes aside.
    /// </summary>
    internal bool TryAdd(int count, out Span<T> into)
    {
        if (Held + count > _block.Length && !TryGrow(Held + count))
        {
            into = default;
            return false;
        }

        into = _block.AsSpan(Held, count);
        Held += count;
        _sorted = false;
        return true;
    }

    private bool TryGrow(int length)
    {
        int capacity = Scratch.Capacity(length, _block.Length);
        if ((Held > 0 && Blocks.BytesFor<T>(capacity) > most) || !Blocks.TryRent(memory, capacity, out Block<T> grown))
        {
            return false;
        }

        _block.AsSpan(0, Held).CopyTo(grown);
        Blocks.Return(memory, _block);
        _block = grown;
        return true;
    }

    /// <summary>
    /// The entries held written as a sorted run, and room made for <paramref name="count"/> more: in the block they lay in, or
    /// in another, waited for, when it is shorter.
    /// </summary>
    internal async ValueTask WriteAsync(int count, CancellationToken cancellationToken)
    {
        if (Held > 0)
        {
            Sort();
            _file ??= scope!.NewFile();
            int bytes = Held * Unsafe.SizeOf<T>();
            Runs.Add(new OrderedRun(_file, await _file.AppendAsync(_block.Bytes.AsMemory(0, bytes), cancellationToken).ConfigureAwait(false), Held));
            scope!.Ran(bytes);
            Held = 0;
        }

        if (count > _block.Length && !TryGrow(count))
        {
            LetGo();
            long bytes = Blocks.BytesFor<T>(count);
            await memory!.TakeInTurnAsync(bytes, cancellationToken).ConfigureAwait(false);
            memory.Measure(bytes);
            _block = Blocks.Rent<T>(count);
        }
    }

    /// <summary>Puts the entries held in order, unless they are.</summary>
    internal void Sort()
    {
        if (!_sorted)
        {
            _block.AsSpan(0, Held).Sort(default(TOrder));
            _sorted = true;
        }
    }

    /// <summary>The block given back: its entries are written, or read.</summary>
    internal void LetGo()
    {
        Blocks.Return(memory, _block);
        _block = default;
        Held = 0;
    }

    /// <summary>What it holds let go, its file gone.</summary>
    public void Dispose()
    {
        LetGo();
        _file?.Dispose();
        _file = null;
        Runs.Clear();
    }
}

/// <summary>A sorted run of entries of one size in the scratch.</summary>
/// <param name="File">Its file.</param>
/// <param name="Start">Where it starts there.</param>
/// <param name="Entries">Its entries.</param>
internal readonly record struct OrderedRun(SpillFile File, long Start, long Entries);

/// <summary>
/// The entries of several <see cref="OrderedSpill{T, TOrder}"/>, a lane's each, in one order: those held in memory merged
/// where they lie when none wrote a run; every one from the scratch otherwise, a page of each run in memory. Runs too many
/// for a page each within a quarter of the room are merged by levels first, each level writing the entries once.
/// </summary>
internal sealed class OrderedEntries<T, TOrder> : IDisposable
    where T : unmanaged
    where TOrder : struct, IComparer<T>
{
    // The entries of a page of the merged order, when several sources give them.
    private const int MergedEntries = 1_024;

    private readonly QueryMemory? _memory;
    private readonly List<Source> _sources = [];

    // The files the levels of a merge wrote, gone with the entries.
    private readonly List<SpillFile> _files = [];

    // The sources left, the one with the least entry first: a heap of them, by their first entry.
    private Source[] _heap = [];
    private int _left;
    private bool _started;
    private Block<T> _merged;
    private int _count;
    private bool _alone;

    private OrderedEntries(QueryMemory? memory) => _memory = memory;

    /// <summary>The entries of the page read last, in order.</summary>
    internal ReadOnlySpan<T> Page => _alone ? _heap[0].Rest : _merged.AsSpan(0, _count);

    /// <summary>The entries of <paramref name="spills"/>, which keep what they hold until they are disposed, past these.</summary>
    internal static async ValueTask<OrderedEntries<T, TOrder>> OpenAsync(
        IReadOnlyList<OrderedSpill<T, TOrder>> spills, QueryMemory? memory, SpillScope? scope, CancellationToken cancellationToken)
    {
        bool written = false;
        foreach (OrderedSpill<T, TOrder> spill in spills)
        {
            written |= spill.Runs.Count > 0;
        }

        OrderedEntries<T, TOrder> entries = new OrderedEntries<T, TOrder>(memory);
        if (!written)
        {
            foreach (OrderedSpill<T, TOrder> spill in spills)
            {
                spill.Sort();
                entries._sources.Add(new Source(spill.Block, spill.Held));
            }

            return entries;
        }

        List<OrderedRun> runs = [];
        foreach (OrderedSpill<T, TOrder> spill in spills)
        {
            await spill.WriteAsync(0, cancellationToken).ConfigureAwait(false);
            spill.LetGo();
            runs.AddRange(spill.Runs);
        }

        try
        {
            int page = Math.Max(1, SpillBuffer.PageOf(memory, lanes: 1) / Unsafe.SizeOf<T>());
            long room = Math.Max(memory!.Ceiling / 16, memory.Ceiling - memory.Held);
            int most = (int)Math.Clamp(room / 4 / Blocks.BytesFor<T>(page), 2, int.MaxValue);
            while (runs.Count > most)
            {
                runs = await entries.LevelAsync(runs, most, page, scope!, cancellationToken).ConfigureAwait(false);
            }

            entries.Over(runs, page);
            return entries;
        }
        catch
        {
            entries.Dispose();
            throw;
        }
    }

    private void Over(List<OrderedRun> runs, int page)
    {
        foreach (OrderedRun run in runs)
        {
            _sources.Add(new Source(run, Blocks.RentOn<T>(_memory, (int)Math.Min(page, run.Entries))));
        }
    }

    /// <summary>Every <paramref name="most"/> runs merged into one, of a file of the level's own; the files of the level before gone.</summary>
    private async ValueTask<List<OrderedRun>> LevelAsync(List<OrderedRun> runs, int most, int page, SpillScope scope, CancellationToken cancellationToken)
    {
        SpillFile file = scope.NewFile();
        SpillFile? before = _files.Count > 0 ? _files[^1] : null;
        _files.Add(file);
        List<OrderedRun> merged = [];
        for (int first = 0; first < runs.Count; first += most)
        {
            using OrderedEntries<T, TOrder> several = new OrderedEntries<T, TOrder>(_memory);
            several.Over(runs.GetRange(first, Math.Min(most, runs.Count - first)), page);
            long start = file.Length;
            long entries = 0;
            while (await several.NextAsync(cancellationToken).ConfigureAwait(false))
            {
                entries += several.Page.Length;
                await file.AppendAsync(several.Bytes, cancellationToken).ConfigureAwait(false);
            }

            merged.Add(new OrderedRun(file, start, entries));
            scope.Ran(entries * Unsafe.SizeOf<T>());
        }

        before?.Dispose();
        return merged;
    }

    /// <summary>The bytes of <see cref="Page"/>.</summary>
    private ReadOnlyMemory<byte> Bytes => _alone ? _heap[0].Bytes : _merged.Bytes.AsMemory(0, _count * Unsafe.SizeOf<T>());

    /// <summary>Reads the next page of the order; false past the last entry.</summary>
    internal async ValueTask<bool> NextAsync(CancellationToken cancellationToken)
    {
        if (!_started)
        {
            _started = true;
            _heap = new Source[_sources.Count];
            foreach (Source source in _sources)
            {
                if (await source.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    Push(source);
                }
            }
        }
        else if (_alone)
        {
            // The page of the one source left, handed as it lay.
            _heap[0].Take(_heap[0].Rest.Length);
            _left = await _heap[0].ReadAsync(cancellationToken).ConfigureAwait(false) ? 1 : 0;
        }

        _alone = _left == 1;
        if (_left <= 1)
        {
            return _alone;
        }

        if (_merged.IsDefault)
        {
            _merged = Blocks.RentOn<T>(_memory, MergedEntries);
        }

        _count = 0;
        while (_count < MergedEntries && _left > 1)
        {
            // Up to the page's end, or to the end of the source that gives the least: its next page is read then.
            Merge();
            if (_heap[0].Rest.IsEmpty)
            {
                Source ended = _heap[0];
                if (!await ended.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    _heap[0] = _heap[--_left];
                }

                Sink(0);
            }
        }

        return true;
    }

    /// <summary>The least entries, one after the other, until the page is full or the first source has none in memory.</summary>
    private void Merge()
    {
        Span<T> into = _merged.AsSpan(0, MergedEntries);
        while (_count < into.Length)
        {
            Source first = _heap[0];
            into[_count++] = first.First;
            first.Take(1);
            if (first.Rest.IsEmpty)
            {
                return;
            }

            Sink(0);
        }
    }

    private void Push(Source source)
    {
        int at = _left++;
        while (at > 0 && Before(source, _heap[(at - 1) / 2]))
        {
            _heap[at] = _heap[(at - 1) / 2];
            at = (at - 1) / 2;
        }

        _heap[at] = source;
    }

    /// <summary>The source at <paramref name="at"/>, whose first entry changed, back to its place.</summary>
    private void Sink(int at)
    {
        Source source = _heap[at];
        while (true)
        {
            int child = (2 * at) + 1;
            if (child >= _left)
            {
                break;
            }

            if (child + 1 < _left && Before(_heap[child + 1], _heap[child]))
            {
                child++;
            }

            if (!Before(_heap[child], source))
            {
                break;
            }

            _heap[at] = _heap[child];
            at = child;
        }

        _heap[at] = source;
    }

    private static bool Before(Source left, Source right) => default(TOrder).Compare(left.First, right.First) < 0;

    public void Dispose()
    {
        foreach (Source source in _sources)
        {
            source.Release(_memory);
        }

        _sources.Clear();
        _heap = [];
        _left = 0;
        _alone = false;
        Blocks.Return(_memory, _merged);
        _merged = default;
        foreach (SpillFile file in _files)
        {
            file.Dispose();
        }

        _files.Clear();
    }

    /// <summary>Entries in order: a spill's held in memory, or a run's, a page of them at a time.</summary>
    private sealed class Source
    {
        private readonly bool _lent;
        private readonly OrderedRun _run;
        private Block<T> _page;
        private long _read;
        private int _at;
        private int _held;

        internal Source(Block<T> entries, int count)
        {
            _lent = true;
            _page = entries;
            _held = count;
        }

        internal Source(OrderedRun run, Block<T> page)
        {
            _run = run;
            _page = page;
        }

        internal ref T First => ref _page[_at];

        /// <summary>The entries of the page not taken.</summary>
        internal ReadOnlySpan<T> Rest => _page.AsSpan(_at, _held - _at);

        internal ReadOnlyMemory<byte> Bytes => _page.Bytes.AsMemory(_at * Unsafe.SizeOf<T>(), (_held - _at) * Unsafe.SizeOf<T>());

        internal void Take(int count) => _at += count;

        /// <summary>The next page once the one held is taken; false past the last.</summary>
        internal async ValueTask<bool> ReadAsync(CancellationToken cancellationToken)
        {
            if (_at < _held)
            {
                return true;
            }

            int count = _lent ? 0 : (int)Math.Min(_page.Length, _run.Entries - _read);
            _at = 0;
            _held = count;
            if (count == 0)
            {
                return false;
            }

            int size = Unsafe.SizeOf<T>();
            await _run.File.ReadAsync(_run.Start + (_read * size), _page.Bytes.AsMemory(0, count * size), cancellationToken).ConfigureAwait(false);
            _read += count;
            return true;
        }

        /// <summary>The page given back to <paramref name="memory"/>, unless its spill holds it.</summary>
        internal void Release(QueryMemory? memory)
        {
            if (!_lent)
            {
                Blocks.Return(memory, _page);
            }

            _page = default;
            _held = _at = 0;
        }
    }
}
