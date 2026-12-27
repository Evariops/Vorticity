using System;
using Vorticity.Compute;
using Vorticity.Scanning;

namespace Vorticity.Arrays;

/// <summary>How much of the chunk being executed the scan reads (<see cref="ScanReach"/>).</summary>
internal enum ChunkShare : byte
{
    /// <summary>Much of it, or nothing says how much: what every range of the chunk reads is decoded whole, once for them all.</summary>
    Whole,

    /// <summary>A few of its rows, over several batches.</summary>
    Few,

    /// <summary>The rows of the batch in flight alone: nothing decoded for it serves another.</summary>
    Once,
}

/// <summary>
/// The rows of the file a scan reads, as known before it reads them: those of its plan, of its take and of the blocks its
/// pruning left live. A chunked reader asks it how much of a chunk the scan reads, by which the decoders weigh a child that
/// every range of a node reads whole, a dictionary's values or a run-end's, against the part of it the range reads.
/// </summary>
/// <remarks>
/// A trace of fifteen spans, found by its identifier, was read out of a few batches of some thirty columns: each column's
/// dictionary or runs were decoded for their whole chunk and kept for batches that never came.
/// </remarks>
internal sealed class ScanReach
{
    /// <summary>How many times the rows a scan reads of a chunk it holds, at least, for them to be a few.</summary>
    private const int FewRows = 8;

    /// <summary>The rows a take is counted in, the blocks its rows fall in: about what an encoding decodes to reach one, a FastLanes block.</summary>
    private const int TakenBlock = Decoders.Compressed.FastLanes.BlockSize;

    private RowRange _scanned;
    private RowSelection? _take;
    private bool _alone;
    private bool _whole = true;

    /// <summary>Whether the scan reads every row of its file, as far as this knows: no chunk is then asked about.</summary>
    internal bool IsWhole => _whole && KeptPerMille == Mille;

    /// <summary>How many rows of a thousand the pass in flight reads of those the scan reads: what a filter judged before it keeps, or all of them.</summary>
    internal int KeptPerMille { get; set; } = Mille;

    /// <summary>Every row of a thousand.</summary>
    internal const int Mille = 1_000;

    /// <summary>
    /// Tells the rows the scan reads: those <paramref name="scanned"/> of a file of <paramref name="rowCount"/>, and of them
    /// those of <paramref name="take"/> when there is one; or that it reads the batch in flight <paramref name="alone"/>, as
    /// far as can be told.
    /// </summary>
    internal void Set(RowRange scanned, RowSelection? take, bool pruned, long rowCount, bool alone)
    {
        _alone = alone;
        _scanned = scanned;
        _take = take;
        _whole = !alone && take is null && !pruned && scanned.Length >= rowCount;
    }

    /// <summary>Forgets the scan.</summary>
    internal void Clear()
    {
        _scanned = default;
        _take = null;
        _alone = false;
        _whole = true;
        KeptPerMille = Mille;
    }

    /// <summary>
    /// How much the scan reads of the chunk of rows <paramref name="chunk"/>, of which the batch in flight reads rows
    /// <paramref name="batch"/>, both the file's, <paramref name="live"/> its live blocks.
    /// </summary>
    internal ChunkShare Of(RowRange chunk, RowRange batch, BlockMask? live)
    {
        if (batch.Length >= chunk.Length)
        {
            return ChunkShare.Whole;
        }

        if (_alone)
        {
            return ChunkShare.Once;
        }

        RowRange scanned = chunk.Intersect(_scanned);
        if (!Reads(scanned, new RowRange(chunk.Start, batch.Start), live) && !Reads(scanned, new RowRange(batch.End, chunk.End), live))
        {
            return ChunkShare.Once;
        }

        long few = chunk.Length / FewRows;
        long read = _take is null
            ? Live(scanned, live) * KeptPerMille / Mille
            : (long)_take.BlocksIn(scanned, TakenBlock, (int)(few / TakenBlock) + 1) * TakenBlock;
        return read <= few ? ChunkShare.Few : ChunkShare.Whole;
    }

    /// <summary>Whether the scan reads a row of <paramref name="part"/>, a part of a chunk of which it scans <paramref name="scanned"/>.</summary>
    private bool Reads(RowRange scanned, RowRange part, BlockMask? live)
    {
        RowRange rows = scanned.Intersect(part);
        return !rows.IsEmpty && (live is null || live.AnyLive(rows)) && (_take is null || _take.CountIn(rows) > 0);
    }

    /// <summary>The rows of <paramref name="rows"/> in live blocks.</summary>
    private static long Live(RowRange rows, BlockMask? live)
    {
        if (live is null || rows.IsEmpty)
        {
            return rows.Length;
        }

        long read = 0;
        for (int block = live.NextLive((int)(rows.Start / live.BlockRows)); block < live.BlockCount && block * live.BlockRows < rows.End; block = live.NextLive(block + 1))
        {
            read += live.BlockRange(block).Intersect(rows).Length;
        }

        return read;
    }
}
