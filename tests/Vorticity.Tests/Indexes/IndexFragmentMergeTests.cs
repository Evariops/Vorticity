using System.Collections.Generic;
using System.Linq;
using Vorticity.Indexes;
using Vorticity.Types.Variants;
using Vorticity.Writing;
using Xunit;

namespace Vorticity.Tests.Indexes;

/// <summary>
/// The identity of an entry on a key of a variant column, when fragments are added to a directory: its key and the class
/// its values are read as beside its kind, its column, its block length and its options. Two keys taken for one entry
/// would have the filter of the first answer for the second, and rows would be lost.
/// </summary>
public sealed class IndexFragmentMergeTests
{
    private const ulong Rows = 8 * 1_024;

    public static TheoryData<string, string[]?, bool> Others => new TheoryData<string, string[]?, bool>
    {
        { "another key", ["trace"], false },
        { "a key under the same first step", ["user", "id"], false },
        { "the same key in another class", ["user"], true },
        { "the whole column", null, false },
    };

    /// <summary>Two entries told apart by their key alone stand side by side, whether their blocks meet or not.</summary>
    [Theory]
    [MemberData(nameof(Others))]
    public void EntriesOfTwoKeysStayTwoEntries(string other, string[]? path, bool integers)
    {
        IndexEntry user = Entry(["user"], PathClass.String, 0, 4);
        PathClass? read = path is null ? null : integers ? PathClass.Integer : PathClass.String;
        foreach (ulong firstBlock in new ulong[] { 0, 4 })
        {
            IndexEntry added = Entry(path, read, firstBlock, 4);
            string?[] refusals = new string?[2];
            IndexDirectory merged = Merge(null, refusals, user, added);

            Assert.All(refusals, why => Assert.True(why is null, $"{other}, from block {firstBlock}: {why}"));
            Assert.Equal(2, merged.Entries.Count);
            Assert.Equal(["user"], merged.Entries[0].VariantPath!);
            Assert.Equal(PathClass.String, merged.Entries[0].VariantClass);
            Assert.Equal(path, merged.Entries[1].VariantPath);
            Assert.Equal(read, merged.Entries[1].VariantClass);
            Assert.All(merged.Entries, static entry => Assert.Single(entry.Runs));

            // Beside the file's own entry of the first key, the second's is no repeat of it.
            refusals = new string?[1];
            merged = Merge(Directory(user), refusals, added);
            Assert.Null(refusals[0]);
            Assert.Equal(2, merged.Entries.Count);
        }
    }

    /// <summary>Entries of one key in one class are one index: joined over disjoint blocks, refused over the same ones.</summary>
    [Fact]
    public void EntriesOfOneKeyAreOneEntry()
    {
        string?[] refusals = new string?[3];
        IndexDirectory merged = Merge(
            null, refusals, Entry(["user"], PathClass.String, 4, 4), Entry(["user"], PathClass.String, 0, 4), Entry(["user"], PathClass.String, 2, 4));

        Assert.Equal([0UL, 4UL], Assert.Single(merged.Entries).Runs.Select(static run => run.FirstBlock));
        Assert.Equal([null, null, "its bloom entry covers blocks another fragment covers"], refusals);
    }

    /// <summary>Each of <paramref name="entries"/> a fragment of its own, added to <paramref name="named"/>.</summary>
    private static IndexDirectory Merge(IndexDirectory? named, string?[] refusals, params IndexEntry[] entries)
    {
        IReadOnlyList<IndexDirectory?> fragments = [.. entries.Select(static entry => Directory(entry))];
        IndexDirectory? merged = IndexFragmentMerge.Merge(named, fragments, refusals, Rows, static entry => entry.Kind);
        Assert.NotNull(merged);
        return merged;
    }

    private static IndexDirectory Directory(IndexEntry entry) => new IndexDirectory(Rows, 0, WritePolicy.None, [entry]);

    private static IndexEntry Entry(string[]? path, PathClass? read, ulong firstBlock, uint blocks) =>
        new IndexEntry("bloom", [3], 1_024, [1], [new IndexRun(firstBlock, blocks, [], [])]) { VariantPath = path, VariantClass = read };
}
