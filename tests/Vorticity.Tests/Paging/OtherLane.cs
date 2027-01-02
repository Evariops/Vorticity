using System;
using System.Threading.Tasks;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Paging;

/// <summary>A lane beside the test's, which computes until it exits: what it uses comes back one day, as far as the engine knows.</summary>
internal sealed class OtherLane
{
    internal OtherLane() => Assert.True(Held.TryEnter());

    /// <summary>The lane.</summary>
    internal HeldLane Held { get; } = new HeldLane(new LaneBudget(2));

    /// <summary>What <paramref name="make"/> makes there.</summary>
    internal async Task<T> DoAsync<T>(Func<T> make)
    {
        await Task.Yield();
        HeldLane.MakeCurrent(Held);
        return make();
    }

    /// <summary>What <paramref name="work"/> comes to, run there.</summary>
    internal async Task<T> RunAsync<T>(Func<Task<T>> work)
    {
        await Task.Yield();
        HeldLane.MakeCurrent(Held);
        return await work();
    }
}
