using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Scanning;

namespace Vorticity.Aggregating;

/// <summary>
/// Rows read again for groups the query holds until they are delivered, those they chose and the points of their growths:
/// the lanes that read them, and their working memory, given back once disposed.
/// </summary>
/// <remarks>
/// As many lanes as the budget has the room for, one that takes its turn otherwise: the groups cannot be written aside any
/// more, and are given back once their rows are read.
/// </remarks>
internal readonly struct Rereading : IDisposable
{
    private readonly QueryMemory? _memory;
    private readonly long _beside;

    private Rereading(QueryMemory? memory, int lanes, ScanSpec pass, long beside)
    {
        _memory = memory;
        _beside = beside;
        Pass = pass;
        Lanes = lanes;
    }

    /// <summary>The lanes that read.</summary>
    internal int Lanes { get; }

    /// <summary>The read, its blocks counted with the question's and its batches as many rows as the budget leaves its lanes.</summary>
    internal ScanSpec Pass { get; }

    /// <summary>
    /// The working memory of <paramref name="lanes"/> lanes at the most, one at the least, that read <paramref name="pass"/>, and
    /// the <paramref name="beside"/> bytes of what they read by, both in the one turn: taken apart, four questions that read
    /// their rows at once each held one and went past the budget for the other.
    /// </summary>
    internal static async ValueTask<Rereading> BeginAsync(QueryMemory? memory, int lanes, ScanSpec pass, long beside, CancellationToken cancellationToken)
    {
        if (memory is not null)
        {
            pass = AggregationEngine.Batched(pass, memory, lanes);
            int batchRows = pass.Options.BatchRows;
            bool admitted = memory.LineIsEmpty && AggregationEngine.TryAdmit(memory, ref lanes, batchRows);
            if (admitted && !memory.TryGrow(beside))
            {
                AggregationEngine.Dismiss(memory, lanes, batchRows);
                admitted = false;
            }

            if (admitted)
            {
                memory.Measure(beside);
            }
            else
            {
                lanes = 1;
                long bytes = AggregationEngine.Working(batchRows) + beside;
                await memory.TakeInTurnAsync(bytes, cancellationToken).ConfigureAwait(false);
                memory.Measure(bytes);
            }
        }

        return new Rereading(memory, lanes, pass, beside);
    }

    public void Dispose()
    {
        if (_memory is { } memory)
        {
            AggregationEngine.Dismiss(memory, Lanes, Pass.Options.BatchRows);
            memory.LetGo(_beside);
        }
    }
}
