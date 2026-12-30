using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vorticity.Aggregating;

namespace Vorticity.Paging;

/// <summary>
/// Sets chunks of entries aside in a queue, one a page, in the order they are written; a chunk that no page holds goes over as
/// many as it takes. It stops where a page is refused, and goes on from there.
/// </summary>
/// <remarks>
/// A chunk begins by its length and how many entries it holds. One cut over several pages has its first piece after that head,
/// and a page of each of the others (<see cref="ChunkReader"/>).
/// </remarks>
internal sealed class ChunkPager
{
    /// <summary>The bytes before a chunk: its length, and how many entries it holds.</summary>
    internal const int Head = 2 * sizeof(int);

    private Block _page;

    // The entries of the chunk that lies aside, none for no such chunk, and how much of it is in pages.
    private int _aside;
    private int _copied;

    /// <summary>Where the chunk begun is written.</summary>
    internal SpillBuffer Buffer { get; } = new SpillBuffer();

    /// <summary>The bytes of the longest chunk so far.</summary>
    internal int Longest { get; private set; }

    /// <summary>
    /// Begins a chunk in <see cref="Buffer"/>, in a page of its own, once the one before is in <paramref name="into"/> whole;
    /// false when a page is refused, which <paramref name="step"/> then waits for.
    /// </summary>
    internal bool TryBegin(in Step step, Spool into)
    {
        if (!TryCopyAside(in step, into) || (_page.IsEmpty && !step.TryRentPage(out _page)))
        {
            return false;
        }

        BeginAgain(in step);
        return true;
    }

    /// <summary>Forgets what was written of the chunk begun: it is written again, with other entries.</summary>
    internal void BeginAgain(in Step step) => Buffer.Begin(step.Space.ArrayOf(_page), Head);

    /// <summary>
    /// The chunk begun holds <paramref name="entries"/> and is written: it goes to <paramref name="into"/>, or lies aside until
    /// there are pages for it (<see cref="TryBegin"/>, <see cref="TryFinish"/>); its entries may go from now on.
    /// </summary>
    internal void End(in Step step, Spool into, int entries)
    {
        int length = Buffer.Length;
        Longest = Math.Max(Longest, length);
        if (Buffer.IsAside)
        {
            (_aside, _copied) = (entries, 0);
            return;
        }

        WriteHead(step.Span(_page), length, entries);
        SetAside(in step, into, Head + length);
    }

    /// <summary>The last chunk is in <paramref name="into"/>, and nothing is held any more; false when a page is refused.</summary>
    internal bool TryFinish(in Step step, Spool into)
    {
        if (!TryCopyAside(in step, into))
        {
            return false;
        }

        step.Return(ref _page);
        Buffer.Release();
        return true;
    }

    internal static void WriteHead(Span<byte> at, int length, int entries)
    {
        MemoryMarshal.Write(at, length);
        MemoryMarshal.Write(at[sizeof(int)..], entries);
    }

    /// <summary>Copies the chunk aside, if there is one, over as many pages as it takes.</summary>
    private bool TryCopyAside(in Step step, Spool into)
    {
        if (_aside == 0)
        {
            return true;
        }

        ReadOnlySpan<byte> chunk = Buffer.Chunk;
        while (_copied < chunk.Length)
        {
            if (_page.IsEmpty && !step.TryRentPage(out _page))
            {
                return false;
            }

            Span<byte> page = step.Span(_page);
            int head = _copied == 0 ? Head : 0;
            if (head > 0)
            {
                WriteHead(page, chunk.Length, _aside);
            }

            int copied = Math.Min(chunk.Length - _copied, page.Length - head);
            chunk.Slice(_copied, copied).CopyTo(page[head..]);
            _copied += copied;
            SetAside(in step, into, head + copied);
        }

        _aside = 0;
        return true;
    }

    /// <summary>The page goes to the queue; one less than half full as a block of its size, when there is room for one.</summary>
    private void SetAside(in Step step, Spool into, int used)
    {
        if (used <= _page.Length / 2 && step.TryRentSpare(used, out Block cut))
        {
            step.Span(_page)[..used].CopyTo(step.Span(cut));
            into.Add(in step, ref cut, used);
            return;
        }

        into.Add(in step, ref _page, used);
    }
}

/// <summary>
/// Reads back what a <see cref="ChunkPager"/> set aside in a queue, a chunk at a time, within the steps of one space. What it
/// took and is not done with goes back to the front of the queue when the space is to give its room.
/// </summary>
internal class ChunkReader(Spool run)
{
    /// <summary>What <see cref="TryRead"/> gives when the next chunk is not in memory yet, or has no room there: at another step, it is.</summary>
    internal const int NotNow = -1;

