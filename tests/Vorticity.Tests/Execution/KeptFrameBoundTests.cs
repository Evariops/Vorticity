using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Vorticity.Execution;
using Vorticity.Tests.Scan;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>
/// The frames a method keeps between its calls, as many as its calls under way at once up to the bound of the reads a
/// session lets fly. Alone, since two hundred calls at once on one thread hold a thread of the pool the other tests of
/// frames count their own thread's allocations on.
/// </summary>
[Collection(nameof(AllocationCollection))]
[Trait("Category", "RunsAlone")]
public sealed class KeptFrameBoundTests
{
    /// <summary>
    /// A method with more calls under way at once than processors keeps a frame for each: a wave of 200 calls on this
    /// thread, once two waves made the frames, allocates none. Kept one a processor, sixteen at least, every frame past them
    /// went to the collector at every wave.
    /// </summary>
    [Fact]
    public void AMethodKeepsAFrameForEachCallUnderWayAtOnce()
    {
        const int Calls = 200;
        Gate[] gates = new Gate[Calls];
        for (int i = 0; i < Calls; i++)
        {
            gates[i] = new Gate();
        }

        ValueTask<int>[] calls = new ValueTask<int>[Calls];
        long Wave()
        {
            foreach (Gate gate in gates)
            {
                gate.Close();
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Calls; i++)
            {
                calls[i] = Waved(gates[i], i);
            }

            foreach (Gate gate in gates)
            {
                gate.Open();
            }

            int sum = 0;
            for (int i = 0; i < Calls; i++)
            {
                sum += calls[i].GetAwaiter().GetResult();
            }

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(Calls * (Calls + 1) / 2, sum);
            return allocated;
        }

        Wave();
        Wave();
        Assert.Equal(0, Wave());
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<int> Waved(Gate gate, int value)
    {
        await gate.WaitAsync();
        return value + 1;
    }

    /// <summary>A wait that ends where it is opened, its waiter resumed in line there.</summary>
    private sealed class Gate : IValueTaskSource
    {
        private ManualResetValueTaskSourceCore<bool> _core;

        public ValueTask WaitAsync() => new ValueTask(this, _core.Version);

        public void Open() => _core.SetResult(true);

        public void Close() => _core.Reset();

        public void GetResult(short token) => _core.GetResult(token);

        public ValueTaskSourceStatus GetStatus(short token) => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags) =>
            _core.OnCompleted(continuation, state, token, flags);
    }
}
