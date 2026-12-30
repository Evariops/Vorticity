using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Aggregating;

/// <summary>
/// A stretch of the hashes a run's values lie by, by their top 32 bits: a power of two of them, from a multiple of it. Whole
/// sections of the runs (<see cref="SpillRun.Sections"/>), or a part of one, whose values are read with the section's others
/// and kept apart from them.
/// </summary>
internal readonly record struct HashSpan(long First, long Width)
{
    private const int Bits = 32;

    // The hashes of a section, by their top bits.
    private const long Section = 1L << (Bits - SpillRun.SectionBits);

    /// <summary>The hashes of sections [<paramref name="first"/>, <paramref name="past"/>), a power of two of them.</summary>
    internal static HashSpan Of(int first, int past) => new HashSpan(first * Section, (past - first) * Section);

    /// <summary>The sections that hold them.</summary>
    internal (int First, int Past) Sections => ((int)(First / Section), (int)((First + Width + Section - 1) / Section));

    /// <summary>Whether the sections that hold them hold others.</summary>
    internal bool Partial => Width < Section;

    /// <summary>The top bits they share.</summary>
    internal int Shared => Bits - BitOperations.Log2((ulong)Width);

    /// <summary>The first past them.</summary>
    internal long Past => First + Width;

    /// <summary>Their first half.</summary>
    internal HashSpan Half => this with { Width = Width / 2 };

    /// <summary>Whether twice as many from the same first are a stretch too, others behind them: never past the end of the one they were halved from.</summary>
    internal bool Doubles => First > 0 && (First & ((2 * Width) - 1)) == 0;

    /// <summary>Twice as many, from the same first.</summary>
    internal HashSpan Double => this with { Width = 2 * Width };

    /// <summary>As many, past them.</summary>
    internal HashSpan Next => this with { First = Past };

    internal bool Holds(ulong hash)
    {
        long at = (long)(hash >> (64 - Bits)) - First;
        return at >= 0 && at < Width;
    }
}

/// <summary>The values of a stretch of hashes read back from the runs that hold them, each once.</summary>
internal abstract class ReadValues
{
    /// <summary>The values met.</summary>
    internal abstract long Count { get; }

    /// <summary>
    /// Adds the values at the head of <paramref name="bytes"/>, those whose hash <paramref name="span"/> holds when
    /// <paramref name="others"/> lie among them; the bytes of the values that lie whole there.
    /// </summary>
    internal abstract int Add(ReadOnlySpan<byte> bytes, HashSpan span, bool others);

    /// <summary>The values let go, their blocks back to their account.</summary>
    internal abstract void Release();
}

/// <summary>What makes the set of the values of <paramref name="span"/>, between <paramref name="least"/> and <paramref name="most"/> of them, growing under <paramref name="account"/>.</summary>
internal delegate ReadValues MakeValues(TableArrays account, HashSpan span, int least, int most);

/// <summary>
/// The values a distinct count over the whole scan wrote to the scratch, read back a stretch of their hashes at a time and
/// counted: a value lies in one stretch, whichever runs hold it.
/// </summary>
internal static class ValueRuns
{
    /// <summary>
    /// The distinct values of <paramref name="runs"/>, by parts of their hashes: as many as make one weigh a quarter of the
    /// room the budget leaves at most, as many at once as half that room holds.
    /// </summary>
    /// <param name="runs">The runs of every lane.</param>
    /// <param name="bytesOf">The bytes a set holds of so many values, of so many bytes in the runs.</param>
    /// <param name="make">What makes a part's set.</param>
    /// <param name="spread">The lanes that read.</param>
    /// <param name="memory">The query's memory.</param>
    /// <param name="cancellationToken">Stops the reads.</param>
    internal static async Task<long> CountAsync(
        List<SpillRun> runs, Func<long, long, long> bytesOf, MakeValues make, Execution.Spread spread, QueryMemory memory, CancellationToken cancellationToken)
    {
        long entries = 0;
        long bytes = 0;
        foreach (SpillRun run in runs)
        {
            entries += run.Entries;
            bytes += run.Bytes;
        }

        long room = Math.Max(memory.Ceiling / 16, memory.Ceiling - memory.Held);
        int bits = 1;
        while (bits < SpillRun.SectionBits && bytesOf(entries >> bits, bytes >> bits) > room / 4)
        {
            bits++;
        }

        int parts = 1 << bits;
        int degree = spread.Degree;
        long share = bytesOf(entries >> bits, bytes >> bits) + SpillBuffer.PageOf(memory, degree);
        int workers = (int)Math.Clamp(room / 2 / Math.Max(1, share), 1, Math.Max(1, degree));
        long[] counts = new long[parts];
        await SideBySide.RunAsync(
            parts,
            async (part, token) =>
            {
                (int first, int past) = SpillRun.Of(part, bits);
                counts[part] = await CountAsync(runs, HashSpan.Of(first, past), make, memory, degree, token).ConfigureAwait(false);
            },
            spread with { Degree = workers },
            cancellationToken).ConfigureAwait(false);

        long count = 0;
        foreach (long part in counts)
        {
            count += part;
        }

        return count;
    }