    /// <summary>The queue.</summary>
    private protected Spool Run { get; } = run;

    // The page taken, and the head of the chunk that begins in it; no head read for no entry.
    private Block _page;
    private int _used;
    private int _length;
    private int _entries;

    // A chunk over several pages, put together, and how much of it is there.
    private Block _whole;
    private int _copied;

    /// <summary>
    /// The entries of the next chunk, in memory (<see cref="Chunk"/>) and the reader's until it is <see cref="Done"/>: until
    /// then, it is the same. 0 past the last, or <see cref="NotNow"/>.
    /// </summary>
    /// <param name="step">The step.</param>
    /// <param name="landing">What to wait for before the next step, a page on its way to the disk; null most of the time.</param>
    internal int TryRead(in Step step, out Task? landing)
    {
        landing = null;
        while (_entries == 0 || _copied < _length)
        {
            if (_page.IsEmpty)
            {
                landing = Run.TryTakeAsync(in step, out SpooledPage next);
                if (landing is not null)
                {
                    return NotNow;
                }

                if (next.IsNone)
                {
                    return _entries == 0 ? 0 : throw new InvalidOperationException("A chunk ends before its last page.");
                }

                (_page, _used) = (next.Page, next.Used);
            }

            if (step.Space.Away > 0)
            {
                // Read back from the disk before the next step.
                return NotNow;
            }

            Span<byte> page = step.Span(_page)[.._used];
            if (_entries == 0)
            {
                _length = MemoryMarshal.Read<int>(page);
                _entries = MemoryMarshal.Read<int>(page[sizeof(int)..]);
            }

            if (IsInPage)
            {
                return _entries;
            }

            if (_whole.IsEmpty && !step.TryRent(_length, out _whole))
            {
                return NotNow;
            }

            int head = _copied == 0 ? ChunkPager.Head : 0;
            page[head..].CopyTo(step.Span(_whole)[_copied..]);
            _copied += _used - head;
            step.Return(ref _page);
        }

        return _entries;
    }

    private bool IsInPage => _copied == 0 && ChunkPager.Head + _length <= _used;

    /// <summary>The bytes of the chunk <see cref="TryRead"/> gave, until the step ends.</summary>
    internal ReadOnlySpan<byte> Chunk(in Step step) => IsInPage ? step.Span(_page).Slice(ChunkPager.Head, _length) : step.Span(_whole);

    /// <summary>The chunk is read: the next one is read next.</summary>
    internal void Done(in Step step)
    {
        step.Return(ref _page);
        step.Return(ref _whole);
        Forget();
    }

    /// <summary>What was taken of the queue, and the reader is not done with, goes back to its front; false when a page is refused.</summary>
    internal bool TryPutBack(in Step step)
    {
        if (!_page.IsEmpty)
        {
            // The last page taken, after those a chunk was being put together from.
            Run.PutBack(in step, ref _page, _used);
        }

        if (_copied > 0 && !TryPutBack(in step, step.Span(_whole), _entries, ref _copied))
        {
            return false;
        }

        step.Return(ref _whole);
        Forget();
        return true;
    }

    /// <summary>
    /// The first <paramref name="left"/> bytes of <paramref name="chunk"/>, <paramref name="entries"/> of them in all, cut over
    /// several pages, go back to the front of the queue, the last piece first; false when a page is refused.
    /// </summary>
    private protected bool TryPutBack(in Step step, ReadOnlySpan<byte> chunk, int entries, ref int left)
    {
        int pageBytes = step.Space.Work.PageBytes;
        int first = pageBytes - ChunkPager.Head;
        while (left > 0)
        {
            if (_page.IsEmpty && !step.TryRentPage(out _page))
            {
                return false;
            }

            int from = left <= first ? 0 : first + ((left - first - 1) / pageBytes * pageBytes);
            int head = from == 0 ? ChunkPager.Head : 0;
            Span<byte> page = step.Span(_page);
            if (head > 0)
            {
                ChunkPager.WriteHead(page, chunk.Length, entries);
            }

            chunk[from..left].CopyTo(page[head..]);
            int used = head + left - from;
            left = from;
            Run.PutBack(in step, ref _page, used);
        }

        return true;
    }

    private void Forget()
    {
        _entries = 0;
        _length = 0;
        _copied = 0;
    }
}
