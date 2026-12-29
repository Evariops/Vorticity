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
/// As many lanes as the budget has the room for, one that takes its turn otherwise. What that one then takes is counted
/// whatever the budget has left (<see cref="QueryMemory.Delivers"/>): the groups cannot be written aside any more, and are
/// given back once their rows are read. Refused a block of 64 KiB, the query failed with its groups merged.
/// </remarks>
internal readonly struct Rereading : IDisposable
{
    private readonly QueryMemory? _memory;
    private readonly QueryMemory.Delivery _counted;

    private Rereading(QueryMemory? memory, int lanes, ScanSpec pass)
    {
        _memory = memory;
        _counted = memory?.Delivers() ?? default;
        Pass = pass;
        Lanes = lanes;
    }

    /// <summary>The lanes that read.</summary>
    internal int Lanes { get; }

    /// <summary>The read, its blocks counted with the question's and its batches as many rows as the budget leaves its lanes.</summary>
    internal ScanSpec Pass { get; }

    /// <summary>The working memory of <paramref name="lanes"/> lanes at the most, one at the least, that read <paramref name="pass"/>.</summary>
    internal static async ValueTask<Rereading> BeginAsync(QueryMemory? memory, int lanes, ScanSpec pass, CancellationToken cancellationToken)
    {
        if (memory is not null)
        {
            pass = AggregationEngine.Batched(pass, memory, lanes);
            int batchRows = pass.Options.BatchRows;
            if (!(memory.LineIsEmpty && AggregationEngine.TryAdmit(memory, ref lanes, batchRows)))
            {
                lanes = 1;
                long bytes = AggregationEngine.Working(batchRows);
                await memory.TakeInTurnAsync(bytes, cancellationToken).ConfigureAwait(false);
                memory.Measure(bytes);
            }
        }

        return new Rereading(memory, lanes, pass);
    }

    public void Dispose()
    {
        _counted.Dispose();
        if (_memory is { } memory)
        {
            AggregationEngine.Dismiss(memory, Lanes, Pass.Options.BatchRows);
        }
    }
}
