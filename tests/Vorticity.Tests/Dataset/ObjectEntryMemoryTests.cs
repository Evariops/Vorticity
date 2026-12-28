// What an entry keeps of the bytes it was read from: slices of its page, which holds them already and lives as long as the
// entries read from it, and no copy of its table of contents; a copy of its own where it is given a span; and an array of
// its own once it is changed.
using System;
using System.Linq;
using System.Runtime.InteropServices;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.Scanning;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class ObjectEntryMemoryTests
{
    private static readonly byte[] Table = [.. Enumerable.Range(0, 20_000).Select(static i => (byte)(i * 31))];
    private static readonly byte[] Last = [1, 7, 7, 7, 2];

    /// <summary>
    /// An entry with a table of contents of 20 kB, a last key and a vector, read where it lies in a page: the three are
    /// slices of the page, the parse allocates a fraction of the table, and the entry is the one written, to its bytes.
    /// </summary>
    [Fact]
    public void AnEntryReadFromAPageKeepsSlicesOfIt()
    {
        ObjectEntry written = Written();
        byte[] bytes = written.ToBytes();
        byte[] page = [.. new byte[13], .. bytes, .. new byte[29]];
        ReadOnlyMemory<byte> value = page.AsMemory(13, bytes.Length);
        _ = ObjectEntry.FromBytes(value);
        long before = GC.GetAllocatedBytesForCurrentThread();
        ObjectEntry read = ObjectEntry.FromBytes(value);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < Table.Length / 10, $"{allocated} bytes allocated to read an entry whose table of contents takes {Table.Length}");

        Assert.Same(page, ArrayOf(read.TableOfContents));
        Assert.Same(page, ArrayOf(read.LastKey));
        Assert.Same(page, ArrayOf(read.EncodedDeletions));
        Assert.Equal(Table, read.TableOfContents.ToArray());
        Assert.Equal(Last, read.LastKey.ToArray());
        Assert.Equal(written, read);
        Assert.Equal(written.GetHashCode(), read.GetHashCode());
        Assert.Equal(bytes, read.ToBytes());
    }

    /// <summary>
    /// An entry read from a span keeps one array of its own for its fields, which the table of contents and the last key are
    /// slices of: the span's bytes written over leave it as it was.
    /// </summary>
    [Fact]
    public void AnEntryReadFromASpanKeepsOneCopyOfItsFields()
    {
        ObjectEntry written = Written();
        byte[] bytes = written.ToBytes();
        byte[] lent = [.. bytes];
        ObjectEntry read = ObjectEntry.FromBytes(lent.AsSpan());
        Array.Fill(lent, (byte)0xFF);
        Assert.NotSame(lent, ArrayOf(read.TableOfContents));
        Assert.Same(ArrayOf(read.TableOfContents), ArrayOf(read.LastKey));
        Assert.Equal(written, read);
        Assert.Equal(bytes, read.ToBytes());
    }

    /// <summary>
    /// An entry read from a page and then changed keeps nothing of the page's fields: its table of contents and its last
    /// key are those of an array of its own, with a field a later library wrote behind them, which goes through every change.
    /// </summary>
    [Fact]
    public void AnEntryChangedKeepsItsOwnFieldsAndThoseOfALaterLibrary()
    {
        // The entry's bytes end with its fields, 12 bytes under their length: a field of tag 15 that says 42 goes after them.
        byte[] known = new ObjectEntry("data/a.vortex", new UInt128(1, 2), 100, 4_096, new UInt128(3, 4))
            .WithTableOfContents([9, 8, 7]).WithLastKey(Last).ToBytes();
        Assert.Equal(12, known[^13]);
        byte[] page = [.. known[..^13], 14, .. known[^12..], 15 << 3, 42];
        ObjectEntry read = ObjectEntry.FromBytes(page.AsMemory());
        Assert.Equal(page, read.ToBytes());

        ObjectEntry changed = read.WithArrival(1_800_000_000);
        Assert.NotSame(page, ArrayOf(changed.TableOfContents));
        Assert.Same(ArrayOf(changed.TableOfContents), ArrayOf(changed.LastKey));
        Assert.Equal([9, 8, 7], changed.TableOfContents.ToArray());
        Assert.Equal(Last, changed.LastKey.ToArray());
        byte[] rewritten = changed.ToBytes();
        Assert.Equal([15 << 3, 42], rewritten[^2..]);
        Assert.Equal(changed, ObjectEntry.FromBytes(rewritten.AsMemory()));
        Assert.NotEqual(read, changed);
    }

    /// <summary>The entries of a dataset summarise the same columns: each names them with the strings the one read before it holds.</summary>
    [Fact]
    public void EntriesNameTheirColumnsWithTheSameStrings()
    {
        ObjectSummaries written = ObjectSummaries.From(
            [.. Enumerable.Range(0, 22).Select(static i => new ColumnSummary(
                $"shared.column {i}", FilterLiteral.From((long)i), HasMin: true, FilterLiteral.From(i + 9L), HasMax: true, IsExact: true, NullCount: 3, HasNullCount: true))]);
        byte[] bytes = written.ToBytes();
        ObjectSummaries first = ObjectSummaries.FromBytes(bytes);
        ObjectSummaries second = ObjectSummaries.FromBytes(bytes);
        Assert.Equal(written, second);

        // All but those whose place another path took: the process keeps the last path read of each of 512 places.
        int shared = first.Columns.Zip(second.Columns).Count(static pair => ReferenceEquals(pair.First.Path, pair.Second.Path));
        Assert.InRange(shared, 12, 22);
    }

    /// <summary>Fields of no byte behind their mark, which no writer writes, are refused.</summary>
    [Fact]
    public void FieldsOfNoByteAreRefused()
    {
        byte[] bare = new ObjectEntry("data/a.vortex", new UInt128(1, 2), 100, 4_096, new UInt128(3, 4)).ToBytes();
        byte[] empty = [.. bare, 0, 0];
        Assert.Throws<CommitFormatException>(() => ObjectEntry.FromBytes(empty.AsMemory()));
        Assert.Throws<CommitFormatException>(() => ObjectEntry.FromBytes(empty.AsSpan()));
    }

    private static ObjectEntry Written() => new ObjectEntry("data/a.vortex", new UInt128(1, 2), 1_000, 4_096, new UInt128(3, 4))
        .WithTableOfContents(Table).WithLastKey(Last).WithArrival(1_800_000_000).WithDeletions(DeletionVector.Of([3, 4, 5, 90]));

    private static byte[] ArrayOf(ReadOnlyMemory<byte> bytes)
    {
        Assert.True(MemoryMarshal.TryGetArray(bytes, out ArraySegment<byte> segment));
        return segment.Array!;
    }
}
