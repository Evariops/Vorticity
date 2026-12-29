using System;
using System.Threading.Tasks;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>The cores a session computes on: those the process has, shared, unless it is given a number, which are its own.</summary>
public sealed class SessionLanesTests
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
}
