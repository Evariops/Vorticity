// A reader that stops reading holds up no one: once another question lacks memory, the question it left goes on without it,
// writes the rest of its result to the scratch and gives its memory back. The reader keeps the batch it has in hand, and finds
// the same rows when it comes back.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class MemoryWallTests
{
    // The readers that stop, together more than the budget holds the results of.
    private const int Stopped = 4;

    // Where a reader of the questions stops after its first row, in the flow it is set in.
    private static readonly AsyncLocal<Stop?> s_stop = new AsyncLocal<Stop?>();

    private sealed class Stop
    {
        private readonly TaskCompletionSource _reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _goesOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Reached => _reached.Task;

        internal void GoOn() => _goesOn.TrySetResult();

        internal Task ReachAsync() => _reached.TrySetResult() ? _goesOn.Task : Task.CompletedTask;
    }

    /// <summary>What a reader of the questions does between two rows: it stops after the first where it was told to.</summary>
    private static Task ReadAsync() => s_stop.Value?.ReachAsync() ?? Task.CompletedTask;

    public static TheoryData<string, int> UnreadCases
    {
        get
        {
            TheoryData<string, int> cases = [];
            foreach (string question in s_questions.Keys)
            {
                cases.Add(question, 1);
                cases.Add(question, 4);
            }

            return cases;
        }
    }

    /// <summary>Four readers stop after their first row; a fifth question answers, under the wall, and so do the four once they go on.</summary>
    [Theory]
    [MemberData(nameof(UnreadCases))]
    public async Task ReadersThatStopHoldUpNoOne(string question, int degree)
    {
        long expected = (await AskAsync(s_questions[question], 4, 1, new QueryMemoryBudget(2L << 30), files.FewPath))[0];
        long other = (await AskAsync(s_questions["numbers"], 4, 1, new QueryMemoryBudget(2L << 30), files.FewPath))[0];
        QueryMemoryBudget budget = new QueryMemoryBudget(Budget);
        await using VortexSession session = Session(budget, degree);
        await using VortexFile file = await session.OpenAsync(files.FewPath, cancellationToken: Ct);
        List<Stop> stops = [];
        List<Task<long>> stopped = [];
        for (int i = 0; i < Stopped; i++)
        {
            Stop stop = new Stop();
            stops.Add(stop);
            stopped.Add(StoppedAsync(s_questions[question], file, stop));
            _ = await Task.WhenAny(stop.Reached, stopped[^1]).WaitAsync(s_patience, Ct);
        }

        // What the four read ahead of their readers has come to its end too: it holds the most then, and gives nothing back.
        while (!budget.NoneGoesOn(Budget))
        {
            Ct.ThrowIfCancellationRequested();
            await Task.Yield();
        }

        Assert.Equal(other, await Task.Run(() => s_questions["numbers"](file), Ct).WaitAsync(s_patience, Ct));
        long most = Budget + Floor((Stopped + 1) * degree);
        Assert.True(budget.PeakBytes <= most, $"{question} at {degree}: {budget.PeakBytes >> 10} KiB held at its peak under {Budget >> 10}");
        stops.ForEach(static stop => stop.GoOn());
        Assert.All(await Task.WhenAll(stopped), answer => Assert.Equal(expected, answer));
        Assert.Equal(0, budget.ReservedBytes);
    }

    /// <summary>
    /// Readers that stop after every batch while questions press them, and come back while theirs goes on: each finds the rows it
    /// would have, in their order, the first of each batch where the last one ended.
    /// </summary>
    [Theory]
    [InlineData("first keys", 1)]
    [InlineData("first keys", 4)]
    [InlineData("passed over", 1)]
    [InlineData("numbers", 1)]
    [InlineData("numbers", 4)]
    [InlineData("distinct", 1)]
    [InlineData("distinct", 4)]
    public async Task ASlowReaderFindsTheSameRows(string question, int degree)
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(Budget);
        await using VortexSession session = Session(budget, degree);
        await using VortexFile file = await session.OpenAsync(files.FewPath, cancellationToken: Ct);
        List<long> expected = await RowsAsync(question, file, pressed: null);
        using CancellationTokenSource done = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        SemaphoreSlim answered = new SemaphoreSlim(0);
        Task pressing = Task.Run(
            async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    _ = await s_questions["texts"](file);
                    answered.Release();
                }
            },
            Ct);
        List<long> rows = await RowsAsync(question, file, answered);
        await done.CancelAsync();
        await pressing;
        if (question.StartsWith("first", StringComparison.Ordinal))
        {
            Assert.Equal(expected, rows);
        }
        else
        {
            expected.Sort();
            rows.Sort();
            Assert.Equal(expected, rows);
        }

        Assert.Equal(0, budget.ReservedBytes);
    }

    /// <summary>
    /// A budget held whole by what gives nothing back: a question goes on past it by a little, and writes its groups to the
    /// scratch once they weigh something. Written as each part of a batch was refused, 64 rows at a time, they take 20 s.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ABudgetOthersHoldWholeDoesNotCutAQuestionToPieces(int degree)
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(Budget);
        await using VortexSession session = Session(budget, degree);
        await using VortexFile file = await session.OpenAsync(files.FewPath, cancellationToken: Ct);
        using QueryMemory holder = new QueryMemory(budget);
        Assert.True(holder.TryGrow(Budget));
        Vorticity.Aggregation numbers = file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes)));
        Assert.Equal(file.RowCount, await numbers.As<ByNumber>().ToRecordsAsync(Ct).Select(static row => row.Count).SumAsync(Ct));
        Vorticity.Aggregation texts = file.Scan<Row>().GroupBy(r => r.Text).Select(g => (g.Key, g.Count()));
        Assert.Equal(file.RowCount, await texts.As<ByText>().ToRecordsAsync(Ct).Select(static row => row.Count).SumAsync(Ct));

        // The core's parts, and the lanes' tables: ten times 256 runs, and 26.
        long parts = numbers.Plan.LastRun!.Core!.SpilledRuns;
        Assert.True(parts < 10_000, $"{parts:N0} runs of the core's parts");
        int tables = texts.Plan.LastRun!.SpilledRuns;
        Assert.True(tables < 200, $"{tables:N0} runs of the lanes' tables");
        Assert.True(budget.PeakBytes <= Budget + (2 * Floor(degree)), $"{(budget.PeakBytes - Budget) >> 10} KiB past the budget");
    }

    /// <summary>A reader that leaves while its question goes on without it: the question stops, and nothing is left of it, in memory or on the scratch.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AReaderThatLeavesLeavesNothing(int degree)
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(Budget);
        ScratchBudget scratch = new ScratchBudget(1L << 30);
        await using VortexSession session = Session(budget, degree, scratch);
        await using VortexFile file = await session.OpenAsync(files.FewPath, cancellationToken: Ct);
        long expected = await s_questions["texts"](file);
        List<IAsyncEnumerator<ByNumber>> readers = [];
        for (int i = 0; i < Stopped; i++)
        {
            readers.Add(Numbers(file).ToRecordsAsync(Ct).GetAsyncEnumerator(Ct));
            Assert.True(await readers[^1].MoveNextAsync());
        }

        Task<long> other = Task.Run(() => s_questions["texts"](file), Ct);
        foreach (IAsyncEnumerator<ByNumber> reader in readers)
        {
            await reader.DisposeAsync();
        }

        Assert.Equal(expected, await other);
        Assert.Equal(0, budget.ReservedBytes);
        Assert.Equal(0, scratch.ReservedBytes);
    }

    /// <summary>Where the scratch takes nothing, the rows no one read stay in memory: their reader finds them all, and the question that lacked memory answers past the budget.</summary>
    [Fact]
    public async Task RowsTheScratchDoesNotTakeStayInMemory()
    {
        QueryMemoryBudget budget = new QueryMemoryBudget(64L << 20);
        await using VortexSession session = Session(budget, 1, new ScratchBudget(1));
        await using VortexFile file = await session.OpenAsync(files.FewPath, cancellationToken: Ct);
        List<long> expected = await RowsAsync("numbers", file, pressed: null);
        await using IAsyncEnumerator<ByNumber> reader = Numbers(file).ToRecordsAsync(Ct).GetAsyncEnumerator(Ct);
        Assert.True(await reader.MoveNextAsync());
        List<long> rows = [Of(reader.Current)];

        // What is left of the budget, taken for a question that then lacks a block.
        using QueryMemory hungry = new QueryMemory(budget);
        using (MemoryStep step = hungry.Step())
        {
            Assert.True(await step.HoldAsync(budget.CeilingBytes - budget.ReservedBytes, Ct));
            step.Keep();
        }

        using (MemoryStep step = hungry.Step())
        {
            _ = await step.HoldAsync(1L << 20, Ct).AsTask().WaitAsync(s_patience, Ct);
        }

        while (await reader.MoveNextAsync())
        {
            rows.Add(Of(reader.Current));
        }

        expected.Sort();
        rows.Sort();
        Assert.Equal(expected, rows);
    }

    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);

    private static VortexSession Session(QueryMemoryBudget budget, int degree, ScratchBudget? scratch = null) => VortexSession.Create(options =>
    {
        options.MaxDegreeOfParallelism = degree;
        options.MemoryBudget = budget;
        options.ScratchBudget = scratch;
    });

    private static Task<long> StoppedAsync(Func<VortexFile, Task<long>> ask, VortexFile file, Stop stop) => Task.Run(
        () =>
        {
            s_stop.Value = stop;
            return ask(file);
        },
        Ct);

    private static Scan<ByNumber> Numbers(VortexFile file) =>
        file.Scan<Row>().GroupBy(r => r.Number).Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>();

    private static long Of(ByNumber row) => HashCode.Combine(row.Number, row.Count, row.Bytes);

    /// <summary>The rows of a question read a batch at a time, the reader waiting after each for another question to answer when <paramref name="pressed"/>.</summary>
    private static async Task<List<long>> RowsAsync(string question, VortexFile file, SemaphoreSlim? pressed)
    {
        IAsyncEnumerable<ByNumber> rows = question switch
        {
            "first keys" => file.Scan<Row>().GroupBy(r => r.Number).OrderBy(g => g.Key).Take(90_000)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct),
            "passed over" => file.Scan<Row>().GroupBy(r => r.Number).Skip(1)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Bytes))).As<ByNumber>().ToRecordsAsync(Ct).Select(static row => row with { Number = 0, Bytes = 0 }),
            "numbers" => Numbers(file).ToRecordsAsync(Ct),
            _ => file.Scan<Row>().Select(r => r.Number).Distinct().ToValuesAsync(Ct).Select(static number => new ByNumber(number, 0, 0)),
        };

        List<long> read = [];
        await foreach (ByNumber row in rows)
        {
            read.Add(Of(row));
            if (pressed is not null && read.Count % 20_000 == 1)
            {
                await pressed.WaitAsync(Ct);
            }
        }

        return read;
    }
}
