// The rows a scan takes of chunks far longer than what it reads of them: a few rows of one, one batch of one, all of one. The
// decoders then decode the part of a dictionary, of runs or of a variant the rows need, or the whole of it once for every
// batch, and the answers are those of the rows written, whichever it is.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.IO;
using Vorticity.Scanning;
using Vorticity.Types.Variants;
using Xunit;

namespace Vorticity.Tests.Scan;

public sealed partial class PartialChunkReadTests
{
    private const int Count = 60_000;

    private static readonly DateTime Noon = new DateTime(2026, 12, 27, 12, 0, 0, DateTimeKind.Utc);

    internal static readonly Span[] Rows = [.. Enumerable.Range(0, Count).Select(Row)];

    /// <summary>The keys shredded: one of a single value, one in long runs, one of a dozen values, one of a value a row, a number, a decimal and one most rows lack.</summary>
    private static readonly VariantShredding Plan = VariantShredding.Object(
        ("env", VariantShredding.Primitive(VariantClass.String)),
        ("pod", VariantShredding.Primitive(VariantClass.String)),
        ("rare", VariantShredding.Primitive(VariantClass.Integer)),
        ("route", VariantShredding.Primitive(VariantClass.String)),
        ("score", VariantShredding.Primitive(VariantClass.Double)),
        ("status", VariantShredding.Primitive(VariantClass.Integer)),
        ("url", VariantShredding.Primitive(VariantClass.String)));

    private static readonly long[] Scattered = [3, 9_001, 9_002, 24_999, 25_000, 41_007, 59_999];

