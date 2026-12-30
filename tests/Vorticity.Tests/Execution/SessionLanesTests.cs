using System;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Execution;
using Vorticity.IO;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>The cores a session computes on: those the process has, shared, unless it is given a number, which are its own.</summary>
public sealed partial class SessionLanesTests
{
    [Fact]
    public async Task SessionsGivenNoDegreeShareTheCoresThereAre()
    {
        await using VortexSession one = VortexSession.Create(_ => { });
        await using VortexSession other = VortexSession.Create(options => options.MaxDegreeOfParallelism = 0);

        Assert.Equal(Environment.ProcessorCount, one.Lanes.Lanes);
        Assert.Same(LaneBudget.Process, one.Lanes);
        Assert.Same(one.Lanes, other.Lanes);
        Assert.Same(one.Lanes, VortexSession.Default.Lanes);
        Assert.Equal(0, one.Options.MaxDegreeOfParallelism);
    }

    [Fact]
    public async Task ASessionGivenADegreeHasLanesOfItsOwn()
    {
        await using VortexSession one = VortexSession.Create(options => options.MaxDegreeOfParallelism = 3);
        await using VortexSession other = VortexSession.Create(options => options.MaxDegreeOfParallelism = 3);

        Assert.Equal(3, one.Lanes.Lanes);
        Assert.NotSame(one.Lanes, other.Lanes);
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(1, 1)]
    [InlineData(9, 9)]
    public async Task WorkAsksForADegreeOfItsOwnOrTakesTheSessions(int asked, int degree)
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 5);
        Assert.Equal(degree, session.DegreeOf(asked));
    }

    [Fact]
    public void ANegativeDegreeIsRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => VortexSession.Create(options => options.MaxDegreeOfParallelism = -1));

    /// <summary>The questions a session answers follow its degree as it changes under them: as many lanes at work as it is, fewer once it is lower.</summary>
    [Fact]
    public async Task TheQuestionsThatRunFollowTheDegreeAsItChanges()
    {
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = 2);
        await using MemoryStream stream = new MemoryStream();
        await using (VortexFileWriter writer = session.CreateWriter(PipeWriter.Create(stream, new StreamPipeWriterOptions(leaveOpen: true)), Turn.Schema))
        {
            await writer.WriteRecordsAsync<Turn>(Enumerable.Range(0, 300_000).Select(static i => new Turn(i % 1_000, i)).ToArray(), Ct);
            await writer.CompleteAsync(Ct);
        }

        await using VortexFile file = await session.OpenAsync(new MemorySegmentSource(stream.ToArray()), cancellationToken: Ct);
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        long answered = 0;
        Task[] asking = [.. Enumerable.Range(0, 8).Select(_ => Task.Run(
            async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    int groups = 0;
                    await foreach (long _ in file.Scan<Turn>().GroupBy(static t => t.Key).Select(static g => g.Sum(static t => t.Value)).WithCancellation(Ct))
                    {
                        groups++;
                    }

                    Assert.Equal(1_000, groups);
                    Interlocked.Increment(ref answered);
                }
            },
            Ct))];
        foreach (int degree in new[] { 6, 1, 4, 1 })
        {
            session.MaxDegreeOfParallelism = degree;
            Assert.Equal(degree, session.MaxDegreeOfParallelism);

            // As many as the degree, all at work, then questions answered under it.
            Assert.True(await Eventually.HoldsAsync(() => session.Lanes.Held == degree, Ct), $"{session.Lanes.Held} lanes held for a degree of {degree}");
            long before = Interlocked.Read(ref answered);
            Assert.True(await Eventually.HoldsAsync(() => Interlocked.Read(ref answered) >= before + 16, Ct), $"no question answered at a degree of {degree}");
        }

        await stop.CancelAsync();
        await Task.WhenAll(asking);
        Assert.Equal(0, session.Lanes.Held);
    }

    /// <summary>A session that shared the process's cores has its own once it is given a number, and shares them again at 0; the default one is given none.</summary>
    [Fact]
    public async Task ASessionLeavesTheProcesssCoresForItsOwnAndComesBack()
    {
        await using VortexSession session = VortexSession.Create(_ => { });
        session.MaxDegreeOfParallelism = 3;
        LaneBudget own = session.Lanes;
        Assert.NotSame(LaneBudget.Process, own);
        Assert.Equal(3, own.Lanes);

        session.MaxDegreeOfParallelism = 0;
        Assert.Same(LaneBudget.Process, session.Lanes);
        Assert.Equal(Environment.ProcessorCount, session.MaxDegreeOfParallelism);

        session.MaxDegreeOfParallelism = 5;
        Assert.Same(own, session.Lanes);
        Assert.Equal(5, own.Lanes);
        Assert.Throws<ArgumentOutOfRangeException>(() => session.MaxDegreeOfParallelism = -1);
        Assert.Throws<InvalidOperationException>(() => VortexSession.Default.MaxDegreeOfParallelism = 2);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public readonly partial record struct Turn(int Key, long Value);
}
