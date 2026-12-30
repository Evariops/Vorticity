// What a group by a list allocates once its process is warm, held against a ratchet: a whole query, from its plan to its
// last result, on every thread, as GroupAllocationTests measures the other keys (see there why every thread and why the
// floor of several queries).
//
// THE CEILINGS sit just above the floor measured. LOWER ONE BY HAND in the commit that earns it, and never raise one
// without saying in the commit what grew and why.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Tests.Scan;
using Xunit;

namespace Vorticity.Tests.Aggregation;

[Collection(nameof(AllocationCollection))]
[Trait("Category", "RunsAlone")]
public sealed partial class ListKeyAllocationTests
{
    /// <summary>The rows of the file.</summary>
    private const int Rows = 250_000;

    /// <summary>The distinct stacks the rows draw from, each with its files: the groups.</summary>
    private const int Stacks = 4_096;

    /// <summary>Queries before any measurement: the JIT, its tiers and the pools' first rents.</summary>
    private const int WarmUp = 4;

    /// <summary>Queries measured, of which the floor is the answer.</summary>
    private const int Runs = 5;

    private static readonly Lazy<Task<string>> Written = new Lazy<Task<string>>(WriteAsync);

    /// <summary>
    /// The axes, at one lane and at four: a list alone, and two lists walked as a key of two parts. A list key never takes
    /// the core, which only takes a key carried in batches. The ceiling is a warm query's bytes on every thread: the highest
    /// floor seen and 512 bytes at one lane, rounded up to 512 bytes; and 16 KiB at four, rounded up to 4 KiB, as
    /// GroupAllocationTests sets those of the lanes alone. Measured on 2026-12-02, M4 Pro, five runs of the class; at one
    /// lane on 2026-12-29, the lane each question holds as it computes among its bytes.
    /// </summary>
    /// <remarks>
    /// The 512 bytes are what the rest of the process allocates beside one query in two, 280 to 560 bytes: all the queries
    /// measured meet it one time in twenty, so a floor that comes up to its ceiling fails then.
    /// </remarks>
    private static readonly (string Axis, int Lanes, long Ceiling, Func<VortexFile, Task<long>> Query)[] Axes =
    [
        ("a stack", 1, 32_256, StacksAsync),
        ("a stack", 4, 225_280, StacksAsync),
        ("a stack and its files", 1, 37_376, PairsAsync),

        // The parts of a key of several columns are lent to its merge once the lanes are rebased on them, and no one gives
        // them back to the pool: the next query rents their tables anew. Two texts lose 1.8 MB a query that way at four
        // lanes. Two lists lost 7.8 MB, their tables of views among them, until a list key held that table for a batch
        // alone: 5.2 MB now. The rest is the two lists' tables, of their groups and of their elements, which the merge
        // keeps; a pool that the tests before held more or less of moves it, so its margin is a core axis's, 256 KiB,
        // rounded up to 64 KiB.
        ("a stack and its files", 4, 5_505_024, PairsAsync),
    ];

    [Fact]
    public async Task EveryWarmGroupByAListAllocatesWithinItsCeiling()
    {
        ReleaseOnlyCeilings.Require();
        string path = await Written.Value;
        StringBuilder report = new StringBuilder("LIST KEY ALLOCATIONS: a warm query on every thread, floor of ")
            .Append(Runs.ToString(CultureInfo.InvariantCulture))
            .Append(" after ")
            .Append(WarmUp.ToString(CultureInfo.InvariantCulture))
            .Append('\n');

        // The tests shuffle every result's order (ShuffledOrder), a copy of it a part, which a query outside them never
        // makes: measured without, as alone in its collection nothing else runs.
        bool shuffled = AggregationPlan.ShuffledOrder;
        AggregationPlan.ShuffledOrder = false;
        try
        {
            await MeasureAsync(path, report);
        }
        finally
        {
            AggregationPlan.ShuffledOrder = shuffled;
        }
    }

