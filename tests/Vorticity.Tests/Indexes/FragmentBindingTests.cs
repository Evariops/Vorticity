// An index fragment bound to one version of one file.
//
// WHAT IS HELD: a fragment records the file's length, identity, store token and XXH3-128; reading it
// reads no byte of the file beyond the tail the open already took; a file rewritten at the same
// length is refused by its identity, without a hash; a file without an identity is bound by its
// store token, which a touch breaks and a source without a path cannot give; a fragment that names
// neither is refused with the reason; and a byte changed under an unchanged identity passes
// every reader check and fails the recorded hash, which is what `VerifyIndexesAsync` compares.
using System;
using System.IO;
using System.IO.Hashing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Expressions;
using Vorticity.File;
using Vorticity.Indexes;
using Vorticity.IO;
using Vorticity.Scanning;
using Vorticity.Serialization.Schemas;
using Vorticity.Tests.Scan;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Indexes;

public sealed class FragmentBindingTests
{
    private const int Rows = 20_000;

    private static readonly DTypeArena Types = new DTypeArena();

    private static readonly DType Schema = Types.Struct(
        ["id"], [Types.Primitive(PType.I64, Nullability.NonNullable)], Nullability.NonNullable);

    private static readonly WritePolicy Policy = WritePolicy.None.For("id", IndexSpec.SortedRuns);

    private static long Id(int row) => (row * 7_919L) % 100_003;

    [Fact]
    public async Task AFragmentBindsByIdentityAndIsReadWithoutReadingTheFile()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        using Temp temp = new Temp();
        await WriteAsync(temp.Path, Guid.NewGuid());
        byte[] fragment = await FragmentAsync(temp.Path);

        // What it records.
        IndexDirectory recorded = await RecordedAsync(temp.Path, fragment);
        await using (VortexFile file = await VortexFile.OpenAsync(temp.Path, ct))
        {
            Assert.Equal((ulong)file.FileLength, recorded.FileLength);
            Assert.Equal(file.StoredIdentity, recorded.FileIdentity);
        }

        Assert.StartsWith("fs:", recorded.FileToken, StringComparison.Ordinal);
        Assert.Equal(XxHash128.HashToUInt128(await System.IO.File.ReadAllBytesAsync(temp.Path, ct)), recorded.FileHash);

        // Reading it reads nothing of the file past the open's own tail.
        CountingSource source = new CountingSource(MemoryMappedSegmentSource.Open(temp.Path));
        await using VortexFile counted = await VortexFile.OpenAsync(source, With(fragment), ct);
        int atOpen = source.Reads;
        IndexDirectory? directory = await counted.ReadIndexDirectoryAsync(ct);
        Assert.True(directory is not null, Assert.Single(counted.IndexFragmentRefusals));
        Assert.Equal(atOpen, source.Reads);

