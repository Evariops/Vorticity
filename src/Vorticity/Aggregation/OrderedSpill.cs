using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Paging;

namespace Vorticity.Aggregating;

/// <summary>
/// Entries of one size put in order: gathered in a block, sorted there, and laid out in pages as a sorted run each time the
/// engine asks for their room; read back in order, a page of each run at a time (<see cref="OrderedEntries{T, TOrder}"/>). One
/// flow at a time adds to it.
/// </summary>
/// <typeparam name="T">An entry, written as its bytes lie.</typeparam>
/// <typeparam name="TOrder">The order: nothing tells apart two entries it holds equal.</typeparam>
internal sealed class OrderedSpill<T, TOrder> : ISpillable, IDisposable
    where T : unmanaged
    where TOrder : struct, IComparer<T>
{
    private readonly TableArrays _arrays;
    private Block<T> _block;
    private bool _sorted;

    // The run being laid out, and the entries of it that are.
    private Spool? _run;
    private int _laid;

    /// <summary>No entry yet, those to come in the memory of <paramref name="work"/>; outside any for null, where nothing is laid out.</summary>
    internal OrderedSpill(Work? work)
    {
        Space = work?.Open(this);
        _arrays = Space is null ? TableArrays.Uncounted : new TableArrays(Space);
    }

    /// <summary>The space of the entries, within a step of which they are added; null outside a work.</summary>
    internal Workspace? Space { get; }

    /// <summary>The runs laid out, each a queue of pages in order.</summary>
    internal List<Spool> Runs { get; } = [];

    /// <summary>The block of the entries held in memory, the first <see cref="Held"/> of it.</summary>
    internal Block<T> Block => _block;

    /// <summary>The entries held in memory.</summary>
    internal int Held { get; private set; }

    /// <summary>Room for <paramref name="count"/> entries more, every one of which the caller writes before its step ends.</summary>
    /// <exception cref="NoRoomException">There is none now: nothing was added.</exception>
    internal Span<T> Add(int count)
    {
        if (Held + count > _block.Length)
        {
            TableArrays.Resize(_arrays, ref _block, Scratch.Capacity(Held + count, _block.Length));
        }

        Span<T> into = _block.AsSpan(Held, count);
        Held += count;
        _sorted = false;
        return into;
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

    /// <summary>The entries stay where they are from here on, sorted: until the spill is disposed of, or lets them go (<see cref="EmptyAsync"/>).</summary>
    internal async ValueTask PinAsync(CancellationToken cancellationToken)
    {
        if (Space is { } space)
        {
            using Step step = await space.StepAsync(cancellationToken);
            space.IsPinned = true;
        }

        Sort();
    }

    /// <summary>Lays out what is left in memory.</summary>
    internal ValueTask EmptyAsync(CancellationToken cancellationToken)
    {
        Space!.IsPinned = false;
        return Space.EmptyAsync(cancellationToken);
    }

    /// <inheritdoc/>
    bool ISpillable.ToPages(in Step step)
    {
        if (Held == 0)
        {
            return true;
        }

        Sort();
        Work work = step.Space.Work;
        _run ??= work.NewSpool();
        int page = Math.Max(1, work.PageBytes / Unsafe.SizeOf<T>());
        while (_laid < Held)
        {
            if (!step.TryRentPage(out Block rented))
            {
                return false;
            }

            ReadOnlySpan<byte> entries = MemoryMarshal.AsBytes(_block.AsSpan(_laid, Math.Min(page, Held - _laid)));
            entries.CopyTo(step.Span(rented));
            _run.Add(in step, ref rented, entries.Length);
            _laid += entries.Length / Unsafe.SizeOf<T>();
        }

        Runs.Add(_run);
        _run = null;
        _laid = 0;
        Held = 0;
        _arrays.Return(_block);
        _block = default;
        return true;
    }

    /// <summary>What it holds let go; the runs are their reader's.</summary>
    public void Dispose()
    {
        if (Space is not { } space)
        {
            _arrays.Return(_block);
        }
        else
        {
            if (space.TryHold())
            {
                _arrays.Return(_block);
                _arrays.LetGo();
                space.EndHold();
            }

            space.Dispose();
        }

        _block = default;
        Held = 0;
    }
}

/// <summary>
/// The entries of several <see cref="OrderedSpill{T, TOrder}"/>, a lane's each, in one order: those held in memory merged
/// where they lie when none was laid out; every one from pages otherwise, a page of each run in memory. Runs too many for a
/// page each within a quarter of the memory are merged by levels first, each level writing the entries once.
/// </summary>
internal sealed class OrderedEntries<T, TOrder> : ISpillable, IDisposable
    where T : unmanaged
    where TOrder : struct, IComparer<T>
{
    // The entries of a page of the merged order, when several sources give them.
    private const int MergedEntries = 1_024;

    // The space of the pages read, one a run: what a merge cannot do without, and never lays out.
    private readonly Workspace? _space;
    private readonly List<Source> _sources = [];

    // The sources left, the one with the least entry first: a heap of them, by their first entry.
    private Source[] _heap = [];
    private int _left;
    private bool _started;
    private Block<T> _merged;
    private int _count;
    private bool _alone;

    private OrderedEntries(Work? work) => _space = work?.Open(this);

    /// <summary>The entries of the page read last, in order.</summary>
    internal ReadOnlySpan<T> Page => _alone ? _heap[0].Rest : _merged.AsSpan(0, _count);

    /// <summary>The entries of <paramref name="spills"/>, all in the memory of <paramref name="work"/>, which keep what they hold until they are disposed, past these.</summary>
    internal static async ValueTask<OrderedEntries<T, TOrder>> OpenAsync(IReadOnlyList<OrderedSpill<T, TOrder>> spills, Work? work, CancellationToken cancellationToken)
    {
        bool written = false;
        foreach (OrderedSpill<T, TOrder> spill in spills)
        {
            await spill.PinAsync(cancellationToken).ConfigureAwait(false);
            written |= spill.Runs.Count > 0;
        }

        if (!written)
        {
            OrderedEntries<T, TOrder> inPlace = new OrderedEntries<T, TOrder>(work: null);
            foreach (OrderedSpill<T, TOrder> spill in spills)
            {
                inPlace._sources.Add(new Source(spill.Block, spill.Held));
            }

            return inPlace;
        }

        List<Spool> runs = [];
        foreach (OrderedSpill<T, TOrder> spill in spills)
        {
            await spill.EmptyAsync(cancellationToken).ConfigureAwait(false);
            runs.AddRange(spill.Runs);
        }

        int most = (int)Math.Clamp(work!.Limit / 4 / work.PageBytes, 2, int.MaxValue);
        while (runs.Count > most)
        {
            List<Spool> merged = [];
            for (int first = 0; first < runs.Count; first += most)
            {
                using OrderedEntries<T, TOrder> several = Over(runs.GetRange(first, Math.Min(most, runs.Count - first)), work);
                merged.Add(await several.WriteAsync(cancellationToken).ConfigureAwait(false));
            }

            runs = merged;
        }

        return Over(runs, work);
    }

    private static OrderedEntries<T, TOrder> Over(List<Spool> runs, Work work)
    {
        OrderedEntries<T, TOrder> entries = new OrderedEntries<T, TOrder>(work);
        entries._space!.IsPinned = true;
        foreach (Spool run in runs)
        {
            entries._sources.Add(new Source(run, entries._space));
        }

        return entries;
    }

    /// <summary>Every entry, in one run.</summary>
    private async ValueTask<Spool> WriteAsync(CancellationToken cancellationToken)
    {
        Spool run = _space!.Work.NewSpool();
        Block page = default;
        int used = 0;
        while (await NextAsync(cancellationToken).ConfigureAwait(false))
        {
            for (int at = 0; at < Page.Length;)
            {
                using Step step = await _space.StepAsync(cancellationToken);
                if (page.IsEmpty && !step.TryRentPage(out page))
                {
                    continue;
                }

                Span<T> into = MemoryMarshal.Cast<byte, T>(step.Span(page)[used..]);
                ReadOnlySpan<T> some = Page.Slice(at, Math.Min(into.Length, Page.Length - at));
                some.CopyTo(into);
                at += some.Length;
                used += some.Length * Unsafe.SizeOf<T>();
                if (some.Length == into.Length)
                {
                    run.Add(in step, ref page, used);
                    used = 0;
                }
            }
        }

        if (used > 0)
        {
            using Step step = await _space.StepAsync(cancellationToken);
            run.Add(in step, ref page, used);
        }

        return run;
    }

    /// <inheritdoc/>
    bool ISpillable.ToPages(in Step step) => true;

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
            _merged = Blocks.Rent<T>(MergedEntries);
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

    /// <summary>The pages read go, and the runs not read to their end.</summary>
    public void Dispose()
    {
        foreach (Source source in _sources)
        {
            source.Dispose();
        }

        _sources.Clear();
        _heap = [];
        _left = 0;
        _alone = false;
        Blocks.Return(_merged);
        _merged = default;
        _space?.Dispose();
    }

    /// <summary>Entries in order: a spill's held in memory, or a run's, a page of them at a time.</summary>
    private sealed class Source : IDisposable
    {
        private readonly Spool? _run;
        private readonly Workspace? _space;
        private Block _rented;
        private Block<T> _page;
        private int _at;
        private int _held;

        internal Source(Block<T> entries, int count)
        {
            _page = entries;
            _held = count;
        }

        internal Source(Spool run, Workspace space)
        {
            _run = run;
            _space = space;
        }

        internal ref T First => ref _page[_at];

        /// <summary>The entries of the page not taken.</summary>
        internal ReadOnlySpan<T> Rest => _page.AsSpan(_at, _held - _at);

        internal void Take(int count) => _at += count;

        /// <summary>The next page once the one held is taken; false past the last.</summary>
        internal async ValueTask<bool> ReadAsync(CancellationToken cancellationToken)
        {
            if (_at < _held)
            {
                return true;
            }

            _at = 0;
            _held = 0;
            if (_run is null)
            {
                return false;
            }

            using (Step step = await _space!.StepAsync(cancellationToken))
            {
                step.Return(ref _rented);
            }

            SpooledPage next = await _run.TakeAsync(_space, cancellationToken).ConfigureAwait(false);
            if (next.IsNone)
            {
                return false;
            }

            // The page there, whichever way it came: nobody moves it, the space being pinned.
            using (Step step = await _space.StepAsync(cancellationToken))
            {
                _rented = next.Page;
                _held = next.Used / Unsafe.SizeOf<T>();
                _page = new Block<T>(_space.ArrayOf(_rented), _held);
            }

            return true;
        }

        public void Dispose()
        {
            _run?.Dispose();
            _page = default;
            _held = _at = 0;
        }
    }
}
