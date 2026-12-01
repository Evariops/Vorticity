using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Vorticity.Buffers;
using Vorticity.Serialization.Schemas;

namespace Vorticity.IO;

/// <summary>A file read at offsets, as an <see cref="IoBatch"/> reads it.</summary>
internal interface IPositionalReader
{
    /// <summary>
    /// The system's asynchronous read into <paramref name="destination"/> from <paramref name="offset"/>: the bytes read,
    /// fewer than asked at the end of the file. The memory stays the caller's, and must stay valid, until the read ends.
    /// </summary>
    System.Threading.Tasks.ValueTask<int> ReadAsync(Memory<byte> destination, long offset, System.Threading.CancellationToken cancellationToken);

    /// <summary>
    /// Reads into <paramref name="destination"/> from <paramref name="offset"/> what the system serves without waiting for
    /// the device, on the caller's thread: the bytes read, as few as none; -1 where the platform cannot tell.
    /// </summary>
    int TryReadWithoutWaiting(Span<byte> destination, long offset);
}

/// <summary>
/// The reads of a batch of segments planned as coalesced runs: the pending slots sorted by offset,
/// each run read into one block and its segments published as views into it, or copied out of it
/// when the run is mostly gaps. Shared by the sources that read a file positionally.
/// </summary>
/// <remarks>
/// <para>
/// <b>How a coalesced run is delivered.</b> One 64-byte-aligned pooled block is taken per run,
/// the run is read into it with a single positional read, and every segment in the run is
/// published as a <em>view</em> into that buffer, with no per-segment copy. The alternative, a
/// vectored read scattering into one buffer per segment plus throwaways for the gaps, transfers
/// the same bytes off the disk and would additionally need a <see cref="Memory{T}"/> (and so a
/// <see cref="MemoryManager{T}"/>) per scatter entry. The run buffer is the cheaper shape with the
/// same zero-copy result.
/// </para>
/// <para>
/// <b>Why the run buffer is safe to slice.</b> Its base is 64-aligned and its start is the run's
/// start rounded down to 64, so a segment at file offset <c>o</c> lands at buffer offset
/// <c>o - start</c>, which keeps every factor of two up to 64 that <c>o</c> had.
/// </para>
/// </remarks>
internal static class CoalescedReads
{
    /// <summary>
    /// A run at or below this size is always published by slicing, however sparse it is: holding
    /// 64 KiB is never worth a copy.
    /// </summary>
    private const int AlwaysSliceRunBytes = 64 * 1024;

    /// <summary>Collects the slots that still need bytes, keyed by offset for the sort.</summary>
    internal static int CollectPending(SegmentRequestSet requests, Span<int> order, Span<ulong> keys)
    {
        int pending = 0;

        for (int slot = 0; slot < requests.Count; slot++)
        {
            if (requests.IsFilled(slot))
            {
                continue;
            }

            order[pending] = slot;
            keys[pending] = requests.GetSpec(slot).Offset;
            pending++;
        }

        return pending;
    }

    /// <summary>Sorts the pending specs by offset and plans the coalesced reads.</summary>
    internal static int PlanRuns(
        SegmentRequestSet requests,
        Span<int> order,
        Span<ulong> keys,
        Span<SegmentSpec> sorted,
        Span<CoalescedRun> runs,
        int pending,
        long fileLength,
        SegmentReadOptions options)
    {
        // In-place introsort over the (offset, slot) pairs: no allocation, and it is what lets the
        // coalescer assume a sorted list.
        keys[..pending].Sort(order[..pending]);

        for (int i = 0; i < pending; i++)
        {
            sorted[i] = requests.GetSpec(order[i]);

            // Fail before any I/O: a spec that escapes the file must not cause a partial read that
            // then has to be unwound.
            SegmentIo.ValidateSpec(in sorted[i], out long offset, out int length);
            SegmentIo.CheckInFile(offset, length, fileLength);
        }

        return SegmentCoalescer.Plan(sorted[..pending], runs[..pending], options);
    }

    /// <summary>
    /// Publishes the segments of a run read into <paramref name="block"/>: as views into it, or
    /// copied into buffers of their own when the run is mostly gaps.
    /// </summary>
    /// <returns>Whether the segments were published as views.</returns>
    internal static bool Publish(
        SegmentRequestSet requests,
        BlockOwner block,
        in CoalescedRun run,
        ReadOnlySpan<SegmentSpec> sorted,
        ReadOnlySpan<int> order,
        SegmentReadOptions options)
    {
        if (ShouldSlice(in run, sorted))
        {
            PublishRun(requests, block, in run, sorted, order);
            return true;
        }

        PublishRunByCopy(requests, block, in run, sorted, order, options);
        return false;
    }

