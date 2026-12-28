// A group by the prefixes of a list: every prefix of a row's list, the empty one and the whole list included, is a group the
// row lies in, its aggregates over the rows through it, and g.Ending's over the rows whose lists end at it. A stack read from
// its root is a flame graph: each path's total and self.
//
// THE ORACLE IS LINQ OVER THE ROWS WRITTEN: each row's prefixes spelled out one by one and grouped by their elements.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class PrefixGroupTests
{
    private const int Rows = 30_000;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Every prefix's rows, total and self, from either end, on one lane and on several: the oracle's to the unit.</summary>
    [Theory]
    [InlineData(1, ListEnd.Last)]
    [InlineData(4, ListEnd.Last)]
    [InlineData(4, ListEnd.First)]
    public async Task EveryPrefixIsAGroupWithItsTotalAndItsSelf(int degree, ListEnd from)
    {
        Sample[] rows = Samples(7);
        await WithFileAsync(rows, degree, async file =>
        {
            Dictionary<string, Frame> expected = Oracle(rows, from, r => r.Stack);
            List<Frame> frames = await file.Scan<Sample>().GroupByPrefixes(r => r.Stack, from)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Count(), g.Ending.Sum(r => r.Value)))
                .As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Equal(expected.Count, frames.Count);
            foreach (Frame frame in frames)
            {
                Assert.True(expected.TryGetValue(Name(frame.Path), out Frame known), $"No prefix [{Name(frame.Path)}] was written.");
                Assert.Equal(known.Rows, frame.Rows);
                Assert.Equal(known.Total, frame.Total);
                Assert.Equal(known.EndingRows, frame.EndingRows);
                Assert.Equal(known.Self, frame.Self);
            }
        });
    }

    /// <summary>
    /// Paths of up to forty elements that share all but a few with the row's before, from the root's end, short names and long:
    /// each cut where it leaves the last, whether both lists leave it at one element or not.
    /// </summary>
    [Theory]
    [InlineData(1, ListEnd.Last)]
    [InlineData(4, ListEnd.Last)]
    [InlineData(1, ListEnd.First)]
    [InlineData(4, ListEnd.First)]
    public async Task PathsThatShareMostOfTheLastRowsAreCutWhereTheyLeaveIt(int degree, ListEnd from)
    {
        Sample[] rows = Successive(19, from);
        await WithFileAsync(rows, degree, async file =>
        {
            Dictionary<string, Frame> expected = Oracle(rows, from, r => r.Stack);
            List<Frame> frames = await file.Scan<Sample>().GroupByPrefixes(r => r.Stack, from)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Count(), g.Ending.Sum(r => r.Value)))
                .As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(expected.Count, frames.Count);
            Assert.All(frames, frame => Assert.Equal(expected[Name(frame.Path)] with { Path = frame.Path }, frame));

            Dictionary<string, Frame> pairs = Oracle(rows, from, r => Paired(r));
            List<PairedFrame> paired = await file.Scan<Sample>().GroupByPrefixes(r => (r.Stack, r.Files), from)
                .Select(g => (g.Key.Stack, g.Key.Files, g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)))
                .As<PairedFrame>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(pairs.Count, paired.Count);
            foreach (PairedFrame frame in paired)
            {
                string[] path = [.. frame.Path.ToArray().Zip(frame.Files.ToArray(), static (f, file) => $"{f}@{file}")];
                Frame known = pairs[Name(path)];
                Assert.Equal((known.Total, known.Self), (frame.Total, frame.Self));
            }
        });
    }

    /// <summary>The empty prefix is every row's, the rows of an empty list ending there.</summary>
    [Fact]
    public async Task TheEmptyPrefixHoldsEveryRow()
    {
        Sample[] rows = Samples(11);
        await WithFileAsync(rows, 4, async file =>
        {
            List<Frame> frames = await file.Scan<Sample>().GroupByPrefixes(r => r.Stack, ListEnd.Last)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Count(), g.Ending.Sum(r => r.Value)))
                .As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Frame root = Assert.Single(frames, f => f.Path.Length == 0);
            Assert.Equal(rows.Length, root.Rows);
            Assert.Equal(rows.Sum(r => r.Value), root.Total);
            Assert.Equal(rows.Count(r => r.Stack.Length == 0), root.EndingRows);
        });
    }

    /// <summary>
    /// Two lists walked together, an element of the path the pair of their elements of one rank: a function in two files is
    /// two frames.
    /// </summary>
    [Fact]
    public async Task TwoListsWalkTogether()
    {
        Sample[] rows = Samples(13);
        await WithFileAsync(rows, 4, async file =>
        {
            Dictionary<string, Frame> expected = Oracle(rows, ListEnd.Last, r => Paired(r));
            List<PairedFrame> frames = await file.Scan<Sample>().GroupByPrefixes(r => (r.Stack, r.Files), ListEnd.Last)
                .Select(g => (g.Key.Stack, g.Key.Files, g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)))
                .As<PairedFrame>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Equal(expected.Count, frames.Count);
            foreach (PairedFrame frame in frames)
            {
                string[] pairs = [.. frame.Path.ToArray().Zip(frame.Files.ToArray(), static (f, file) => $"{f}@{file}")];
                Frame known = expected[Name(pairs)];
                Assert.Equal(known.Total, frame.Total);
                Assert.Equal(known.Self, frame.Self);
            }
        });
    }

    /// <summary>
    /// Three lists walked together, of names some of which are null, of numbers and of flags, over a vocabulary each batch
    /// meets again and again: an element is one whatever batch and whatever lane met it, and two that differ in one list alone
    /// are two.
    /// </summary>
    [Theory]
    [InlineData(1, 300)]
    [InlineData(4, 300)]
    [InlineData(4, 9_000)]
    public async Task ThreeListsOfNamesNullsAndNumbersWalkTogether(int degree, int vocabulary)
    {
        Random random = new Random(degree + vocabulary);
        Placed[] rows = new Placed[20_000];
        for (int i = 0; i < rows.Length; i++)
        {
            int depth = random.Next(8);
            string?[] names = new string?[depth];
            long[] lines = new long[depth];
            short[] flags = new short[depth];
            for (int d = 0; d < depth; d++)
            {
                int element = random.Next(vocabulary);
                names[d] = (element % 11) switch { 0 => null, 1 => "", 2 => $"f{element / 40}", _ => $"Company.Product.Function{element / 40}" };
                lines[d] = element % 7 == 0 ? -1 : element % 5;
                flags[d] = (short)(element % 3 - 1);
            }

            rows[i] = new Placed(names, lines, flags, random.Next(1_000));
        }

        Dictionary<string, (long Total, long Self)> expected = [];
        foreach (Placed row in rows)
        {
            for (int length = 0; length <= row.Names.Length; length++)
            {
                string name = PlacedName(row.Names[^length..], row.Lines[^length..], row.Flags[^length..]);
                (long total, long self) = expected.GetValueOrDefault(name);
                expected[name] = (total + row.Value, self + (length == row.Names.Length ? row.Value : 0));
            }
        }

        await WithFileAsync(rows, degree, async file =>
        {
            List<PlacedFrame> frames = await file.Scan<Placed>().GroupByPrefixes(r => (r.Names, r.Lines, r.Flags), ListEnd.Last)
                .Select(g => (g.Key.Names, g.Key.Lines, g.Key.Flags, g.Sum(r => r.Value), g.Ending.Sum(r => r.Value)))
                .As<PlacedFrame>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.Equal(expected.Count, frames.Count);
            foreach (PlacedFrame frame in frames)
            {
                Assert.Equal(expected[PlacedName(frame.Names.Span, frame.Lines.Span, frame.Flags.Span)], (frame.Total, frame.Self));
            }
        });
    }

    private static string PlacedName(ReadOnlySpan<string?> names, ReadOnlySpan<long> lines, ReadOnlySpan<short> flags)
    {
        System.Text.StringBuilder name = new System.Text.StringBuilder();
        for (int i = 0; i < names.Length; i++)
        {
            name.Append(names[i] ?? "<null>").Append(':').Append(lines[i]).Append(':').Append(flags[i]).Append('/');
        }

        return name.ToString();
    }

    /// <summary>A floor on the total keeps the prefixes that reach it, each judged on its own.</summary>
    [Fact]
    public async Task AFloorKeepsThePrefixesThatReachIt()
    {
        Sample[] rows = Samples(17);
        await WithFileAsync(rows, 4, async file =>
        {
            long floor = rows.Sum(r => r.Value) / 200;
            Dictionary<string, Frame> expected = Oracle(rows, ListEnd.Last, r => r.Stack);
            HashSet<string> kept = [.. expected.Where(p => p.Value.Total >= floor).Select(p => p.Key)];
            List<Frame> frames = await file.Scan<Sample>().GroupByPrefixes(r => r.Stack, ListEnd.Last)
                .Where(g => g.Sum(r => r.Value) >= floor)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Count(), g.Ending.Sum(r => r.Value)))
                .As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);

            Assert.True(kept.Count < expected.Count / 2, "The floor keeps too many prefixes to tell anything.");
            Assert.Equal(kept.Order(StringComparer.Ordinal), frames.Select(f => Name(f.Path)).Order(StringComparer.Ordinal));
        });
    }

    /// <summary>
    /// The heaviest paths, in the order of their totals, ties broken by depth, a prefix before what it starts, then by a hash
    /// of the path: the oracle's totals and depths in that order, and the same paths in the same order on one lane and on
    /// several.
    /// </summary>
    [Fact]
    public async Task TheHeaviestPathsComeInOrder()
    {
        Sample[] rows = Samples(29);
        List<Frame> expected = [.. Oracle(rows, ListEnd.Last, r => r.Stack).Values.Where(f => f.Rows > 1)
            .OrderByDescending(f => f.Total).ThenBy(f => f.Path.Length).Skip(3).Take(400)];
        List<Frame>[] runs = new List<Frame>[2];
        int run = 0;
        foreach (int degree in (int[])[1, 4])
        {
            await WithFileAsync(rows, degree, async file =>
            {
                runs[run++] = await file.Scan<Sample>().GroupByPrefixes(r => r.Stack, ListEnd.Last)
                    .Where(g => g.Count() > 1)
                    .OrderByDescending(g => g.Sum(r => r.Value)).Skip(3).Take(400)
                    .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Count(), g.Ending.Sum(r => r.Value)))
                    .As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);
            });
        }

        Assert.Equal(expected.Select(f => (f.Total, f.Path.Length)), runs[0].Select(f => (f.Total, f.Path.Length)));
        Assert.Equal(runs[0].Select(f => Name(f.Path)), runs[1].Select(f => Name(f.Path)));
    }

    /// <summary>A window of the groups, and a filter that keeps none.</summary>
    [Fact]
    public async Task TheGroupsTakeAWindow()
    {
        Sample[] rows = Samples(19);
        await WithFileAsync(rows, 4, async file =>
        {
            int all = Oracle(rows, ListEnd.Last, r => r.Stack).Count;
            List<Frame> taken = await file.Scan<Sample>().GroupByPrefixes(r => r.Stack, ListEnd.Last)
                .Select(g => (g.Key, g.Count(), g.Sum(r => r.Value), g.Ending.Count(), g.Ending.Sum(r => r.Value)))
                .Skip(all - 10).Take(25).As<Frame>().ToRecordsAsync(Ct).ToListAsync(Ct);
            Assert.Equal(10, taken.Count);

            List<long> none = await file.Scan<Sample>().GroupByPrefixes(r => r.Stack, ListEnd.Last).Where(g => g.Count() < 0)
                .Select(g => g.Count()).ToListAsync(Ct);
            Assert.Empty(none);
        });
    }

    /// <summary>What a prefix group does not answer is refused when the query is built, and g.Ending anywhere else.</summary>
    [Fact]
    public async Task WhatAPrefixGroupDoesNotAnswerIsRefused()
    {
        Sample[] rows = Samples(23);
        await WithFileAsync(rows, 1, file =>
        {
            Scan<Sample> scan = file.Scan<Sample>();
            Assert.Throws<NotSupportedException>(() => scan.GroupByPrefixes(r => r.Stack).Select(g => g.Average(r => r.Value)));
            Assert.Throws<NotSupportedException>(() => scan.GroupByPrefixes(r => r.Stack).Select(g => g.Where(r => r.Value > 3).Count()));
            Assert.Throws<InvalidOperationException>(() => scan.GroupByPrefixes(r => r.Stack).Where(g => g.Key.Contains("main")));
            Assert.Throws<InvalidOperationException>(() => scan.GroupBy(r => r.Value).Select(g => g.Ending.Count()));
            Assert.Throws<NotSupportedException>(() => scan.GroupBy(r => r.Value).Select(g => g.Ending.Where(r => r.Value > 3).Count()));
            Assert.Throws<ArgumentException>(() => scan.GroupByPrefixes(r => (r.Stack, r.Value)));
            return Task.CompletedTask;
        });
    }

    /// <summary>Two lists of different lengths in one row cannot be walked together.</summary>
    [Fact]
    public async Task ListsOfDifferentLengthsAreRefused()
    {
        Sample[] rows = [new Sample(["a", "b"], ["x"], 1)];
        await WithFileAsync(rows, 1, async file =>
        {
            await Assert.ThrowsAsync<VortexSchemaException>(async () =>
                await file.Scan<Sample>().GroupByPrefixes(r => (r.Stack, r.Files)).Select(g => g.Count()).ToListAsync(Ct));
        });
    }

    /// <summary>
    /// Stacks from a few roots down a vocabulary that branches less as it goes deeper, as a program's calls do, written
    /// leaf first: some empty, the rest one to twelve frames, each function in one of two files.
    /// </summary>
    private static Sample[] Samples(int seed)
    {
        Random random = new Random(seed);
        Sample[] rows = new Sample[Rows];
        for (int i = 0; i < rows.Length; i++)
        {
            int depth = random.Next(20) == 0 ? 0 : 1 + random.Next(12);
            string[] stack = new string[depth];
            string[] files = new string[depth];
            int node = random.Next(3);
            for (int d = 0; d < depth; d++)
            {
                node = (node * 7) + random.Next(Math.Max(1, 4 - (d / 3)));
                stack[depth - 1 - d] = $"f{d}.{node % 97}";
                files[depth - 1 - d] = $"file{node % 2}.go";
            }

            rows[i] = new Sample(stack, files, 1 + random.Next(1_000));
        }

        return rows;
    }

    /// <summary>Rows whose lists keep, from the end <paramref name="from"/>, all but a few of the last one's elements, or of one list's alone.</summary>
    private static Sample[] Successive(int seed, ListEnd from)
    {
        Random random = new Random(seed);
        Sample[] rows = new Sample[4_000];
        List<string> stack = [];
        List<string> files = [];
        for (int i = 0; i < rows.Length; i++)
        {
            int kept = random.Next(50) == 0 ? random.Next(stack.Count + 1) : Math.Max(0, stack.Count - random.Next(5));
            stack.RemoveRange(kept, stack.Count - kept);
            files.RemoveRange(kept, files.Count - kept);
            for (int more = random.Next(5); more > 0 && stack.Count < 40; more--)
            {
                int name = random.Next(6);
                stack.Add(name < 3 ? $"f{name}" : $"Company.Product.Function{name}");
                files.Add($"file{random.Next(2)}.go");
            }

            if (files.Count > 0 && random.Next(10) == 0)
            {
                files[random.Next(files.Count)] = "moved.go";
            }

            string[] names = [.. stack];
            string[] places = [.. files];
            if (from == ListEnd.Last)
            {
                Array.Reverse(names);
                Array.Reverse(places);
            }

            rows[i] = new Sample(names, places, 1 + random.Next(1_000));
        }

        return rows;
    }

    /// <summary>Each prefix's rows, total, ending rows and self, by its elements in the list's order.</summary>
    private static Dictionary<string, Frame> Oracle(Sample[] rows, ListEnd from, Func<Sample, string[]> list)
    {
        Dictionary<string, Frame> frames = [];
        foreach (Sample row in rows)
        {
            string[] elements = list(row);
            for (int length = 0; length <= elements.Length; length++)
            {
                string[] prefix = from == ListEnd.First ? elements[..length] : elements[(elements.Length - length)..];
                string name = Name(prefix);
                bool ends = length == elements.Length;
                Frame known = frames.GetValueOrDefault(name);
                frames[name] = new Frame(
                    prefix, known.Rows + 1, known.Total + row.Value, known.EndingRows + (ends ? 1 : 0), known.Self + (ends ? row.Value : 0));
            }
        }

        return frames;
    }

    private static string[] Paired(Sample row) => [.. row.Stack.Zip(row.Files, static (f, file) => $"{f}@{file}")];


    private static string Name(ReadOnlyMemory<string> path) => string.Join('/', path.ToArray());

    private static async Task WithFileAsync<T>(T[] rows, int degree, Func<VortexFile, Task> body)
        where T : IVortexRecord<T>
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "prefix-groups");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"samples-{Environment.ProcessId}-{Guid.NewGuid():N}.vortex");
        try
        {
            // Small chunks, so that the scan is cut into parts that several lanes fold.
            VortexWriteOptions options = new VortexWriteOptions { BlockRows = 1_024, ChunkTargetBytes = 32 << 10 };
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<T>(path, options))
            {
                await writer.WriteAsync<T>(rows, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexSession session = VortexSession.Create(o => o.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            await body(file);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    [VortexRecord]
    public partial record struct Sample(string[] Stack, string[] Files, long Value);

    [VortexRecord]
    public partial record struct Frame(ReadOnlyMemory<string> Path, long Rows, long Total, long EndingRows, long Self);

    [VortexRecord]
    public partial record struct Placed(string?[] Names, long[] Lines, short[] Flags, long Value);

    [VortexRecord]
    public partial record struct PlacedFrame(ReadOnlyMemory<string?> Names, ReadOnlyMemory<long> Lines, ReadOnlyMemory<short> Flags, long Total, long Self);

    [VortexRecord]
    public partial record struct PairedFrame(ReadOnlyMemory<string> Path, ReadOnlyMemory<string> Files, long Total, long Self);
}
