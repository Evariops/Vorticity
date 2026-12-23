// An object's synopsis regions found by their column through the table made at the first lookup, as a scan of the list
// finds them: the first of a column wins, a column with none and one past every listed column have none. And a value's
// granules or-ed into a map from where the index keeps them, as a list or as a map of any length, against the granules
// drawn: every value's, in maps of several sizes around the vectors' width. And the values themselves, found one by one
// and by a prefix, against a walk of them.
using System;
using System.Collections.Generic;
using System.Linq;
using Vorticity.Indexes;
using Vorticity.Types.Variants;
using Xunit;

namespace Vorticity.Tests.Indexes;

public sealed class ContentsAndLocateTests
{
    [Fact]
    public void EachColumnsRegionIsTheFirstListedForIt()
    {
        List<(int Field, IndexSegment Region)> sheets = [(3, Region(30)), (0, Region(0)), (3, Region(31)), (7, Region(70))];
        ObjectContents contents = new ObjectContents([], [], 0, []) { Sheets = sheets, Counts = [(2, Region(20))] };
        Assert.Equal(Region(0), contents.SheetOf(0));
        Assert.Null(contents.SheetOf(1));
        Assert.Equal(Region(30), contents.SheetOf(3));
        Assert.Equal(Region(70), contents.SheetOf(7));
        Assert.Null(contents.SheetOf(8));
        Assert.Null(contents.SheetOf(-1));
        Assert.Equal(Region(20), contents.CountsOf(2));
        Assert.Null(contents.CountsOf(0));
        Assert.Null(contents.LocateOf(0));
    }

    // Contents read from bytes name regions by columns the file has: a region of a column past the chunk directories', as
    // a damaged or forged file would hold, refuses the contents, rather than size the table by column after it; one
    // within them reads back.
    [Theory]
    [InlineData("sheets")]
    [InlineData("counts")]
    [InlineData("sketches")]
    [InlineData("granule stats")]
    [InlineData("granule histograms")]
    [InlineData("locates")]
    public void ContentsNamingAColumnPastTheFilesDoNotRead(string kind)
    {
        foreach ((int field, bool reads) in ((int, bool)[])[(2, true), (3, false), (100_000_000, false), (int.MaxValue, false)])
        {
            List<(int Field, IndexSegment Region)> regions = [(0, Region(1)), (field, Region(2))];
            IndexSegment[] directories = [Region(10), Region(11), Region(12)];
            ObjectContents written = kind switch
            {
                "sheets" => new ObjectContents([1, 2, 3], [], 10, directories) { Sheets = regions },
                "counts" => new ObjectContents([1, 2, 3], [], 10, directories) { Counts = regions },
                "sketches" => new ObjectContents([1, 2, 3], [], 10, directories) { Sketches = regions },
                "granule stats" => new ObjectContents([1, 2, 3], [], 10, directories) { GranuleStats = regions },
                "granule histograms" => new ObjectContents([1, 2, 3], [], 10, directories) { GranuleHistograms = regions },
                _ => new ObjectContents([1, 2, 3], [], 10, directories) { Locates = regions },
            };

            ObjectContents? read = ObjectContents.From(written.ToBytes());
            Assert.Equal(reads, read is not null);
            if (read is not null)
            {
                IndexSegment? found = kind switch
                {
                    "sheets" => read.SheetOf(field),
                    "counts" => read.CountsOf(field),
                    "sketches" => read.SketchesOf(field),
                    "granule stats" => read.GranuleStatsOf(field),
                    "granule histograms" => read.GranuleHistogramsOf(field),
                    _ => read.LocateOf(field),
                };
                Assert.Equal(Region(2), found);
            }
        }
    }

