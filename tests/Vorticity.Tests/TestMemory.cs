using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Paging;
using Xunit;

namespace Vorticity.Tests;

/// <summary>
/// The memory of a query, for the tests of what is charged to it: the room of a lane, and a state that one long step holds
/// from the first line of the test to the last.
/// </summary>
internal sealed class TestMemory : IDisposable
{
    /// <summary>The memory of a query under <paramref name="budget"/>.</summary>
    internal TestMemory(QueryMemoryBudget budget)
    {
        Work = budget.Engine.Begin(budget.Ceiling);
        Room = Work.OpenRoom();
        Space = Work.Open(new Still());
        Assert.True(Space.TryHold());
    }

    /// <summary>The query.</summary>
    internal Work Work { get; }

    /// <summary>What a lane reads and decodes in.</summary>
    internal Room Room { get; }

    /// <summary>What its tables are counted in.</summary>
    internal Workspace Space { get; }

    /// <summary>What the lane's blocks are charged to: refused what there is no room for.</summary>
    internal MemoryAccount Account => Room.Account;

    /// <summary>The bytes of the blocks out, the room's and the state's.</summary>
    internal long Held => Room.Out + Space.Present;

    /// <summary>Holds <paramref name="bytes"/> in the room, once others left them.</summary>
    internal async Task HoldAsync(long bytes, CancellationToken cancellationToken)
    {
        while (!Account.TryTake(bytes))
        {
            Assert.True(await Room.FitAsync(cancellationToken), $"there will never be room for {bytes:N0} bytes");
        }

        Room.Settle();
    }

    /// <summary>Gives everything back.</summary>
    public void Dispose()
    {
        Space.EndHold();
        Work.Dispose();
    }

    /// <summary>A state that has nothing to lay out.</summary>
    private sealed class Still : ISpillable
    {
        public bool ToPages(in Step step) => true;
    }
}
