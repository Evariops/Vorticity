using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Scanning;

namespace Vorticity;

/// <summary>
/// The batches of a scan the writer writes, kept until the chunks compressed from their buffers are: the scan goes on, and
/// the next batches go through, meanwhile.
/// </summary>
public sealed partial class VortexFileWriter
{
    // The batch the write under way takes its rows of, kept past it; null for rows whose caller takes its buffers back as
    // the write returns, which the chunks in emission then end before.
    private LentBatch? _lent;

    /// <summary>The batches of scans the writer kept past the write of their rows (<see cref="LentBatches"/>).</summary>
    internal int BatchesKept { get; private set; }

    /// <summary>
    /// A batch the writer keeps, with the arena its rows were laid out in for the file, until the last of what reads them
    /// lets it go: the write that takes its rows, and the transit contexts over its buffers that emissions share
    /// (<see cref="SharedRows"/>).
    /// </summary>
    private sealed class LentBatch(LentBatches owner, CanonicalArena arena)
    {
        private int _holds;

        internal CanonicalArena Arena => arena;

        /// <summary>The scan that lent the batch, a member's of a union say, whichever it reads now.</summary>
        internal BatchAsyncEnumerator? Scan { get; private set; }

        internal RecordBatch? Batch { get; private set; }

        /// <summary>Takes <paramref name="batch"/> of <paramref name="scan"/>, held once.</summary>
        internal void Bind(BatchAsyncEnumerator? scan, RecordBatch? batch)
        {
            Scan = scan;
            Batch = batch;
            _holds = 1;
        }

        internal void Hold() => Interlocked.Increment(ref _holds);

        internal void Release()
        {
            if (Interlocked.Decrement(ref _holds) == 0)
            {
                owner.Done(this);
            }
        }
    }

    /// <summary>
    /// The batches of one scan the writer writes. The scan hands each over (<see cref="BatchHandover"/>), and takes it back
    /// on the writer's flow, between two of its steps, once nothing reads it; every batch is back before the write of the
    /// scan returns, whose caller may then close what the scan read.
    /// </summary>
    /// <remarks>
    /// A batch lent for the length of a call had the call wait for the chunks its rows ended, whatever the lanes: a scan
    /// whose batches make a chunk each, as those of a file of texts do, was written one chunk after another, two million
    /// texts in 600 ms on four lanes as on one (2026-12-23).
    /// </remarks>
    private sealed class LentBatches(VortexFileWriter writer)
    {
        // Free for the next batches; and those nothing reads any more, which the thread that let the last hold go leaves.
        private readonly Stack<LentBatch> _spare = [];
        private readonly List<LentBatch> _done = [];
        private CanonicalArena? _scratch;

        internal BatchHandover Handover { get; } = new BatchHandover();

        /// <summary>
        /// Keeps <paramref name="batch"/>, the scan's current one, for the write of its rows and the emissions that read
        /// them; a scan that does not hand it over, a query's result, has it back as the write returns.
        /// </summary>
        internal void Take(RecordBatch batch)
        {
            GiveBack();
            if (!Handover.TryTake(batch, out _, out RecordBatch? taken))
            {
                return;
            }

            if (!_spare.TryPop(out LentBatch? lent))
            {
                lent = new LentBatch(this, new CanonicalArena(64, writer.Account));
            }

            lent.Bind(Handover.Scan, taken);
            writer.BatchesKept++;
            writer._lent = lent;
            _scratch = writer._scratch;
            writer._scratch = lent.Arena;
        }

        /// <summary>Ends the write of the current batch's rows: what is left to read them holds it.</summary>
        internal void Written()
        {
            if (writer._lent is { } lent)
            {
                writer._lent = null;
                writer._scratch = _scratch;
                _scratch = null;
                lent.Release();
            }
        }

        /// <summary>Leaves <paramref name="lent"/>, which nothing reads any more, for the writer's flow to give back.</summary>
        internal void Done(LentBatch lent)
        {
            lock (_done)
            {
                _done.Add(lent);
            }
        }

        /// <summary>Ends the chunks in emission, none written before its place, and gives every batch back.</summary>
        internal async ValueTask EndAsync()
        {
            try
            {
                await writer.EmissionsEndAsync().ConfigureAwait(false);
            }
            catch
            {
                await writer.SettleAsync().ConfigureAwait(false);
                writer._givenUp = true;
                throw;
            }
            finally
            {
                GiveBack();
            }
        }

        private void GiveBack()
        {
            lock (_done)
            {
                foreach (LentBatch lent in _done)
                {
                    lent.Arena.Reset();
                    lent.Scan!.TakeBack(lent.Batch!);
                    lent.Bind(null, null);
                    _spare.Push(lent);
                }

                _done.Clear();
            }
        }
    }

    /// <summary>What keeps the batches of a scan written on more than one lane; null on one, where each chunk is compressed as it leaves.</summary>
    private LentBatches? KeepsBatches() => _lanes > 1 && _blocksExactly && !ProbesWatch ? new LentBatches(this) : null;
}