    // A variant path's region by its column, key and class, scanned among few paths and through a table among many: the
    // first of a path wins, another class or column has none.
    [Theory]
    [InlineData(5)]
    [InlineData(40)]
    public void EachPathsRegionIsTheFirstListedForIt(int paths)
    {
        List<(int Field, string Key, PathClass Class, IndexSegment Region)> locates = [];
        for (int p = 0; p < paths; p++)
        {
            locates.Add((1, $"attr_{p:D3}", PathClass.String, Region(p)));
        }

        locates.Add((1, "attr_000", PathClass.String, Region(999)));
        locates.Add((1, "attr_000", PathClass.Integer, Region(500)));
        ObjectContents contents = new ObjectContents([], [], 0, []) { PathLocates = locates, PathGranuleStats = locates, PathSingleRows = [7, 8] };
        for (int p = 0; p < paths; p++)
        {
            Assert.Equal(Region(p), contents.PathLocateOf(1, $"attr_{p:D3}", PathClass.String));
        }

        Assert.Equal(Region(500), contents.PathLocateOf(1, "attr_000", PathClass.Integer));
        Assert.Null(contents.PathLocateOf(1, "attr_000", PathClass.Double));
        Assert.Null(contents.PathLocateOf(2, "attr_000", PathClass.String));
        Assert.Null(contents.PathLocateOf(1, "absent", PathClass.String));
        Assert.Equal((Region(1), 8L), contents.PathGranuleStatsOf(1, "attr_001", PathClass.String));
        Assert.Equal((Region(2), 0L), contents.PathGranuleStatsOf(1, "attr_002", PathClass.String));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(255)]
    [InlineData(257)]
    [InlineData(1_000)]
    [InlineData(4_133)]
    public void EachValuesGranulesAreOredIn(int granuleCount)
    {
        Random random = new Random(granuleCount);
        const int Values = 40;
        byte[]?[] values = new byte[]?[Values];
        int[] starts = new int[Values + 1];
        List<int> granules = [];
        List<HashSet<int>> expected = [];
        for (int v = 0; v < Values; v++)
        {
            values[v] = [(byte)'v', (byte)v];
            starts[v] = granules.Count;
            HashSet<int> mine = [];

            // A few granules, kept as a list, or many, kept as a map.
            int odds = v % 3 == 0 ? 50 : 3;
            for (int g = 0; g < granuleCount; g++)
            {
                if (random.Next(odds) == 0)
                {
                    granules.Add(g);
                    mine.Add(g);
                }
            }

            expected.Add(mine);
        }

        starts[Values] = granules.Count;
        byte[] bytes = ColumnLocate.ToBytes(granuleCount * 16L, 16, new ArrayValues(values), starts, granules.ToArray(), most: granuleCount);
        ColumnLocate locate = ColumnLocate.From(bytes) ?? throw new InvalidOperationException("The index does not read back.");
        for (int v = 0; v < Values; v++)
        {
            ulong[] map = new ulong[(granuleCount + 63) / 64];
            locate.Or(v, map);
            for (int g = 0; g < map.Length * 64; g++)
            {
                bool set = ((map[g >> 6] >> (g & 63)) & 1) != 0;
                Assert.True(expected[v].Contains(g) == set, $"value {v}, granule {g} of {granuleCount}: {set}");
            }
        }
    }

    /// <summary>
    /// Values that share all or part of the ones before them, the empty one and some that are the start of others among
    /// them: each is found at its place, one beside them at none, and a prefix finds the range a walk of them does.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(16)]
    [InlineData(1_003)]
    public void ValuesAndPrefixesAreFoundWhereAWalkFindsThem(int count)
    {
        Random random = new Random(count);
        for (int round = 0; round < 20; round++)
        {
            SortedSet<byte[]> distinct = new SortedSet<byte[]>(Comparer<byte[]>.Create(static (a, b) => a.AsSpan().SequenceCompareTo(b)));
            while (distinct.Count < count)
            {
                distinct.Add(Drawn(random));
            }

            byte[][] values = [.. distinct];
            byte[] region = ColumnLocate.ToBytes(64, 16, new ArrayValues(values), [.. Enumerable.Range(0, count + 1)], new int[count], most: 4);
            ColumnLocate locate = ColumnLocate.From(region) ?? throw new InvalidOperationException("The index does not read back.");
            Assert.Equal(count, locate.Count);
            int place = 0;
            foreach (ReadOnlySpan<byte> value in locate.Values)
            {
                Assert.Equal(values[place++], value);
            }

            Assert.Equal(count, place);
            for (int v = 0; v < count; v++)
            {
                Assert.Equal(v, locate.Find(values[v]));
            }

            for (int i = 0; i < 200; i++)
            {
                byte[] sought = Drawn(random);
                Assert.Equal(Array.FindIndex(values, value => value.AsSpan().SequenceEqual(sought)), locate.Find(sought));
                (int first, int end) = locate.Prefixed(sought);
                Assert.Equal(values.Count(value => value.AsSpan().StartsWith(sought)), end - first);
                Assert.All(values[first..end], value => Assert.True(value.AsSpan().StartsWith(sought)));
            }
        }

        // Few letters and a long run of one of them, so that values share much and start one another.
        static byte[] Drawn(Random random)
        {
            byte[] value = new byte[random.Next(12)];
            for (int i = 0; i < value.Length; i++)
            {
                value[i] = random.Next(4) == 0 ? (byte)random.Next(256) : (byte)'a';
            }

            return value;
        }
    }

    /// <summary>
    /// An index whose values do not ascend, or that shares more with the value before than it says, reads as none: a search
    /// goes by both.
    /// </summary>
    [Theory]
    [InlineData((byte)1, (byte)'c', true)]
    [InlineData((byte)1, (byte)'b', false)]
    [InlineData((byte)1, (byte)'a', false)]
    [InlineData((byte)3, (byte)'c', false)]
    public void AnIndexOutOfOrderReadsAsNone(byte shared, byte next, bool reads)
    {
        // The version, 64 rows in granules of 16, two values: "ab", then one of `shared` bytes of it and another, each in granule 0.
        byte[] region = [1, 64, 16, 2, 0, 2, (byte)'a', (byte)'b', 5, 0, shared, 1, next, 5, 0];
        Assert.Equal(reads, ColumnLocate.From(region) is not null);
    }

    private static IndexSegment Region(int at) => new IndexSegment((ulong)at * 4096, 4096, 0);
}
