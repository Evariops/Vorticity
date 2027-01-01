using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Vorticity.Paging;

/// <summary>
/// Sets chunks of entries aside in a queue, in the order they are written: one a page, or as many as a page holds. A chunk that
/// no page holds goes over as many as it takes. It stops where a page is refused, and goes on from there.
/// </summary>
/// <remarks>
/// A chunk begins by its length and how many entries it holds. One cut over several pages begins a page, has its first piece
/// after that head, and a page of each of the others (<see cref="ChunkReader"/>).
/// </remarks>
/// <param name="fills">Whether a page takes chunks until it is full, or until it is asked for (<see cref="Flush"/>).</param>
/// <param name="blockBytes">The bytes of the blocks that serve for pages, for one of many pagers open at once; 0 for whole pages.</param>
internal sealed class ChunkPager(bool fills = false, int blockBytes = 0)
{
    /// <summary>The bytes before a chunk: its length, and how many entries it holds.</summary>
    internal const int Head = 2 * sizeof(int);

    // The page being written, and the bytes of the chunks it holds.
    private Block _page;
    private int _used;

    // The entries of the chunk that lies aside, none for no such chunk, and how much of it is in pages.
    private int _aside;
    private int _copied;

    /// <summary>Where the chunk begun is written.</summary>
    internal SpillBuffer Buffer { get; } = new SpillBuffer();

    /// <summary>The bytes of the longest chunk so far.</summary>
    internal int Longest { get; private set; }

    /// <summary>Whether the last chunk is on no page yet.</summary>
    internal bool HasAside => _aside > 0;

    /// <summary>Whether the page holds chunks that are in no queue yet (<see cref="Flush"/>).</summary>
    internal bool HasPage => _used > 0;

    /// <summary>The bytes of the page it holds; none between two.</summary>
    internal int Held => _page.Length;

    /// <summary>Whether the chunk that lies aside goes over several pages.</summary>
    internal bool IsLarge(in Step step) => HasAside && (long)Buffer.Length + Head > PageBytes(in step);

    private int PageBytes(in Step step) => blockBytes > 0 ? blockBytes : step.Space.Work.PageBytes;

    private bool TryRentPage(in Step step) => !_page.IsEmpty || (blockBytes > 0 ? step.TryRentPart(blockBytes, out _page) : step.TryRentPage(out _page));

    /// <summary>
    /// Begins a chunk in <see cref="Buffer"/>, once the one before is in <paramref name="into"/> whole; false when a page is
    /// refused, which <paramref name="step"/> then waits for.
    /// </summary>
    internal bool TryBegin(in Step step, Spool into) => TryCopyAside(in step, into) && TryBegin(in step);

    /// <summary>Begins a chunk in <see cref="Buffer"/>, none lying aside; false when a page is refused.</summary>
    internal bool TryBegin(in Step step)
    {
        if (!TryRentPage(in step))
        {
            return false;
        }

        BeginAgain(in step);
        return true;
    }

    /// <summary>Forgets what was written of the chunk begun: it is written again, with other entries.</summary>
    internal void BeginAgain(in Step step) => Buffer.Begin(step.Space.ArrayOf(_page), Math.Min(_page.Length, _used + Head));

    /// <summary>
    /// The chunk begun holds <paramref name="entries"/> and is written: it goes to <paramref name="into"/> with its page, or lies
    /// aside until there are pages for it (<see cref="TryCopyAside"/>); its entries may go from now on. Its length.
    /// </summary>
    internal int End(in Step step, Spool into, int entries)
    {
        int length = Buffer.Length;
        Longest = Math.Max(Longest, length);
        if (Buffer.IsAside || _used + Head > _page.Length)
        {
            (_aside, _copied) = (entries, 0);
            Flush(in step, into);
            return length;
        }

        WriteHead(step.Span(_page)[_used..], length, entries);
        _used += Head + length;
        if (!fills)
        {
            Flush(in step, into);
        }

        return length;
    }

    /// <summary>
    /// The page goes to <paramref name="into"/>, if it holds anything; one less than half full as a block of its size, when there
    /// is room for one, the page left for the chunks to come.
    /// </summary>
    internal void Flush(in Step step, Spool into)
    {
        if (_used == 0)
        {
            return;
        }

        if (_used <= _page.Length / 2 && step.TryRentSpare(_used, out Block cut))
        {
            step.Span(_page)[.._used].CopyTo(step.Span(cut));
            into.Add(in step, ref cut, _used);
        }
        else
        {
            into.Add(in step, ref _page, _used);
        }

        _used = 0;
    }

    /// <summary>The last chunk is in <paramref name="into"/>, and nothing is held any more; false when a page is refused.</summary>
    internal bool TryFinish(in Step step, Spool into)
    {
        if (!TryCopyAside(in step, into))
        {
            return false;
        }

        Flush(in step, into);
        LetGo(in step);
        return true;
    }

    /// <summary>Lets go of the page, every chunk being in a queue.</summary>
    internal void LetGo(in Step step)
    {
        step.Return(ref _page);
        Buffer.Release();
    }

    internal static void WriteHead(Span<byte> at, int length, int entries)
    {
        MemoryMarshal.Write(at, length);
        MemoryMarshal.Write(at[sizeof(int)..], entries);
    }

    /// <summary>Copies the chunk aside, if there is one, to a page, or over as many as it takes; false when one is refused.</summary>
    internal bool TryCopyAside(in Step step, Spool into)
    {
        if (_aside == 0)
        {
            return true;
        }

        ReadOnlySpan<byte> chunk = Buffer.Chunk;
        bool stays = fills && !IsLarge(in step);
        do
        {
            if (!TryRentPage(in step))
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
            _used = head + copied;
            if (!stays)
            {
                Flush(in step, into);
            }
        }
        while (_copied < chunk.Length);

        _aside = 0;
        return true;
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

    // The page taken, where the next chunk begins in it, and the head of that chunk; no head read for no entry.
    private Block _page;
    private int _used;
    private int _at;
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

            Span<byte> page = step.Span(_page)[_at.._used];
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
            _copied += page.Length - head;
            LetPageGo(in step);
        }

        return _entries;
    }

    /// <summary>Whether another chunk lies in the page taken, once the last one is <see cref="Done"/>.</summary>
    internal bool HasPage => !_page.IsEmpty;

    private bool IsInPage => _copied == 0 && (long)_at + ChunkPager.Head + _length <= _used;

    private void LetPageGo(in Step step)
    {
        step.Return(ref _page);
        _at = 0;
    }

    /// <summary>The bytes of the chunk <see cref="TryRead"/> gave, until the step ends.</summary>
    internal ReadOnlySpan<byte> Chunk(in Step step) => IsInPage ? step.Span(_page).Slice(_at + ChunkPager.Head, _length) : step.Span(_whole);

    /// <summary>The chunk is read: the next one is read next.</summary>
    internal void Done(in Step step)
    {
        if (IsInPage)
        {
            _at += ChunkPager.Head + _length;
            if (_at == _used)
            {
                LetPageGo(in step);
            }
        }

        step.Return(ref _whole);
        Forget();
    }

    /// <summary>What was taken of the queue, and the reader is not done with, goes back to its front; false when a page is refused.</summary>
    internal bool TryPutBack(in Step step)
    {
        if (!_page.IsEmpty)
        {
            // The last page taken, after those a chunk was being put together from: what is left of it to read.
            if (_at > 0)
            {
                step.Span(_page)[_at.._used].CopyTo(step.Span(_page));
            }

            Run.PutBack(in step, ref _page, _used - _at);
            _at = 0;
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
