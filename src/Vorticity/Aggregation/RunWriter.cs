using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Execution;

namespace Vorticity.Aggregating;

/// <summary>
/// The entries of a run on their way to its file, a block of them at a time, a few sections or a part of a large one: each
/// block encoded by the lane that took it into a buffer of its own, then written to the file once those before it are.
/// </summary>
/// <remarks>
/// Encoding a table is four fifths of what writing it takes, its file a twentieth: one of thirteen million groups held its
/// lane for four seconds, while the questions its memory was for waited and fifteen cores had nothing to do.
/// </remarks>
internal sealed class RunWriter
{
    /// <summary>The fewest entries a section is cut in, each cut read back as a section's of its own.</summary>
    private const int LeastCut = 4_096;

    /// <summary>The entries from which more lanes than one encode them.</summary>
    private const int LeastBeside = 1 << 16;

    private readonly SpillFile _file;
    private readonly SpillSection _write;
    private readonly bool _heads;
    private readonly QueryMemory _memory;
    private readonly int _lanes;
    private readonly SpillBuffer _first;
    private readonly Block<long> _starts;
    private readonly Block<int> _counts;
    private readonly Lock _gate = new Lock();

    // The entries of the sections taken now, placed; the first section that has some no lane took, how many of its own are
    // taken, and where the next lies.
    private Block<int> _placed;
    private int _past;
    private int _section;
    private int _within;
    private int _at;

    // The entries a block holds, once the bytes of the first tell; the blocks taken, the next the file takes, and those that
    // wait for their turn.
    private int _block = 1;
    private int _taken;
    private int _turn;
    private Dictionary<int, TaskCompletionSource>? _waiting;
    private GrowingLanes? _crew;

    /// <param name="file">The file the run goes to.</param>
    /// <param name="write">Writes a section's entries: those of the places given.</param>
    /// <param name="heads">Whether each section's entries lie behind a head that counts them.</param>
    /// <param name="memory">The memory of the query.</param>
    /// <param name="lanes">The lanes that may encode at once.</param>
    /// <param name="first">The buffer of the caller's lane.</param>
    /// <param name="starts">Where each section begins in the file, filled here for those that hold entries.</param>
    /// <param name="counts">The entries of each section.</param>
    internal RunWriter(
        SpillFile file, SpillSection write, bool heads, QueryMemory memory, int lanes, SpillBuffer first, Block<long> starts, Block<int> counts)
    {
        _file = file;
        _write = write;
        _heads = heads;
        _memory = memory;
        _lanes = lanes;
        _first = first;
        _starts = starts;
        _counts = counts;
    }

