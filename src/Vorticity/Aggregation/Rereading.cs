using System;
using System.Threading;
using System.Threading.Tasks;

namespace Vorticity.Aggregating;

/// <summary>
/// Rows read again for groups the query holds until they are delivered, those they chose and the points of their growths:
/// the lanes that read them, and their working memory, given back once disposed.
/// </summary>
/// <remarks>
/// As many lanes as the budget has the room for, one that takes its turn otherwise. What that one then takes is counted
/// whatever the budget has left (<see cref="QueryMemory.Delivers"/>): the groups cannot be written aside any more, and are
/// given back once their rows are read. Refused a block of 64 KiB, the query failed with its groups merged.
/// </remarks>
internal readonly struct Rereading : IDisposable
{
    private readonly QueryMemory? _memory;
    private readonly QueryMemory.Delivery _counted;
    private readonly int _batchRows;

    private Rereading(QueryMemory? memory, int lanes, int batchRows)
    {
        _memory = memory;
        _counted = memory?.Delivers() ?? default;
        _batchRows = batchRows;
        Lanes = lanes;
    }

    /// <summary>The lanes that read.</summary>
    internal int Lanes { get; }

    /// <summary>The working memory of <paramref name="lanes"/> lanes at the most, one at the least, their batches of <paramref name="batchRows"/> rows.</summary>
    internal static async ValueTask<Rereading> BeginAsync(QueryMemory? memory, int lanes, int batchRows, CancellationToken cancellationToken)
    {
        if (memory is not null && !(memory.LineIsEmpty && AggregationEngine.TryAdmit(memory, ref lanes, batchRows)))
        {
            lanes = 1;
            long bytes = AggregationEngine.Working(batchRows);
            await memory.TakeInTurnAsync(bytes, cancellationToken).ConfigureAwait(false);
            memory.Measure(bytes);
        }

        return new Rereading(memory, lanes, batchRows);
    }

    public void Dispose()
    {
        _counted.Dispose();
        if (_memory is { } memory)
        {
            AggregationEngine.Dismiss(memory, Lanes, _batchRows);
        }
    }
}