    /// <summary>
    /// The distinct values of <paramref name="all"/> in every one of <paramref name="runs"/>: in one set when the budget holds
    /// it. Refused a block, it gives back what it took and waits for that much and the block; once nothing else goes on that
    /// would make the room, half as many hashes at a time, a part of a section's when a section's are too many, each read
    /// again for the values it keeps. As many again at a time once the room is back.
    /// </summary>
    /// <remarks>
    /// A set refused at a sixteenth of the budget goes past it in its turn rather than in halves: others hold the rest, and
    /// halves would read the same sections over and over to give back next to nothing.
    /// </remarks>
    private static async ValueTask<long> CountAsync(List<SpillRun> runs, HashSpan all, MakeValues make, QueryMemory memory, int degree, CancellationToken cancellationToken)
    {
        using MemoryStep step = memory.Step();
        long little = memory.Ceiling / 16;
        long count = 0;
        bool past = false;
        HashSpan span = all;
        while (true)
        {
            TableArrays account = TableArrays.OfStep(memory, step);
            account.Overdraws = past;
            SpillBuffer buffer = SpillBuffer.Reading(memory, degree);
            ReadValues? values = null;
            long held = 0;
            long asked = 0;
            try
            {
                (int least, int most) = Bounds(runs, span);
                values = make(account, span, least, most);
                foreach (SpillRun run in runs)
                {
                    await ReadAsync(run, span, values, buffer, cancellationToken).ConfigureAwait(false);
                }

                count += values.Count;
                held = account.Out;
            }
            catch (VortexMemoryException refused) when (refused.Asked > 0)
            {
                held = account.Out;
                asked = refused.Asked;
            }
            finally
            {
                values?.Release();
                account.LetGo();
                buffer.Release();
            }

            if (asked == 0)
            {
                if (span.Past == all.Past)
                {
                    return count;
                }

                span = span.Next;
                if (span.Doubles && memory.CanGrow(3 * held))
                {
                    span = span.Double;
                }

                continue;
            }

            step.Refused(held, asked);
            if (step.Asked <= little || span.Width == 1)
            {
                past = !await step.HoldAsync(step.Asked, cancellationToken).ConfigureAwait(false);
            }
            else if (!await step.RoomAsync(step.Asked, cancellationToken).ConfigureAwait(false))
            {
                span = span.Half;
                step.Smaller();
            }
        }
    }

    /// <summary>
    /// The least and the most distinct values <paramref name="runs"/> hold of <paramref name="span"/>: those of the run that
    /// holds the most of them, each once there, and those of every run together; of a part of a section, its share of them.
    /// </summary>
    private static (int Least, int Most) Bounds(List<SpillRun> runs, HashSpan span)
    {
        (int first, int past) = span.Sections;
        long least = 0;
        long most = 0;
        foreach (SpillRun run in runs)
        {
            long entries = run.EntriesOf(first, past);
            least = Math.Max(least, entries);
            most += entries;
        }

        int part = span.Partial ? span.Shared - SpillRun.SectionBits : 0;
        return ((int)Math.Min(least >> part, int.MaxValue / 4), (int)Math.Min(most >> part, int.MaxValue / 4));
    }

    /// <summary>The values <paramref name="run"/> holds of <paramref name="span"/> added to <paramref name="values"/>, a page at a time, more for a value longer than one.</summary>
    private static async ValueTask ReadAsync(SpillRun run, HashSpan span, ReadValues values, SpillBuffer buffer, CancellationToken cancellationToken)
    {
        (int first, int past) = span.Sections;
        (int place, int last) = run.Places.Of(first, past);
        long offset = run.Places[place];
        long end = run.Places[last];
        bool others = span.Partial || !run.Places.Holds(first, past);
        int length = buffer.Page;
        while (offset < end)
        {
            int read = (int)Math.Min(length, end - offset);
            await run.File.ReadAsync(offset, buffer.Ensure(read), cancellationToken).ConfigureAwait(false);
            int taken = values.Add(buffer.Span(read), span, others);
            if (taken > 0)
            {
                offset += taken;
                length = buffer.Page;
            }
            else if (read < length)
            {
                throw new InvalidDataException("A run of a spill ends in the middle of a value.");
            }
            else
            {
                length = checked(2 * length);
            }
        }
    }
}