    /// <summary>The entries of sections [<paramref name="first"/>, <paramref name="past"/>), which <paramref name="placed"/> holds section by section, written to the file.</summary>
    internal async ValueTask WriteAsync(int first, int past, int entries, Block<int> placed, CancellationToken cancellationToken)
    {
        _placed = placed;
        _section = first;
        _past = past;
        _within = 0;
        _at = 0;

        // The first block, alone: what its entries take says how many a page holds.
        if (_block == 1 && TryTake(out Piece piece))
        {
            Encode(in piece, _first);
            _block = Math.Max(1, (int)Math.Min(entries, (long)_first.Page * piece.Count / Math.Max(1, _first.Length)));
            await PutAsync(piece, _first, cancellationToken).ConfigureAwait(false);
        }

        int lanes = entries < LeastBeside || _file.Scope.Lanes is null ? 1 : LanesFor(entries);
        if (lanes == 1)
        {
            while (TryTake(out piece))
            {
                Encode(in piece, _first);
                await PutAsync(piece, _first, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        LaneBudget budget = _file.Scope.Lanes!;
        using CancellationTokenSource failed = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using GrowingLanes crew = _crew = new GrowingLanes(budget, lanes, number => EncodeAsync(number, failed), () => HasMore);
        _ = crew.Enter();
        await crew.BeginAsync().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await HeldLane.AwaitAsync(new ValueTask(crew.EndedAsync())).ConfigureAwait(false);
        _crew = null;
    }

    /// <summary>
    /// The lanes that encode at once at most: those the query has where the budget has room for a buffer each, else as many as
    /// their buffers take of a sixty-fourth of its share, which what gives memory back may take past it
    /// (<see cref="SpillBuffer.PageOf"/>).
    /// </summary>
    private int LanesFor(int entries)
    {
        long buffer = Math.Max(_first.Page, _first.Held);
        long most = _memory.HasRoom(_lanes * buffer) ? _lanes : Math.Max(1, _memory.Share / 64 / buffer);
        return (int)Math.Min(most, Math.Min(_lanes, ((entries - 1) / Math.Max(_block, 1)) + 1));
    }

    private bool HasMore
    {
        get
        {
            lock (_gate)
            {
                return _section < _past;
            }
        }
    }

    private async Task EncodeAsync(int number, CancellationTokenSource failed)
    {
        SpillBuffer buffer = number == 0 ? _first : SpillBuffer.Writing(_memory, _lanes);
        try
        {
            while (TryTake(out Piece piece))
            {
                _crew!.Grow();
                Encode(in piece, buffer);
                await HeldLane.AwaitAsync(new ValueTask(TurnAsync(piece.Number, failed.Token))).ConfigureAwait(false);
                await PutAsync(piece, buffer, failed.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Those that wait for the block that failed stop with it.
            await failed.CancelAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            if (number != 0)
            {
                buffer.Release();
            }
        }
    }

    /// <summary>The next entries no lane took: whole sections, or a part of one that holds more than a block; false when none is left.</summary>
    private bool TryTake(out Piece piece)
    {
        lock (_gate)
        {
            Skip();
            if (_section >= _past)
            {
                piece = default;
                return false;
            }

            int section = _section;
            int within = _within;
            int cut = Math.Max(_block, LeastCut);
            int count = 0;
            while (_section < _past)
            {
                int left = _counts[_section] - _within;
                if (count > 0 && count + left > _block)
                {
                    break;
                }

                // No cut leaves a quarter of one behind it.
                int taken = left <= cut + (cut / 4) ? left : cut;
                count += taken;
                _within += taken;
                if (taken < left)
                {
                    break;
                }

                Skip();
            }

            piece = new Piece(_taken++, section, within, _at, count);
            _at += count;
            return true;
        }
    }

    /// <summary>Under the gate: past the sections all taken, and those that hold nothing.</summary>
    private void Skip()
    {
        while (_section < _past && _within == _counts[_section])
        {
            _section++;
            _within = 0;
        }
    }

    /// <summary>The entries of <paramref name="piece"/> into <paramref name="buffer"/>, which holds nothing else, a head before each section's.</summary>
    private void Encode(in Piece piece, SpillBuffer buffer)
    {
        int within = piece.Within;
        int at = piece.At;
        int past = piece.At + piece.Count;
        for (int section = piece.Section; at < past; section++)
        {
            int held = Math.Min(_counts[section] - within, past - at);
            if (held > 0)
            {
                if (within == 0)
                {
                    _starts[section] = buffer.Length;
                }

                int head = _heads ? SectionHead.Begin(buffer, section, held) : 0;
                _write(_placed.AsSpan(at, held), buffer);
                if (_heads)
                {
                    SectionHead.End(buffer, head);
                }
            }

            at += held;
            within = 0;
        }
    }

    /// <summary>What <paramref name="buffer"/> holds of <paramref name="piece"/>, whose turn it is, at the end of the file; the next one's turn then.</summary>
    private async ValueTask PutAsync(Piece piece, SpillBuffer buffer, CancellationToken cancellationToken)
    {
        // Where its sections begin was told from the buffer's start.
        int left = piece.Count + piece.Within;
        for (int section = piece.Section; left > 0; section++)
        {
            if (_counts[section] > 0 && (section > piece.Section || piece.Within == 0))
            {
                _starts[section] += _file.Length;
            }

            left -= _counts[section];
        }

        await _file.AppendAsync(buffer.Written, cancellationToken).ConfigureAwait(false);
        buffer.Clear();
        TaskCompletionSource? next = null;
        lock (_gate)
        {
            _turn++;
            _waiting?.Remove(_turn, out next);
        }

        next?.TrySetResult();
    }

    /// <summary>Completes once every block before <paramref name="number"/> is in the file.</summary>
    private Task TurnAsync(int number, CancellationToken cancellationToken)
    {
        TaskCompletionSource turn;
        lock (_gate)
        {
            if (_turn == number)
            {
                return Task.CompletedTask;
            }

            turn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            (_waiting ??= [])[number] = turn;
        }

        return turn.Task.WaitAsync(cancellationToken);
    }

    /// <summary>A block: its place among them, its first section and how many of its entries others took, where its own lie, and how many.</summary>
    private readonly record struct Piece(int Number, int Section, int Within, int At, int Count);
}