    /// <summary>Filters that keep a row, a few in one place, a few far apart, a run, a share of every batch, all and none.</summary>
    private static readonly (string Name, Func<Probe<Span>, Predicate> Filter, Func<Span, bool> Keeps)[] Questions =
    [
        ("one row", r => r.Id == 31_234, r => r.Id == 31_234),
        ("a few together", r => r.Id >= 20_000 & r.Id < 20_009, r => r.Id is >= 20_000 and < 20_009),
        ("a few far apart", r => r.Id.In(Scattered), r => Scattered.Contains(r.Id)),
        ("a trace", r => r.Trace == "trace 00777", r => r.Trace == "trace 00777"),
        ("a run", r => r.Pod == "pod 11", r => r.Pod == "pod 11"),
        ("a service", r => r.Service == "service 3", r => r.Service == "service 3"),
        ("a level", r => r.Level > 14_000, r => r.Level > 14_000),
        ("a key in runs", r => r.Attributes["pod"].AsString() == "pod 40", r => r.Attributes["pod"]?.AsString() == "pod 40"),
        ("a key of another class", r => r.Attributes["status"].AsString() == "gone", r => r.Attributes["status"]?.AsString() == "gone"),
        ("a key and a column", r => r.Attributes["route"].AsString() == "/r/5" & r.Id < 700, r => r.Attributes["route"]?.AsString() == "/r/5" && r.Id < 700),
        ("a key most lack", r => r.Attributes.Has("rare"), r => r.Attributes.Has("rare")),
        ("every row", r => r.Id >= 0, _ => true),
        ("none", r => r.Trace == "trace", _ => false),
    ];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Under each filter, over one lane and four, the records, a column in runs, a key in runs and a key of a dozen values, the
    /// whole variant beside a column, and the counts by the key and by the column are those of the rows written.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task WhateverPartOfItsChunksAFilterKeepsTheAnswersAreThoseOfTheRows(int lanes)
    {
        await using VortexSession session = VortexSession.Create(o => o.MaxDegreeOfParallelism = lanes);
        string path = await WriteAsync(session);
        try
        {
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            foreach ((string name, Func<Probe<Span>, Predicate> filter, Func<Span, bool> keeps) in Questions)
            {
                Span[] kept = [.. Rows.Where(keeps)];
                Same(name, kept.Select(Text), (await file.Scan<Span>().Where(filter).ToRecordsAsync(Ct).ToListAsync(Ct)).Select(Text));
                Same(name, kept.Select(r => r.Pod), await file.Scan<Span>().Where(filter).Select(r => r.Pod).ToListAsync(Ct));
                Same(
                    name,
                    kept.Select(r => (r.Id, r.Attributes.ToString())),
                    (await file.Scan<Span>().Where(filter).Select(r => (r.Id, r.Attributes)).As<Whole>().ToRecordsAsync(Ct).ToListAsync(Ct)).Select(r => (r.Id, r.Attributes.ToString())));
                Same(
                    name,
                    kept.Select(r => new Keys(r.Attributes["pod"]?.AsString(), r.Attributes["route"]?.AsString(), r.Attributes["status"]?.AsInt64())),
                    await file.Scan<Span>().Where(filter).Select(r => (r.Attributes["pod"].AsString(), r.Attributes["route"].AsString(), r.Attributes["status"].AsInt64())).As<Keys>().ToRecordsAsync(Ct).ToListAsync(Ct));
                Same(
                    name,
                    kept.GroupBy(r => (r.Service, Text: r.Attributes["status"]?.AsString(), Whole: r.Attributes["status"]?.AsInt64())).Select(g => new Group(g.Key.Service, g.Key.Text, g.Key.Whole, g.Count())).OrderBy(Text),
                    (await file.Scan<Span>().Where(filter).GroupBy(r => (r.Service, r.Attributes["status"].AsString(), r.Attributes["status"].AsInt64())).Select(g => (g.Key.Item1, g.Key.Item2, g.Key.Item3, g.Count())).As<Group>().ToRecordsAsync(Ct).ToListAsync(Ct)).OrderBy(Text));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>Rows taken by their places, one, many of one block, and a few all over the file, alone or under a filter.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task RowsTakenByTheirPlacesAreTheRowsThere(int lanes)
    {
        await using VortexSession session = VortexSession.Create(o => o.MaxDegreeOfParallelism = lanes);
        string path = await WriteAsync(session);
        try
        {
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Random random = new Random(5);
            long[][] takes =
            [
                [31_234],
                Scattered,
                [.. Enumerable.Range(8_100, 200).Select(i => (long)i)],
                [.. Enumerable.Range(0, 400).Select(_ => (long)random.Next(Count)).Distinct().Order()],
                [.. Enumerable.Range(0, Count).Where(i => i % 3 == 0).Select(i => (long)i)],
            ];
            foreach (long[] places in takes)
            {
                string name = $"{places.Length} places";
                Same(name, places.Select(p => Text(Rows[p])), (await file.Scan<Span>().Rows(places).ToRecordsAsync(Ct).ToListAsync(Ct)).Select(Text));
                Same(
                    name,
                    places.Select(p => Rows[p]).Where(r => r.Service == "service 3").Select(r => new Pods(r.Pod, r.Attributes["pod"]?.AsString())),
                    await file.Scan<Span>().Rows(places).Where(r => r.Service == "service 3").Select(r => (r.Pod, r.Attributes["pod"].AsString())).As<Pods>().ToRecordsAsync(Ct).ToListAsync(Ct));
            }
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    /// <summary>
    /// The first rows of an order: of the key the objects lie in, read backwards from their end, a chunk's last rows alone, and
    /// of a column they do not, whose keys of a variant are sorted as they are read, a key a row lacks and one of another class
    /// among them.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task TheFirstRowsOfAnOrderAreThoseOfTheRowsSorted(int lanes)
    {
        await using VortexSession session = VortexSession.Create(o => o.MaxDegreeOfParallelism = lanes);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await CreateAsync(store, session);
        await AppendAsync(dataset, Rows[..40_000]);
        await AppendAsync(dataset, Rows[40_000..]);
        foreach (int take in new[] { 1, 7, 3_000 })
        {
            foreach ((string name, Func<Probe<Span>, Predicate> filter, Func<Span, bool> keeps) in Questions)
            {
                string asked = $"{take} of {name}";
                Same(
                    asked,
                    Rows.Where(keeps).OrderByDescending(r => r.At).Take(take).Select(Text),
                    (await dataset.Scan<Span>().Where(filter).OrderByDescending(r => r.At).ToRecordsAsync(Ct).Take(take).ToListAsync(Ct)).Select(Text));
                Same(
                    asked,
                    Rows.Where(keeps).OrderByDescending(r => r.Took).Take(take).Select(r => new Slow(r.Took, r.Attributes["pod"]?.AsString(), r.Attributes["status"]?.AsInt64(), r.Attributes["rare"]?.AsInt64(), r.Pod)),
                    await dataset.Scan<Span>().Where(filter).OrderByDescending(r => r.Took).Select(r => (r.Took, r.Attributes["pod"].AsString(), r.Attributes["status"].AsInt64(), r.Attributes["rare"].AsInt64(), r.Pod)).Take(take).As<Slow>().ToRecordsAsync(Ct).ToListAsync(Ct));
                Same(
                    asked,
                    Rows.Where(keeps).OrderBy(r => r.Took).Take(take).Select(r => (r.Id, r.Attributes.ToString())),
                    (await dataset.Scan<Span>().Where(filter).OrderBy(r => r.Took).Select(r => (r.Id, r.Attributes)).Take(take).As<Whole>().ToRecordsAsync(Ct).ToListAsync(Ct)).Select(r => (r.Id, r.Attributes.ToString())));
            }
        }
    }

    /// <summary>
    /// A set of two datasets orders the rows of both, whole or bounded, and their keys of a variant with them, each file's
    /// shredded its own way.
    /// </summary>
    [Fact]
    public async Task ASetOrdersTheKeysOfItsMembersRows()
    {
        await using MemoryObjectStore first = new MemoryObjectStore();
        await using MemoryObjectStore second = new MemoryObjectStore();
        await using VortexDataset one = await CreateAsync(first, VortexSession.Default);
        await using VortexDataset two = await CreateAsync(second, VortexSession.Default, shredded: false);
        await AppendAsync(one, Rows[..3_000]);
        await AppendAsync(two, Rows[3_000..5_000]);
        VortexDatasetSet set = new VortexDatasetSet(one, two);
        Pace[] sorted = [.. Rows[..5_000].OrderByDescending(r => r.Took).Select(r => new Pace(r.Took, r.Attributes["pod"]?.AsString()))];
        Same("twenty", sorted.Take(20), await set.Scan<Span>().OrderByDescending(r => r.Took).Select(r => (r.Took, r.Attributes["pod"].AsString())).Take(20).As<Pace>().ToRecordsAsync(Ct).ToListAsync(Ct));

        // Whole, by the key both are sorted by: any other order of a set's rows is of the first of them alone.
        Same(
            "all",
            Rows[..5_000].Reverse().Select(r => new Pace(r.Took, r.Attributes["pod"]?.AsString())),
            await set.Scan<Span>().OrderByDescending(r => r.At).Select(r => (r.Took, r.Attributes["pod"].AsString())).As<Pace>().ToRecordsAsync(Ct).ToListAsync(Ct));
    }

    /// <summary>
    /// The paths an exact census lists, and the rows it says hold each, are those of the rows each filter keeps: counted from
    /// the shredding as it lies, and from the rows put back when the filter reads the variant itself.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task AnExactCensusCountsWhatTheRowsKeptHold(int lanes)
    {
        await using VortexSession session = VortexSession.Create(o => o.MaxDegreeOfParallelism = lanes);
        await using MemoryObjectStore store = new MemoryObjectStore();
        await using VortexDataset dataset = await CreateAsync(store, session);
        await AppendAsync(dataset, Rows[..25_000]);
        await AppendAsync(dataset, Rows[25_000..]);
        foreach ((string name, Func<Probe<Span>, Predicate> filter, Func<Span, bool> keeps) in Questions)
        {
            VariantPaths found = await dataset.Scan<Span>().Where(filter).PathsAsync(r => r.Attributes, new PathsOptions { Exact = true }, Ct);
            Assert.True(found.Exact && found.Complete, name);
            Same(
                name,
                Rows.Where(keeps).SelectMany(Held).GroupBy(path => path).Select(group => (group.Key, (long)group.Count())).OrderBy(path => path.Key, StringComparer.Ordinal),
                found.Select(path => (Key: $"{string.Join('/', path.Keys)}#{path.Class}", path.Rows)).OrderBy(path => path.Key, StringComparer.Ordinal));
        }

        static IEnumerable<string> Held(Span row) => row.Attributes.GetKeys()
            .Select(key => $"{key}#{row.Attributes[key]!.Value.Kind switch { VariantKind.String => VariantPathClass.String, VariantKind.Double => VariantPathClass.Double, _ => VariantPathClass.Integer }}")
            .Append($"#{VariantPathClass.Object}");
    }

    private static Span Row(int i)
    {
        List<(string, Variant)> keys = [("env", Variant.From("production, in the region of the west")), ("url", Variant.From($"https://shop.example/items/{i * 7_919L % 1_000_003}/reviews"))];
        if (i % 11 != 0)
        {
            keys.Add(("pod", Variant.From($"pod {i / 900}")));
        }

        keys.Add(("route", Variant.From($"/r/{(i * 31) % 12}")));
        keys.Add(("score", Variant.From(((i * 37) % 1_000) / 8.0)));
        if (i % 7 != 0)
        {
            keys.Add(("status", i % 97 == 0 ? Variant.From("gone") : Variant.From(200 + (i % 5))));
        }

        if (i % 6_011 == 5)
        {
            keys.Add(("rare", Variant.From(i)));
        }

        if (i % 13 == 0)
        {
            keys.Add(("left", Variant.From($"a key no chunk shreds, of row {i}")));
        }

        // Every duration of its own, in an order that has nothing of the rows'.
        long took = (i * 48_271L) % 1_000_003;
        return new Span(
            Noon.AddMilliseconds(i * 7L), i, $"trace {i / 9:D5}", $"service {(i / 40) % 6}", i % 17 == 0 ? null : $"pod {i / 1_200}", i % 5 == 0 ? null : i / 4.0, took,
            Variant.Object([.. keys]));
    }

    private static string Text(Span r) => $"{r.At.Ticks} {r.Id} {r.Trace} {r.Service} {r.Pod ?? "~"} {r.Level} {r.Took} {r.Attributes}";

    private static string Text(Group g) => g.ToString();

    private static void Same<T>(string name, IEnumerable<T> expected, IEnumerable<T> actual)
    {
        T[] wanted = [.. expected];
        T[] found = [.. actual];
        Assert.True(wanted.Length == found.Length, $"{name}: {found.Length} rows, {wanted.Length} expected");
        for (int i = 0; i < wanted.Length; i++)
        {
            Assert.True(EqualityComparer<T>.Default.Equals(wanted[i], found[i]), $"{name}, row {i}: {found[i]}, {wanted[i]} expected");
        }
    }

    internal static async Task<string> WriteAsync(VortexSession session)
    {
        string path = Path.Combine(Path.GetTempPath(), $"partial-chunks-{Guid.NewGuid():N}.vortex");
        VortexWriteOptions options = new VortexWriteOptions { ShreddedVariants = new Dictionary<string, VariantShredding> { [nameof(Span.Attributes)] = Plan } };
        await using VortexFileWriter writer = session.CreateWriter<Span>(path, options);
        await writer.WriteAsync<Span>(Rows, Ct);
        await writer.CompleteAsync(Ct);
        return path;
    }

    private static async Task AppendAsync(VortexDataset dataset, Span[] rows)
    {
        await using ObjectDraft draft = dataset.StartObject();
        await draft.Writer.WriteAsync<Span>(rows, Ct);
        await dataset.AppendAsync(draft, Ct);
    }

    private static ValueTask<VortexDataset> CreateAsync(IObjectStore store, VortexSession session, bool shredded = true) =>
        VortexDataset.CreateAsync(store, Span.Schema, new DatasetOptions
        {
            Session = session,
            Layout = new DatasetLayout { SortKey = [LayoutValue.Column(nameof(Span.At))] },
            Write = new VortexWriteOptions { ShreddedVariants = shredded ? new Dictionary<string, VariantShredding> { [nameof(Span.Attributes)] = Plan } : null },
        }, Ct);

    [VortexRecord]
    public partial record struct Span(DateTime At, long Id, string Trace, string Service, string? Pod, double? Level, long Took, Variant Attributes);

    [VortexRecord]
    public partial record struct Whole(long Id, Variant Attributes);

    [VortexRecord]
    public partial record struct Keys(string? Pod, string? Route, long? Status);

    [VortexRecord]
    public partial record struct Pods(string? Pod, string? Key);

    [VortexRecord]
    public partial record struct Group(string Service, string? Text, long? Status, long Rows);

    [VortexRecord]
    public partial record struct Slow(long Took, string? Pod, long? Status, long? Rare, string? Column);

    [VortexRecord]
    public partial record struct Pace(long Took, string? Pod);
}