    /// <summary>
    /// A block of at least <paramref name="length"/> bytes of the pool, counted for <paramref name="account"/>: the scan whose
    /// batch reads it, or the memory a file keeps for its own reads.
    /// </summary>
    /// <remarks>
    /// A block past the read options' ceiling was once a pinned array of its own, of its exact length and counted in no
    /// account: arrays of every size, made and dropped read after read, left holes in the pinned heap that no other
    /// allocation could fill. It is a piece of a slab now, or past the pool's classes an array as long as its region.
    /// </remarks>
    internal static BlockOwner RentBlock(int length, MemoryAccount account) =>
        account.Rent(length, VortexLimits.MaxAlignment);

    /// <summary>
    /// Whether a run's segments should be published as views into its buffer, or copied out.
    /// </summary>
    /// <remarks>
    /// A view keeps the <em>whole</em> run buffer alive for as long as the batch holds any segment
    /// of it. That is free when the run is mostly useful bytes, and ruinous when it is not: runs
    /// are disjoint, so a split of one-byte segments spread just under
    /// <see cref="SegmentReadOptions.CoalesceGapBytes"/> apart would pin a run buffer for every
    /// gap it bridged and end up holding the whole file to deliver a few hundred bytes. Below
    /// half-useful the segments are copied into their own pooled buffers instead and the run
    /// buffer goes straight back: the same outcome a vectored scatter would give, reached with
    /// one memcpy instead of a scatter list.
    /// </remarks>
    private static bool ShouldSlice(in CoalescedRun run, ReadOnlySpan<SegmentSpec> sorted)
    {
        if (run.Length <= AlwaysSliceRunBytes)
        {
            return true;
        }

        long useful = 0;
        for (int k = run.FirstIndex; k < run.FirstIndex + run.Count; k++)
        {
            useful += sorted[k].Length;
        }

        return useful * 2 >= run.Length;
    }

    /// <summary>Copies each segment of a sparse run into its own buffer, freeing the run buffer.</summary>
    private static void PublishRunByCopy(
        SegmentRequestSet requests,
        BlockOwner block,
        in CoalescedRun run,
        ReadOnlySpan<SegmentSpec> sorted,
        ReadOnlySpan<int> order,
        SegmentReadOptions options)
    {
        ReadOnlySpan<byte> bytes = block.Buffer.Span;

        for (int k = run.FirstIndex; k < run.FirstIndex + run.Count; k++)
        {
            SegmentSpec spec = sorted[k];
            long relative = (long)spec.Offset - run.Start;

            if (relative < 0 || relative + spec.Length > bytes.Length)
            {
                ThrowRunWindow(spec.Offset, spec.Length, run.Start, run.Length);
            }

            int length = (int)spec.Length;
            BlockOwner owner = RentBlock(length, requests.Account);

            try
            {
                bytes.Slice((int)relative, length).CopyTo(owner.WritableSpan);

                // Published with the segment's own declared exponent rather than the block's 64,
                // so the two publish paths describe an identical buffer.
                requests.SetSharedResult(
                    order[k],
                    owner,
                    VortexBuffer.FromPinned(owner.Buffer.Span, spec.AlignmentExponent));
            }
            finally
            {
                // SetSharedResult retained; this gives back the reference Rent handed us, leaving
                // the slot as the single owner.
                owner.Release();
            }
        }
    }

    /// <summary>Publishes every segment of a completed run as a zero-copy view into its block.</summary>
    private static void PublishRun(
        SegmentRequestSet requests,
        BlockOwner block,
        in CoalescedRun run,
        ReadOnlySpan<SegmentSpec> sorted,
        ReadOnlySpan<int> order)
    {
        ReadOnlySpan<byte> bytes = block.Buffer.Span;

        for (int k = run.FirstIndex; k < run.FirstIndex + run.Count; k++)
        {
            SegmentSpec spec = sorted[k];
            long relative = (long)spec.Offset - run.Start;

            // Both bounds were established by the planner; re-derived here because this is where
            // the pointer is formed.
            if (relative < 0 || relative + spec.Length > bytes.Length)
            {
                ThrowRunWindow(spec.Offset, spec.Length, run.Start, run.Length);
            }

            // FromPinned over a block already pinned: nothing more is pinned, and the segment keeps its own
            // declared exponent instead of inheriting the block's 64.
            VortexBuffer view = VortexBuffer.FromPinned(
                bytes.Slice((int)relative, (int)spec.Length), spec.AlignmentExponent);

            requests.SetSharedResult(order[k], block, view);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [DoesNotReturn]
    private static void ThrowRunWindow(ulong offset, uint length, long runStart, int runLength) =>
        throw new VortexFormatException(
            $"Segment [{offset}, {offset + length}) does not lie inside the coalesced run " +
            $"[{runStart}, {runStart + runLength}).");
}