    private static async Task MeasureAsync(string path, StringBuilder report)
    {
        List<string> failures = [];
        foreach ((string axis, int lanes, long ceiling, Func<VortexFile, Task<long>> query) in Axes)
        {
            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = lanes);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            for (int i = 0; i < WarmUp; i++)
            {
                await query(file);
            }

            long floor = long.MaxValue;
            for (int i = 0; i < Runs && floor > 0; i++)
            {
                long before = GC.GetTotalAllocatedBytes(precise: true);
                long rows = await query(file);
                long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
                Assert.Equal((long)Rows, rows);
                floor = Math.Min(floor, allocated);
            }

            string name = string.Create(CultureInfo.InvariantCulture, $"{axis}, {lanes} lane{(lanes > 1 ? "s" : "")}");
            report.Append("    ")
                .Append(name.PadRight(32))
                .Append(floor.ToString("N0", CultureInfo.InvariantCulture).PadLeft(14))
                .Append(" B   ceiling ")
                .Append(ceiling.ToString("N0", CultureInfo.InvariantCulture).PadLeft(26))
                .Append('\n');
            if (floor > ceiling)
            {
                failures.Add(string.Create(CultureInfo.InvariantCulture, $"{name} allocated {floor:N0} B against a ceiling of {ceiling:N0} B"));
            }
        }

        Console.Out.Write(report.ToString());
        Assert.True(failures.Count == 0, string.Join("\n", failures) + "\n" + report);
    }

    private static Task<long> StacksAsync(VortexFile file) =>
        CountAsync<StackTotal>(file.Scan<Row>().GroupBy(r => r.Stack).Select(g => (g.Key, g.Count(), g.Sum(r => r.Value))), 1);

    private static Task<long> PairsAsync(VortexFile file) =>
        CountAsync<PairTotal>(
            file.Scan<Row>().GroupBy(r => (r.Stack, r.Files)).Select(g => (g.Key.Stack, g.Key.Files, g.Count(), g.Sum(r => r.Value))), 2);

    /// <summary>Runs <paramref name="query"/> and reads its result as the batches it is, its counts summed: the rows the groups hold.</summary>
    private static async Task<long> CountAsync<TRecord>(Vorticity.Aggregation query, int counted)
        where TRecord : IVortexRecord<TRecord>
    {
        long rows = 0;
        await foreach (Columns<TRecord> batch in query.As<TRecord>())
        {
            foreach (long count in batch.Column<long>(counted).Values)
            {
                rows += count;
            }
        }

        Assert.Null(query.Plan.LastRun!.Core);
        return rows;
    }

    private static async Task<string> WriteAsync()
    {
        // One per run, named by the process, gone when the run ends.
        string directory = Path.Combine(AppContext.BaseDirectory, "list-key-allocations");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"rows-{Environment.ProcessId}.vortex");
        AppDomain.CurrentDomain.ProcessExit += (_, _) => System.IO.File.Delete(path);

        // Stacks of eight to twenty frames over six hundred names, each frame in one of two files, written leaf first; each
        // row one of them, the arrays shared, so the file holds the repeats a stack's frames have.
        string[] names = new string[600];
        for (int i = 0; i < names.Length; i++)
        {
            names[i] = string.Create(CultureInfo.InvariantCulture, $"github.com/example/service/internal.(*Handler).Frame{i:D3}");
        }

        string[][] stacks = new string[Stacks][];
        string[][] files = new string[Stacks][];
        for (int s = 0; s < Stacks; s++)
        {
            ulong mixed = (ulong)(s + 1) * 0x9E37_79B9_7F4A_7C15UL;
            int depth = 8 + (int)(mixed % 13);
            stacks[s] = new string[depth];
            files[s] = new string[depth];
            for (int d = 0; d < depth; d++)
            {
                int name = (int)(((mixed >> (d % 48)) + (ulong)(d * 31)) % (ulong)names.Length);
                stacks[s][depth - 1 - d] = names[name];
                files[s][depth - 1 - d] = (name & 1) == 0 ? "handler.go" : "server.go";
            }
        }

        Row[] rows = new Row[Rows];
        for (int row = 0; row < Rows; row++)
        {
            int s = (int)(((ulong)row * 0xC2B2_AE3D_27D4_EB4FUL >> 40) % Stacks);
            rows[row] = new Row(stacks[s], files[s], row % 1_000);
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<Row>(path);
        await writer.WriteAsync<Row>(rows, CancellationToken.None);
        await writer.CompleteAsync(CancellationToken.None);
        return path;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [VortexRecord]
    public partial record struct Row(string[] Stack, string[] Files, long Value);

    [VortexRecord]
    public partial record struct StackTotal(ReadOnlyMemory<string> Stack, long Count, long Sum);

    [VortexRecord]
    public partial record struct PairTotal(ReadOnlyMemory<string> Stack, ReadOnlyMemory<string> Files, long Count, long Sum);
}
