using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Vorticity.Execution;
using Xunit;

namespace Vorticity.Tests.Execution;

/// <summary>
/// A method whose frame the process keeps ends as any async method does, done, failed or resumed on another thread under
/// its caller's context, and a frame given back on one thread is the next call's on another, allocating nothing.
/// </summary>
public sealed class KeptAsyncMethodBuilderTests
{
    private static readonly AsyncLocal<int> Ambient = new();

    /// <summary>Whether this thread is inside the close of a signal.</summary>
    [ThreadStatic]
    private static bool Closing;

    [Fact]
    public async Task AMethodThatDoesNotSuspendEndsInTheCall()
    {
        ValueTask<int> call = Doubled(null, 21);
        Assert.True(call.IsCompletedSuccessfully);
        Assert.Equal(42, await call);

        ValueTask done = Nothing(null);
        Assert.True(done.IsCompletedSuccessfully);
        await done;
    }

    [Fact]
    public async Task AMethodThatSuspendsEndsWhereItsWaitEnds()
    {
        Gate gate = new();
        ValueTask<int> call = Doubled(gate, 21);
        Assert.False(call.IsCompleted);
        await Task.Run(gate.Open, TestContext.Current.CancellationToken);
        Assert.Equal(42, await call);

        gate.Close();
        ValueTask done = Nothing(gate);
        Assert.False(done.IsCompleted);
        await Task.Run(gate.Open, TestContext.Current.CancellationToken);
        await done;
    }

    [Fact]
    public async Task AFailureEndsTheCallBeforeOrAfterAWait()
    {
        IOException early = await Assert.ThrowsAsync<IOException>(async () => await Failing(null));
        Assert.Equal("failed", early.Message);

        Gate gate = new();
        ValueTask<int> call = Failing(gate);
        await Task.Run(gate.Open, TestContext.Current.CancellationToken);
        IOException late = await Assert.ThrowsAsync<IOException>(async () => await call);
        Assert.Equal("failed", late.Message);

        // The frame of the failed call was given back and serves the next.
        gate.Close();
        ValueTask<int> next = Doubled(gate, 2);
        await Task.Run(gate.Open, TestContext.Current.CancellationToken);
        Assert.Equal(4, await next);
    }

    [Fact]
    public async Task TheCallersContextFlowsAcrossTheWaitAndNoFurther()
    {
        Gate gate = new();
        Ambient.Value = 1;
        ValueTask<int> call = Ambiance(gate);

        // The method's own change stays inside it.
        Assert.Equal(1, Ambient.Value);
        int seen = await Task.Run(() =>
        {
            gate.Open();
            return Ambient.Value;
        }, TestContext.Current.CancellationToken);

        // The thread that resumed the method is back to its own context once the method waits no more.
        Assert.Equal(1, seen);
        Assert.Equal(2, await call);
    }

    [Fact]
    public async Task TakingAResultTooEarlyOrTwiceThrowsAndKeepsTheFrame()
    {
        Gate gate = new();
        ValueTask<int> call = Doubled(gate, 5);
        Assert.Throws<InvalidOperationException>(() => Take(call));

        await Task.Run(gate.Open, TestContext.Current.CancellationToken);
        Assert.Equal(10, Take(call));
        Assert.Throws<InvalidOperationException>(() => Take(call));

        // Given back once: two calls under way at once get two frames.
        gate.Close();
        Gate other = new();
        ValueTask<int> first = Doubled(gate, 1);
        ValueTask<int> second = Doubled(other, 2);
        await Task.Run(gate.Open, TestContext.Current.CancellationToken);
        await Task.Run(other.Open, TestContext.Current.CancellationToken);
        Assert.Equal(2, await first);
        Assert.Equal(4, await second);
    }

    [Fact]
    public void AFrameGivenBackOnOneThreadIsTheNextCallsOnAnother()
    {
        using Across across = new();

        // The first calls make the frame and compile what the calls run.
        for (int i = 0; i < 4; i++)
        {
            across.Run();
        }

        // The fewest bytes of several calls: two collections another test asks for between two of them let the kept frame go,
        // and the call after makes it again.
        (long Started, long Ended) least = across.Run();
        for (int i = 0; i < 8; i++)
        {
            (long started, long ended) = across.Run();
            least = (Math.Min(least.Started, started), Math.Min(least.Ended, ended));
        }

        Assert.Equal(0, least.Started);
        Assert.Equal(0, least.Ended);
    }

    /// <summary>
    /// A frame that leaves its caller's thread, or waits on a signal another flow closes, resumes on the pool as the pool's
    /// work item itself: the thread that leaves and the thread that closes allocate nothing, where a work item made around
    /// the frame cost 40 and 32 bytes.
    /// </summary>
    [Fact]
    public async Task AFrameThatResumesOnThePoolIsQueuedItself()
    {
        LaneSignal<int> signal = new();
        long left = 0;
        long signalled = 0;

        // The first round makes the frames and compiles what the calls run.
        for (int round = 0; round < 2; round++)
        {
            left = 0;
            signalled = 0;
            for (int i = 0; i < 16; i++)
            {
                long start = GC.GetAllocatedBytesForCurrentThread();
                ValueTask leaving = Leaving();
                left += GC.GetAllocatedBytesForCurrentThread() - start;
                await leaving;

                signal.Reset();
                start = GC.GetAllocatedBytesForCurrentThread();
                ValueTask<int> waiting = Waiting(signal);
                signal.Set(i);
                signalled += GC.GetAllocatedBytesForCurrentThread() - start;
                Assert.Equal(i, await waiting);
            }
        }

        Assert.Equal(0, left);
        Assert.Equal(0, signalled);
    }

