using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;

namespace Vorticity.Dataset;

/// <summary>Reads tree pages by reference.</summary>
/// <remarks>
/// An implementation must answer several reads in flight at once: a walk prefetches a window of
/// sibling pages in parallel.
/// </remarks>
internal interface IPageSource
{
    /// <summary>Reads one page and checks it against its reference.</summary>
    /// <exception cref="CommitFormatException">The page is not there or does not hash to its reference.</exception>
    ValueTask<ReadOnlyMemory<byte>> ReadPageAsync(PageReference reference, CancellationToken cancellationToken);

    /// <summary>The bytes of a page the source holds in hand, taken with no read and no wait: false when a read is needed.</summary>
    bool TryGetInHand(PageReference reference, out ReadOnlyMemory<byte> page);

    /// <summary>The stack the walks over the source's pages keep their steps in between them: the source outlives its walks.</summary>
    DatasetTree.WalkStack Walks { get; }
}

/// <summary>
/// Takes the pages a commit writes. Writing is synchronous where reading is not: a commit object is
/// assembled in memory, so writing a page keeps its bytes until then.
/// </summary>
internal interface IPageSink
{
    /// <summary>
    /// Writes one page and returns the reference that names it, whose offset the commit object
    /// rebases when it is laid out. The array is the sink's from then on: a page is 64 to 256 KiB, on the
    /// large object heap, made for this call.
    /// </summary>
    PageReference WritePage(byte[] page);
}

/// <summary>
/// A page source over pages already in memory, and the sink that fills it. Also serves the pages a
/// commit header inlines, which arrived with the header and cost no request.
/// </summary>
internal sealed class MemoryPageStore : IPageSource, IPageSink
{
    private readonly Dictionary<PageReference, ReadOnlyMemory<byte>> _pages = [];
    private readonly ulong _version;

    /// <summary>A store that attributes the pages written to it to the given version.</summary>
    public MemoryPageStore(ulong version = 1) => _version = version;

    /// <summary>The pages it holds.</summary>
    public int Count => _pages.Count;

    /// <summary>The bytes it holds.</summary>
    public long Bytes
    {
        get
        {
            long total = 0;
            foreach (ReadOnlyMemory<byte> page in _pages.Values)
            {
                total += page.Length;
            }

            return total;
        }
    }

    /// <summary>How many pages were read through <see cref="ReadPageAsync"/>.</summary>
    public long Reads => Atomic.Read(ref _reads);

    private long _reads;

    /// <summary>Forgets the read count, not the pages.</summary>
    public void ResetReads() => Atomic.Exchange(ref _reads, 0);

    /// <inheritdoc/>
    public PageReference WritePage(byte[] page)
    {
        PageReference reference = new PageReference(
            _version, _pages.Count == 0 ? 0 : Bytes, page.Length, System.IO.Hashing.XxHash128.HashToUInt128(page));
        _pages[reference] = page;
        return reference;
    }

    /// <inheritdoc/>
    /// <remarks>None: a read of this store is counted (<see cref="Reads"/>), which a page taken in hand would not be.</remarks>
    public bool TryGetInHand(PageReference reference, out ReadOnlyMemory<byte> page)
    {
        page = default;
        return false;
    }

    /// <inheritdoc/>
    public DatasetTree.WalkStack Walks { get; } = new DatasetTree.WalkStack();

    /// <inheritdoc/>
    public ValueTask<ReadOnlyMemory<byte>> ReadPageAsync(
        PageReference reference, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!_pages.TryGetValue(reference, out ReadOnlyMemory<byte> page))
        {
            throw new CommitFormatException($"No page at {reference}.");
        }

        Atomic.Increment(ref _reads);
        return new ValueTask<ReadOnlyMemory<byte>>(page);
    }
}
