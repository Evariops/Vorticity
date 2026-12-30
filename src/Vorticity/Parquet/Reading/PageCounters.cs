using System.Threading;
using Vorticity.Execution;

namespace Vorticity.Parquet.Reading;

/// <summary>
/// What the scans of a file did to its pages, counted for the gates of the performance contract: the
/// data pages and dictionary pages decoded, the pages decompressed, and the batches copied out of the
/// pages they span rather than sliced from one in place.
/// </summary>
internal sealed class PageCounters
{
    private long _pages;
    private long _dictionaries;
    private long _decompressions;
    private long _gathers;
    private long _ahead;
    private long _viewsAhead;
    private long _piped;
    private long _awaited;
    private long _redone;
    private long _ruledOut;

    /// <summary>Data pages decoded: their levels and values made into the page's slots.</summary>
    internal long Pages => Atomic.Read(ref _pages);

    /// <summary>Dictionary pages decoded, to prune or to read.</summary>
    internal long Dictionaries => Atomic.Read(ref _dictionaries);

    /// <summary>Pages decompressed, dictionary pages among them.</summary>
    internal long Decompressions => Atomic.Read(ref _decompressions);

    /// <summary>Batches whose values were copied out of the pages they span: any other batch is one page's slots, in place.</summary>
    internal long Gathers => Atomic.Read(ref _gathers);

    /// <summary>
    /// Data pages a column of the scan took a lane to decompress while the pages before them are read,
    /// whichever thread then decompresses them: the lane, or the column when it comes to the page first.
    /// </summary>
    internal long Ahead => Atomic.Read(ref _ahead);

    /// <summary>Data pages whose byte arrays the lane that decompressed them cut into views, which the read then took as they were.</summary>
    internal long ViewsAhead => Atomic.Read(ref _viewsAhead);

    /// <summary>Batches the scan read whose fields decoded ahead of it, a field at a time.</summary>
    internal long Piped => Atomic.Read(ref _piped);

    /// <summary>Pages decompressing ahead that the scan awaited, their lane at work on them, before the read that took them.</summary>
    internal long Awaited => Atomic.Read(ref _awaited);

    /// <summary>
    /// Pages decompressing ahead that a read met while their lane was at work on them, past the one it awaits: decompressed
    /// again where they were read, the lane's work given up.
    /// </summary>
    internal long Redone => Atomic.Read(ref _redone);

    /// <summary>
    /// Batches a scan read the filter's fields of alone, none of whose rows it kept: the other fields stepped over them, but
    /// where the fields decoded side by side before the filter was judged.
    /// </summary>
    internal long RuledOut => Atomic.Read(ref _ruledOut);

    internal void AddPage() => Atomic.Increment(ref _pages);

    internal void AddDictionary() => Atomic.Increment(ref _dictionaries);

    internal void AddDecompression() => Atomic.Increment(ref _decompressions);

    internal void AddGather() => Atomic.Increment(ref _gathers);

    internal void AddAhead() => Atomic.Increment(ref _ahead);

    internal void AddViewsAhead() => Atomic.Increment(ref _viewsAhead);

    internal void AddPiped() => Atomic.Increment(ref _piped);

    internal void AddAwaited() => Atomic.Increment(ref _awaited);

    internal void AddRedone() => Atomic.Increment(ref _redone);

    internal void AddRuledOut() => Atomic.Increment(ref _ruledOut);

    /// <summary>Starts every count again from zero.</summary>
    internal void Reset()
    {
        Atomic.Exchange(ref _pages, 0);
        Atomic.Exchange(ref _dictionaries, 0);
        Atomic.Exchange(ref _decompressions, 0);
        Atomic.Exchange(ref _gathers, 0);
        Atomic.Exchange(ref _ahead, 0);
        Atomic.Exchange(ref _viewsAhead, 0);
        Atomic.Exchange(ref _piped, 0);
        Atomic.Exchange(ref _awaited, 0);
        Atomic.Exchange(ref _redone, 0);
        Atomic.Exchange(ref _ruledOut, 0);
    }
}