        // And it answers.
        VortexExpr equal = Expr.Eq(Expr.Field("id"), Expr.Literal(FilterLiteral.From(Id(4_321))));
        Assert.Equal(1, await counted.ScanBuilder().Where(equal).CountAsync(ct));
    }

    [Fact]
    public async Task AFileRewrittenAtTheSameLengthIsRefusedByItsIdentity()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        using Temp temp = new Temp();
        await WriteAsync(temp.Path, Guid.NewGuid());
        byte[] fragment = await FragmentAsync(temp.Path);
        long length = new FileInfo(temp.Path).Length;

        // The same rows written again: the same length, another version.
        await WriteAsync(temp.Path, Guid.NewGuid());
        Assert.Equal(length, new FileInfo(temp.Path).Length);

        CountingSource source = new CountingSource(MemoryMappedSegmentSource.Open(temp.Path));
        await using VortexFile file = await VortexFile.OpenAsync(source, With(fragment), ct);
        int atOpen = source.Reads;
        Assert.Null(await file.ReadIndexDirectoryAsync(ct));
        string refusal = Assert.Single(file.IndexFragmentRefusals)!;
        Assert.Contains("stale", refusal, StringComparison.Ordinal);
        Assert.Contains("version", refusal, StringComparison.Ordinal);
        Assert.Equal(atOpen, source.Reads);

        // The scan answers without it.
        VortexExpr equal = Expr.Eq(Expr.Field("id"), Expr.Literal(FilterLiteral.From(Id(4_321))));
        Assert.Equal(1, await file.ScanBuilder().Where(equal).CountAsync(ct));
    }

    [Fact]
    public async Task AFileWithoutAnIdentityIsBoundByItsStoreToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        using Temp temp = new Temp();
        await WriteWithoutIdentityAsync(temp.Path, ct);

        byte[] fragment = await FragmentAsync(temp.Path);
        IndexDirectory recorded = await RecordedAsync(temp.Path, fragment);
        Assert.Null(recorded.FileIdentity);
        Assert.Equal(IndexContainer.TokenOf(temp.Path), recorded.FileToken);

        await using (VortexFile bound = await VortexFile.OpenAsync(temp.Path, With(fragment), ct))
        {
            Assert.True(await bound.ReadIndexDirectoryAsync(ct) is not null, Assert.Single(bound.IndexFragmentRefusals));
        }

        // Without a path, there is no token to compare.
        await using (VortexFile unbound = await VortexFile.OpenAsync(MemoryMappedSegmentSource.Open(temp.Path), With(fragment), ct))
        {
            Assert.Null(await unbound.ReadIndexDirectoryAsync(ct));
            Assert.Contains("store token", Assert.Single(unbound.IndexFragmentRefusals), StringComparison.Ordinal);
        }

        // A touch changes the token: the heuristic refuses.
        System.IO.File.SetLastWriteTimeUtc(temp.Path, DateTime.UtcNow.AddMinutes(-5));
        await using VortexFile touched = await VortexFile.OpenAsync(temp.Path, With(fragment), ct);
        Assert.Null(await touched.ReadIndexDirectoryAsync(ct));
        Assert.Contains("heuristic", Assert.Single(touched.IndexFragmentRefusals), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOpenThatWantsAnIdentityRefusesAFragmentBoundByAStoreToken()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        using Temp foreign = new Temp();
        await WriteWithoutIdentityAsync(foreign.Path, ct);
        byte[] tokenBound = await FragmentAsync(foreign.Path);

        // The open still succeeds, and says why it left the fragment out.
        await using (VortexFile strict = await VortexFile.OpenAsync(foreign.Path, Strictly(tokenBound), ct))
        {
            Assert.Null(await strict.ReadIndexDirectoryAsync(ct));
            Assert.Contains("identity", Assert.Single(strict.IndexFragmentRefusals), StringComparison.Ordinal);
        }

        // A fragment bound by the identity is bound as before.
        using Temp owned = new Temp();
        await WriteAsync(owned.Path, Guid.NewGuid());
        await using VortexFile file = await VortexFile.OpenAsync(owned.Path, Strictly(await FragmentAsync(owned.Path)), ct);
        Assert.True(await file.ReadIndexDirectoryAsync(ct) is not null, string.Join("; ", file.IndexFragmentRefusals));

        static VortexOpenOptions Strictly(byte[] fragment) => new VortexOpenOptions
        {
            IndexFragments = [new IndexFragment(fragment, [])],
            IndexFragmentsNeedIdentity = true,
        };
    }

    [Fact]
    public async Task AFragmentThatNamesNeitherIdentityNorTokenIsRefusedWithItsReason()
    {
        Decoders.EnsureRegistered();
        using Temp temp = new Temp();
        await WriteAsync(temp.Path, Guid.NewGuid());
        IndexDirectory recorded = await RecordedAsync(temp.Path, await FragmentAsync(temp.Path));
        await using VortexFile file = await VortexFile.OpenAsync(temp.Path, TestContext.Current.CancellationToken);

        Assert.Null(IndexContainer.Unbound(recorded, file));
        IndexDirectory nothing = recorded with { FileIdentity = null, FileToken = null };
        Assert.Contains("neither", IndexContainer.Unbound(nothing, file), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AByteChangedUnderTheIdentityPassesTheReaderAndFailsTheRecordedHash()
    {
        // No reader computes the hash. A byte of data changed in place keeps the length and
        // the identity, so the fragment still binds; only the offline check sees it.
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        using Temp temp = new Temp();
        await WriteAsync(temp.Path, Guid.NewGuid());
        byte[] fragment = await FragmentAsync(temp.Path);

        await using (VortexFile whole = await VortexFile.OpenAsync(temp.Path, With(fragment), ct))
        {
            VortexIndexVerification clean = await whole.VerifyIndexesAsync(ct);
            Assert.True(clean.Holds);
            Assert.True(clean.FileHashHolds);
            Assert.True(clean.Held > 0);
        }

        // In place, one byte: a rewrite from the start would cut the file first, which Windows
        // refuses while the session keeps it mapped.
        byte[] bytes = await System.IO.File.ReadAllBytesAsync(temp.Path, ct);
        int at = bytes.Length / 3;
        using (Microsoft.Win32.SafeHandles.SafeFileHandle handle = System.IO.File.OpenHandle(temp.Path, FileMode.Open, FileAccess.Write))
        {
            RandomAccess.Write(handle, [(byte)(bytes[at] ^ 0x10)], at);
        }

        await using VortexFile file = await VortexFile.OpenAsync(temp.Path, With(fragment), ct);
        Assert.True(await file.ReadIndexDirectoryAsync(ct) is not null, Assert.Single(file.IndexFragmentRefusals));
        VortexIndexVerification changed = await file.VerifyIndexesAsync(ct);
        Assert.False(changed.FileHashHolds);
        Assert.False(changed.Holds);
        Assert.Empty(changed.Torn);
    }

    // Regions of a few dozen bytes lie end to end in a file: a verification that read each by itself waited for a remote store
    // as many times.
    [Fact]
    public async Task RegionsThatLieEndToEndAreReadTogether()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        using Temp temp = new Temp();
        await WriteAsync(temp.Path, Guid.NewGuid(), Policy);
        Api.CountingSource source = new Api.CountingSource(MemoryMappedSegmentSource.Open(temp.Path));
        await using VortexFile file = await VortexSession.Default.OpenAsync(source, cancellationToken: ct);
        await file.ReadIndexDirectoryAsync(ct);
        int before = source.Ranges.Length;
        VortexIndexVerification verified = await file.VerifyIndexesAsync(ct);
        Assert.True(verified.Holds);
        Assert.True(verified.Held > 1, $"{verified.Held} regions");
        Assert.Equal(1, source.Ranges.Length - before);
    }

    // The regions lie end to end and are read together; each is judged on its own bytes, and the one that is torn named alone.
    [Fact]
    public async Task RegionsReadTogetherAreEachJudgedOnTheirOwnBytes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        using Temp temp = new Temp();
        await WriteAsync(temp.Path, Guid.NewGuid());
        byte[] fragment = await FragmentAsync(temp.Path);
        IndexSegment[] regions = [.. (await RecordedAsync(temp.Path, fragment)).Entries.SelectMany(entry => entry.Runs).SelectMany(run => run.Payload)
            .Where(region => region.Checksum is not null).OrderBy(region => region.Offset)];
        Assert.True(regions.Length > 1, $"{regions.Length} regions");
        foreach (IndexSegment region in regions)
        {
            foreach (ulong at in (ulong[])[region.Offset, region.Offset + region.Length - 1])
            {
                byte[] torn = (byte[])fragment.Clone();
                torn[at] ^= 0x5A;
                await using VortexFile file = await VortexFile.OpenAsync(temp.Path, With(torn), ct);
                VortexIndexVerification verified = await file.VerifyIndexesAsync(ct);
                Assert.Equal(regions.Length - 1, verified.Held);
                Assert.EndsWith(FormattableString.Invariant($"region {region.Offset}+{region.Length}"), Assert.Single(verified.Torn), StringComparison.Ordinal);
            }
        }
    }

    /// <summary>
    /// A trailer whose directory starts 8 bytes short of 2^64 and is 16 bytes long sums to 8, inside the fragment: the sum
    /// passed the check, and the offset, cast to a long, was negative when the directory was sliced. Compared without a
    /// sum, it is refused with its reason, as a directory outside the fragment is.
    /// </summary>
    [Fact]
    public async Task AFragmentWhoseTrailerWrapsPastTheEndIsRefusedWithItsReason()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        Decoders.EnsureRegistered();
        using Temp temp = new Temp();
        await WriteAsync(temp.Path, Guid.NewGuid());
        byte[] fragment = await FragmentAsync(temp.Path);
        Span<byte> trailer = fragment.AsSpan(fragment.Length - IndexContainer.TrailerSize);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(trailer, ulong.MaxValue - 7);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(trailer[8..], 16);

        await using VortexFile file = await VortexFile.OpenAsync(temp.Path, With(fragment), ct);
        await file.ReadIndexDirectoryAsync(ct);
        Assert.Contains("outside", Assert.Single(file.IndexFragmentRefusals), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------------------ helpers

    private static VortexOpenOptions With(byte[] fragment) =>
        new VortexOpenOptions { Read = new VortexReadOptions { IndexFragments = [fragment] } };

    /// <summary>
    /// A fragment over the whole file, bound as the retired sidecar was: by its identity, the file
    /// system's token, and the hash of its bytes, which this indexer knows because it read them.
    /// </summary>
    private static async Task<byte[]> FragmentAsync(string path)
    {
        UInt128 hash = XxHash128.HashToUInt128(await System.IO.File.ReadAllBytesAsync(path));
        await using VortexFile file = await VortexFile.OpenAsync(path);
        IndexFragment fragment = await VortexFileIndexer.BuildFragmentAsync(
            file, Policy, new RowRange(0, file.RowCount), IndexContainer.TokenOf(path), hash,
            new VortexWriteOptions { IndexBudgetPerMille = 1_000_000 });

        // The runs outweigh this small file's compressed data: a budget of the data's size abandons
        // them, and a fragment with no entry would bind and prove nothing.
        Assert.All(fragment.Reports, report => Assert.Equal(IndexOutcome.Built, report.Outcome));
        return fragment.Bytes.ToArray();
    }

    /// <summary>The directory a fragment holds, as written.</summary>
    private static async Task<IndexDirectory> RecordedAsync(string path, byte[] fragment)
    {
        ReadOnlySpan<byte> trailer = fragment.AsSpan(fragment.Length - IndexContainer.TrailerSize);
        long offset = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(trailer);
        int length = (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(trailer[8..]);
        await using VortexFile file = await VortexFile.OpenAsync(path);
        Assert.True(IndexDirectory.TryParse(
            fragment.AsSpan((int)offset, length), (ulong)file.RowCount, (ulong)offset, out IndexDirectory? directory, out string? reason), reason);
        return directory!;
    }

    private sealed class Temp : IDisposable
    {
        internal string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"vorticity-fragment-{Guid.NewGuid():N}.vortex");

        public void Dispose() => System.IO.File.Delete(Path);
    }

    /// <summary>Counts what goes through a source.</summary>
    private sealed class CountingSource(ISegmentReader inner) : ISegmentReader
    {
        internal int Reads { get; private set; }

        public ValueTask<long> GetLengthAsync(CancellationToken cancellationToken) => inner.GetLengthAsync(cancellationToken);

        public ValueTask<SegmentOwner> ReadAsync(SegmentSpec spec, CancellationToken cancellationToken)
        {
            Reads++;
            return inner.ReadAsync(spec, cancellationToken);
        }

        public ValueTask ReadManyAsync(SegmentRequestSet requests, CancellationToken cancellationToken)
        {
            Reads += requests.Count;
            return inner.ReadManyAsync(requests, cancellationToken);
        }

        public ValueTask<SegmentOwner> ReadRangeAsync(long offset, int length, int alignment, CancellationToken cancellationToken)
        {
            Reads++;
            return inner.ReadRangeAsync(offset, length, alignment, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>
    /// A file of this writer's shape whose identity entry is renamed, one byte: to a reader it is a
    /// file from another writer, with a metadata key it does not know.
    /// </summary>
    private static async Task WriteWithoutIdentityAsync(string path, CancellationToken ct)
    {
        await WriteAsync(path, Guid.NewGuid());
        byte[] bytes = await System.IO.File.ReadAllBytesAsync(path, ct);
        int key = bytes.AsSpan().LastIndexOf(FileIdentity.MetadataKeyUtf8);
        Assert.True(key > 0);
        bytes[key + FileIdentity.MetadataKeyUtf8.Length - 1] = (byte)'Y';
        await System.IO.File.WriteAllBytesAsync(path, bytes, ct);
        await using VortexFile foreign = await VortexFile.OpenAsync(path, ct);
        Assert.Null(foreign.StoredIdentity);
    }

    private static async Task WriteAsync(string path, Guid identity, WritePolicy? policy = null)
    {
        VortexWriteOptions options = new VortexWriteOptions
        {
            RowBlockSize = 1_024,
            WritePolicy = policy ?? WritePolicy.None,
            IndexBudgetPerMille = 1_000_000,
            Identity = identity,
        };
        await using VortexFileWriter writer = VortexFileWriter.Create(path, Schema, options);
        CanonicalArena arena = new CanonicalArena();
        try
        {
            VortexBuffer buffer = arena.Allocate(Rows * sizeof(long), sizeof(long), out Span<byte> bytes);
            Span<long> values = MemoryMarshal.Cast<byte, long>(bytes);
            for (int i = 0; i < Rows; i++)
            {
                values[i] = Id(i);
            }

            int column = arena.AddPrimitive(Schema.GetField(0), Rows, Validity.NonNullable, PType.I64, buffer);
            using RecordBatch batch = new RecordBatch(arena, arena.AddStruct(Schema, Rows, Validity.NonNullable, [column]), 0);
            await writer.WriteAsync(batch);
            await writer.CompleteAsync();
        }
        finally
        {
            arena.Reset();
        }
    }
}
