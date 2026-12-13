// What await foreach walks over an aggregation or a projection: a value at a time, a batch read at each await, and no
// value outside a step that returned true.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class ValueEnumeratorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// The values of a group by come one a step, each read between a step that returned true and the next; before the first
    /// step and after the last, there is no value, and reading one says so rather than give an index's failure or the last
    /// value again.
    /// </summary>
    [Fact]
    public async Task CurrentHoldsAValueOnlyBetweenTwoSteps()
    {
        await using VortexFile file = await FileAsync();
        Vorticity.Aggregation<long> sums = file.Scan<Row>().GroupBy(r => r.Key).OrderBy(g => g.Key).Select(g => g.Sum(r => r.Value));
        ValueEnumerator<long> values = sums.GetAsyncEnumerator(Ct);
        await using (values)
        {
            Assert.Throws<InvalidOperationException>(() => values.Current);
            List<long> read = [];
            while (await values.MoveNextAsync())
            {
                read.Add(values.Current);
            }

            Assert.Equal(Expected(), read);
            Assert.Throws<InvalidOperationException>(() => values.Current);
            Assert.False(await values.MoveNextAsync());
        }
    }

    /// <summary>The same values as a list, read a batch at a time.</summary>
    [Fact]
    public async Task AListHoldsEveryValue()
    {
        await using VortexFile file = await FileAsync();
        List<long> sums = await file.Scan<Row>().GroupBy(r => r.Key).OrderBy(g => g.Key).Select(g => g.Sum(r => r.Value)).ToListAsync(Ct);
        Assert.Equal(Expected(), sums);
    }

    private static List<long> Expected() =>
        [.. Rows().GroupBy(static r => r.Key).OrderBy(static g => g.Key).Select(static g => g.Sum(static r => r.Value))];

    private static Row[] Rows() => [.. Enumerable.Range(0, 5_000).Select(static i => new Row(i % 37, i))];

    private static async Task<VortexFile> FileAsync()
    {
        using MemoryStream stream = new MemoryStream();
        await using (VortexFileWriter writer = VortexSession.Default.CreateWriter(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), Row.Schema))
        {
            await writer.WriteAsync<Row>(Rows(), Ct);
            await writer.CompleteAsync(Ct);
        }

        return await MemoryFiles.OpenAsync(stream.ToArray());
    }

    [VortexRecord]
    public partial record struct Row(int Key, long Value);
}