    /// <summary>A signal resumes a frame it queues on the pool, never inside the close: the closer goes on with its own work.</summary>
    [Fact]
    public async Task ASignalResumesAFrameOutsideTheClose()
    {
        LaneSignal<int> signal = new();
        for (int i = 0; i < 16; i++)
        {
            signal.Reset();
            ValueTask<bool> waiting = WaitingOutside(signal);
            Assert.False(waiting.IsCompleted);
            Closing = true;
            try
            {
                signal.Set(i);
            }
            finally
            {
                Closing = false;
            }

            Assert.True(await waiting, "the frame resumed inside the close");
        }
    }

    /// <summary>
    /// A call cancelled before it suspends ends canceled, as one cancelled after a wait does and as the runtime's builders end
    /// one, with or without a result: its exception is the one raised, and a task of it is canceled rather than faulted.
    /// </summary>
    [Fact]
    public async Task ACancellationEndsTheCallCanceledBeforeOrAfterAWait()
    {
        using CancellationTokenSource source = new CancellationTokenSource();
        await source.CancelAsync();
        OperationCanceledException raised = new OperationCanceledException("given up", source.Token);

        ValueTask<int> early = Cancelled(null, raised);
        Assert.True(early.IsCanceled);
        Assert.Same(raised, await Assert.ThrowsAsync<OperationCanceledException>(async () => await early));
        Assert.True(Cancelled(null, raised).AsTask().IsCanceled);

        ValueTask none = CancelledNothing(raised);
        Assert.True(none.IsCanceled);
        Assert.Same(raised, await Assert.ThrowsAsync<OperationCanceledException>(async () => await none));

        Gate gate = new();
        ValueTask<int> late = Cancelled(gate, raised);
        Assert.False(late.IsCompleted);
        await Task.Run(gate.Open, TestContext.Current.CancellationToken);
        Assert.True(late.IsCanceled);
        Assert.Same(raised, await Assert.ThrowsAsync<OperationCanceledException>(async () => await late));
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<int> Cancelled(Gate? gate, OperationCanceledException cancelled)
    {
        if (gate is not null)
        {
            await gate.WaitAsync();
        }

        throw cancelled;
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private static async ValueTask CancelledNothing(OperationCanceledException cancelled)
    {
        await Task.CompletedTask;
        throw cancelled;
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private static async ValueTask Leaving() => await Lanes.Leave();

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<int> Waiting(LaneSignal<int> signal) => await signal.ResultAsync();

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<bool> WaitingOutside(LaneSignal<int> signal)
    {
        _ = await signal.ResultAsync();
        return !Closing;
    }

    /// <summary>Takes the result of <paramref name="call"/> as it stands, which is the source's to refuse when it has not ended.</summary>
    private static int Take(ValueTask<int> call) => call.GetAwaiter().GetResult();

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<int> Doubled(Gate? gate, int value)
    {
        if (gate is not null)
        {
            await gate.WaitAsync();
        }

        return 2 * value;
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder))]
    private static async ValueTask Nothing(Gate? gate)
    {
        if (gate is not null)
        {
            await gate.WaitAsync();
        }
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<int> Failing(Gate? gate)
    {
        if (gate is not null)
        {
            await gate.WaitAsync();
        }

        throw new IOException("failed");
    }

    [AsyncMethodBuilder(typeof(KeptAsyncMethodBuilder<>))]
    private static async ValueTask<int> Ambiance(Gate gate)
    {
        Ambient.Value = 2;
        await gate.WaitAsync();
        return Ambient.Value;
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

    /// <summary>
    /// Calls on this thread a method that waits; another thread opens the wait, which resumes it there, and takes its
    /// result, which gives its frame back there. Each side counts what its own thread allocated.
    /// </summary>
    private sealed class Across : IDisposable
    {
        private readonly Gate _gate = new();
        private readonly ManualResetEventSlim _go = new(false);
        private readonly ManualResetEventSlim _done = new(false);
        private readonly Thread _opener;
        private ValueTask<int> _call;
        private long _ended;
        private bool _stop;

        public Across()
        {
            _opener = new Thread(Open) { IsBackground = true, Name = "kept frame opener" };
            _opener.Start();
        }

        public (long Started, long Ended) Run()
        {
            _gate.Close();
            long before = GC.GetAllocatedBytesForCurrentThread();
            _call = Doubled(_gate, 3);
            long started = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.False(_call.IsCompleted);

            _done.Reset();
            _go.Set();
            _done.Wait();
            return (started, _ended);
        }

        public void Dispose()
        {
            _stop = true;
            _go.Set();
            _opener.Join();
            _go.Dispose();
            _done.Dispose();
        }

        private void Open()
        {
            while (true)
            {
                _go.Wait();
                _go.Reset();
                if (_stop)
                {
                    return;
                }

                long before = GC.GetAllocatedBytesForCurrentThread();
                _gate.Open();
                int result = Take(_call);
                _ended = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(6, result);
                _done.Set();
            }
        }
    }
}
