using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;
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

    /// <summary>Lays out what is left in memory.</summary>
    internal ValueTask EmptyAsync(CancellationToken cancellationToken) => Space!.EmptyAsync(cancellationToken);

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
            space.Dispose(
                this,
                static spill =>
                {
                    spill._arrays.Return(spill._block);
                    spill._arrays.LetGo();
                });
        }

        _block = default;
        Held = 0;
    }
}

/// <summary>
/// The entries of several <see cref="OrderedSpill{T, TOrder}"/>, a lane's each, in one order: each laid out in a run, which
/// stays in memory while there is room, and the runs merged, a page of each at a time. Runs too many for a
/// page each within a quarter of the memory are merged by levels first, each level writing the entries once.
/// </summary>
/// <remarks>
/// The entries are read within steps, a few at a time, and handed on in a block of their own: between two, the pages read go
/// back to the front of their runs when others need the room. Pages that go back time after time before any entry came out
/// of them say that there is no room for as many: half of the runs are merged into one first.
/// </remarks>
internal sealed class OrderedEntries<T, TOrder> : ISpillable, IDisposable
    where T : unmanaged
    where TOrder : struct, IComparer<T>
{
    // The entries of a page of the merged order.
    private const int MergedEntries = 1_024;

    // How many times the pages read may go back with no entry given before fewer runs are read at once.
    private const int MostEmptied = 3;

    // The space of the pages read, one a run; null for entries read where they lie, outside a work.
    private readonly Workspace? _space;
    private readonly List<Source> _sources = [];

    // The sources left, the one with the least entry first: a heap of them, by their first entry; and whether it is made.
    private Source[] _heap = [];
    private int _left;
    private bool _seated;
    private Block<T> _merged;
    private int _count;
    private int _emptied;

    private OrderedEntries(Work? work) => _space = work?.OpenReader(this);

    /// <summary>The entries read last, in order.</summary>
    internal ReadOnlySpan<T> Page => _merged.AsSpan(0, _count);

    /// <summary>The entries of <paramref name="spills"/>, all in the memory of <paramref name="work"/>, which hold none any more; outside any for null, where they keep them until they are disposed, past these.</summary>
    internal static async ValueTask<OrderedEntries<T, TOrder>> OpenAsync(IReadOnlyList<OrderedSpill<T, TOrder>> spills, Work? work, CancellationToken cancellationToken)
    {
        if (work is null)
        {
            OrderedEntries<T, TOrder> inPlace = new OrderedEntries<T, TOrder>(work: null);
            foreach (OrderedSpill<T, TOrder> spill in spills)
            {
                spill.Sort();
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

        int most = (int)Math.Clamp(work.Limit / 4 / work.PageBytes, 2, int.MaxValue);
        return Over(await RunLevels.ReduceAsync(runs, _ => most, MergedAsync, cancellationToken).ConfigureAwait(false), work);

        async ValueTask<Spool> MergedAsync(List<Spool> several, CancellationToken token)
        {
            using OrderedEntries<T, TOrder> merged = Over(several, work);
            return await merged.WriteAsync(work, token).ConfigureAwait(false);
        }
    }

    private static OrderedEntries<T, TOrder> Over(List<Spool> runs, Work work)
    {
        OrderedEntries<T, TOrder> entries = new OrderedEntries<T, TOrder>(work);
        foreach (Spool run in runs)
        {
            entries._sources.Add(new Source(run));
        }

        return entries;
    }

    /// <summary>Every entry, in one run.</summary>
    private async ValueTask<Spool> WriteAsync(Work work, CancellationToken cancellationToken)
    {
        Spool run = work.NewSpool();
        using Workspace writing = work.Open(PassingState.Instance);
        Block page = default;
        int used = 0;
        while (await NextAsync(cancellationToken).ConfigureAwait(false))
        {
            for (int at = 0; at < _count;)
            {
                using Step step = await writing.StepAsync(cancellationToken);
                if (page.IsEmpty && !step.TryRentPage(out page))
                {
                    continue;
                }

                Span<T> into = MemoryMarshal.Cast<byte, T>(step.Span(page)[used..]);
                ReadOnlySpan<T> some = Page.Slice(at, Math.Min(into.Length, _count - at));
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
            using Step step = await writing.StepAsync(cancellationToken);
            run.Add(in step, ref page, used);
        }

        return run;
    }

    /// <inheritdoc/>
    bool ISpillable.ToPages(in Step step)
    {
        _seated = false;
        _emptied++;
        foreach (Source source in _sources)
        {
            source.PutBack(in step);
        }

        return true;
    }

    /// <summary>Reads the next entries of the order; false past the last.</summary>
    internal async ValueTask<bool> NextAsync(CancellationToken cancellationToken)
    {
        if (_merged.IsDefault)
        {
            _merged = Blocks.Rent<T>(MergedEntries);
        }

        if (_space is null)
        {
            return TryNext();
        }

        _emptied = 0;
        while (true)
        {
            if (_emptied > MostEmptied && _sources.Count > 2)
            {
                await NarrowAsync(cancellationToken).ConfigureAwait(false);
            }

            Task? landing;
            try
            {
                using Step step = await _space.StepAsync(cancellationToken);
                if (TrySeat(in step, out landing))
                {
                    _space.GoesFurther();
                    return TryNext();
                }
            }
            catch (VortexMemoryException) when (_sources.Count > 2 && _emptied <= MostEmptied)
            {
                // Nobody has the room of its next page to give: fewer are to be read at once.
                _emptied = MostEmptied + 1;
                continue;
            }

            await Spool.LandedAsync(landing, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Merges the first half of the sources into one, what each has left of its run.</summary>
    private async ValueTask NarrowAsync(CancellationToken cancellationToken)
    {
        await _space!.EmptyAsync(cancellationToken).ConfigureAwait(false);
        int half = (_sources.Count + 1) / 2;
        using OrderedEntries<T, TOrder> several = new OrderedEntries<T, TOrder>(_space.Work);
        several._sources.AddRange(_sources[..half]);
        _sources.RemoveRange(0, half);
        _sources.Add(new Source(await several.WriteAsync(_space.Work, cancellationToken).ConfigureAwait(false)));
        _emptied = 0;
    }

    /// <summary>Every source that has more stands on an entry, its page in memory; false when one is not yet: at the next step, once <paramref name="landing"/> is over when there is one.</summary>
    private bool TrySeat(in Step step, out Task? landing)
    {
        landing = null;
        foreach (Source source in _sources)
        {
            if (!source.TryStand(in step, out landing))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The next entries, until the block is full or the first source has none in memory; false when no source has any.</summary>
    private bool TryNext()
    {
        if (!_seated)
        {
            _seated = true;
            _heap = _heap.Length == _sources.Count ? _heap : new Source[_sources.Count];
            _left = 0;
            foreach (Source source in _sources)
            {
                if (!source.Rest.IsEmpty)
                {
                    Push(source);
                }
            }
        }
        else if (_left > 0)
        {
            // The one whose page the last entries ended stands on its next, or on none.
            if (_heap[0].Rest.IsEmpty)
            {
                _heap[0] = _heap[--_left];
            }

            Sink(0);
        }

        _count = 0;
        if (_left == 1)
        {
            ReadOnlySpan<T> rest = _heap[0].Rest;
            _count = Math.Min(rest.Length, MergedEntries);
            rest[.._count].CopyTo(_merged);
            _heap[0].Take(_count);
        }
        else if (_left > 1)
        {
            Merge();
        }

        return _count > 0;
    }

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
        if (_left == 0)
        {
            return;
        }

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
        Blocks.Return(_merged);
        _merged = default;
        _space?.Dispose();
    }

    /// <summary>Entries in order: a block of them, or a run's, a page of them at a time.</summary>
    private sealed class Source : IDisposable
    {
        private readonly Spool? _run;
        private Block _rented;
        private int _used;
        private bool _isDone;

        // The entries of the page, within a step; those taken stay taken when the page goes back to its run and comes again.
        private Block<T> _page;
        private int _at;
        private int _held;

        internal Source(Block<T> entries, int count)
        {
            _page = entries;
            _held = count;
        }

        internal Source(Spool run) => _run = run;

        internal ref T First => ref _page[_at];

        /// <summary>The entries of the page not taken.</summary>
        internal ReadOnlySpan<T> Rest => _page.AsSpan(_at, _held - _at);

        internal void Take(int count) => _at += count;

        /// <summary>Its page in memory, the next once the one it held is taken, or none past the last; false when it is not there yet.</summary>
        internal bool TryStand(in Step step, out Task? landing)
        {
            landing = null;
            if (_isDone)
            {
                return true;
            }

            if (!_rented.IsEmpty && _at == _held && _held > 0)
            {
                step.Return(ref _rented);
                (_at, _held) = (0, 0);
            }

            if (_rented.IsEmpty)
            {
                landing = _run!.TryTakeAsync(in step, out SpooledPage next);
                if (landing is not null)
                {
                    return false;
                }

                (_rented, _used) = (next.Page, next.Used);
                if (next.IsNone)
                {
                    _isDone = true;
                    _page = default;
                    return true;
                }
            }

            if (step.Space.Away > 0)
            {
                // Read back from the disk before the next step.
                return false;
            }

            _held = _used / Unsafe.SizeOf<T>();
            _page = new Block<T>(step.Space.ArrayOf(_rented), _held);
            return true;
        }

        /// <summary>The page goes back to the front of its run; the entries taken of it are counted for when it comes again.</summary>
        internal void PutBack(in Step step)
        {
            _page = default;
            if (_rented.IsEmpty)
            {
                return;
            }

            if (_held > 0 && _at == _held)
            {
                step.Return(ref _rented);
                (_at, _held) = (0, 0);
                return;
            }

            _run!.PutBack(in step, ref _rented, _used);
            _held = 0;
        }

        public void Dispose()
        {
            _run?.Dispose();
            _page = default;
            _held = _at = 0;
        }
    }
}
