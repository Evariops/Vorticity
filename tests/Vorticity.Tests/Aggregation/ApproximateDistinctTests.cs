// Approximate distinct counts: exact while few, within a few standard errors past them, the same
// registers and estimate whatever the order of the values and merges and whatever the form a sketch
// passed through, and the same counts from a group by at every degree.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Types;
using Vorticity.Types.Numerics;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed partial class ApproximateDistinctTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Four standard errors of a sketch of 2^14 registers: 1.04 / 128 each.</summary>
    private const double Tolerance = 4 * 1.04 / 128;

    /// <summary>
    /// The inline XXH3 of a value of 1, 2, 4, 8 or 16 bytes is the library's, bit for bit, over values drawn at random
    /// and at the ends of each width: a sketch's registers are the same whichever made them, here or in a file.
    /// </summary>
    [Fact]
    public void AShortValuesHashIsTheLibrarys()
    {
        Assert.True(ShortHash.Agrees);
        Random random = new Random(61);
        byte[] bytes = new byte[16];
        for (int round = 0; round < 20_000; round++)
        {
            random.NextBytes(bytes);
            if (round < 4)
            {
                bytes.AsSpan().Fill(round switch { 0 => (byte)0, 1 => (byte)0xFF, 2 => (byte)0x80, _ => (byte)0x7F });
            }

            Assert.Equal(System.IO.Hashing.XxHash3.HashToUInt64(bytes.AsSpan(0, 1)), ShortHash.Of1(bytes[0]));
            Assert.Equal(System.IO.Hashing.XxHash3.HashToUInt64(bytes.AsSpan(0, 2)), ShortHash.Of2(BitConverter.ToUInt16(bytes, 0)));
            Assert.Equal(System.IO.Hashing.XxHash3.HashToUInt64(bytes.AsSpan(0, 4)), ShortHash.Of4(BitConverter.ToUInt32(bytes, 0)));
            Assert.Equal(System.IO.Hashing.XxHash3.HashToUInt64(bytes.AsSpan(0, 8)), ShortHash.Of8(BitConverter.ToUInt64(bytes, 0)));
            Assert.Equal(System.IO.Hashing.XxHash3.HashToUInt64(bytes), ShortHash.Of16(BitConverter.ToUInt64(bytes, 0), BitConverter.ToUInt64(bytes, 8)));
        }
    }

    [Fact]
    public void ACountIsExactWhileFewAndCloseAfter()
    {
        CardinalitySketch few = new CardinalitySketch();
        for (int i = 0; i < 200; i++)
        {
            few.Add(Hash(i % 50));
        }

        Assert.True(few.IsExact);
        Assert.Equal(50, few.Estimate());

        foreach (int distinct in (int[])[100, 1_000, 10_000, 100_000, 1_000_000])
        {
            CardinalitySketch sketch = new CardinalitySketch();
            for (int i = 0; i < distinct; i++)
            {
                sketch.Add(Hash(i));
                sketch.Add(Hash(i));
            }

            double error = Math.Abs(sketch.Estimate() - distinct) / (double)distinct;
            Assert.True(error <= Tolerance, $"{distinct} distinct values counted {sketch.Estimate()}");
        }
    }

    /// <summary>
    /// Values cut into parts, merged in shuffled orders, each written and read back: the same words and
    /// the same estimate as one sketch fed every value, whether the parts stayed exact, sparse or dense.
    /// </summary>
    [Fact]
    public void MergesKeepTheSameRegistersWhateverTheirOrder()
    {
        Random random = new Random(5);
        foreach (int distinct in (int[])[40, 900, 50_000])
        {
            CardinalitySketch whole = new CardinalitySketch();
            List<int> values = [.. Enumerable.Range(0, distinct * 2).Select(i => i % distinct)];
            foreach (int value in values)
            {
                whole.Add(Hash(value));
            }

            for (int trial = 0; trial < 3; trial++)
            {
                List<CardinalitySketch> parts = [.. Enumerable.Range(0, 9).Select(_ => new CardinalitySketch())];
                foreach (int value in values)
                {
                    parts[random.Next(parts.Count)].Add(Hash(value));
                }

                CardinalitySketch merged = new CardinalitySketch();
                foreach (CardinalitySketch part in parts.OrderBy(_ => random.Next()))
                {
                    List<long> words = [];
                    part.Write(words.Add);
                    int at = 0;
                    merged.Merge(CardinalitySketch.Read(() => words[at++]));
                }

                Assert.Equal(Words(whole), Words(merged));
                Assert.Equal(whole.Estimate(), merged.Estimate());
            }
        }
    }

    /// <summary>
    /// A sketch of every register, met whole by sketches of each form, in memory and encoded, and raised by many hashes at
    /// once: the registers, and the form, that adding every value one at a time makes.
    /// </summary>
    [Fact]
    public void RegistersRaisedTogetherAreThoseOfTheValuesOneAtATime()
    {
        foreach (int mine in (int[])[0, 3, 64, 65, 700, 1_100, 30_000])
        {
            foreach (int theirs in (int[])[1_200, 9_000, 400_000])
            {
                CardinalitySketch whole = Of(Enumerable.Range(0, mine).Concat(Enumerable.Range(20_000, theirs)));
                CardinalitySketch other = Of(Enumerable.Range(20_000, theirs));
                Assert.True(other.IsDense);

                CardinalitySketch merged = Of(Enumerable.Range(0, mine));
                merged.Merge(other);
                Assert.Equal(Words(whole), Words(merged));
                Assert.Equal(whole.Estimate(), merged.Estimate());
                Assert.Equal(merged.CountedBytes, merged.Bytes);

                System.Buffers.ArrayBufferWriter<byte> encoded = new System.Buffers.ArrayBufferWriter<byte>();
                other.Encode(encoded);
                CardinalitySketch read = Of(Enumerable.Range(0, mine));
                read.MergeEncoded(encoded.WrittenSpan);
                Assert.Equal(Words(whole), Words(read));
                Assert.Equal(read.CountedBytes, read.Bytes);

                if (Of(Enumerable.Range(0, mine)) is { IsDense: true } dense)
                {
                    dense.RaiseAll([.. Enumerable.Range(20_000, theirs).Select(Hash)]);
                    Assert.Equal(Words(whole), Words(dense));
                }
            }
        }

        // The extremes of a hash: every bit past the index clear, and set.
        CardinalitySketch one = Of(Enumerable.Range(0, 30_000));
        CardinalitySketch all = Of(Enumerable.Range(0, 30_000));
        ulong[] extremes = [0, ulong.MaxValue, 1UL << 13, 1UL << 14, 5UL << 50, (5UL << 50) | 1];
        foreach (ulong hash in extremes)
        {
            one.Add(hash);
        }

        all.RaiseAll(extremes);
        Assert.Equal(Words(one), Words(all));

        static CardinalitySketch Of(IEnumerable<int> values)
        {
            CardinalitySketch sketch = new CardinalitySketch();
            foreach (int value in values)
            {
                sketch.Add(Hash(value));
            }

            return sketch;
        }
    }

    // Every register's rank in its bytes but few of them set, which no sketch writes: merged as the few it says, a table's. A
    // rank no hash gives is refused before any register is raised.
    [Fact]
    public void ADenseSketchOfFewRegistersIsMergedAsTheFewItSays()
    {
        byte[] encoded = new byte[1 + (1 << CardinalitySketch.Precision)];
        encoded[0] = 2;
        encoded[1 + 77] = 9;
        encoded[^1] = 51;
        CardinalitySketch sketch = new CardinalitySketch();
        sketch.MergeEncoded(encoded);
        Assert.False(sketch.IsDense);
        Assert.Equal([1, 2, (77 << 8) | 9, (16_383 << 8) | 51], Words(sketch));

        encoded[1 + 200] = 52;
        CardinalitySketch refused = new CardinalitySketch();
        Assert.Contains("register 200 has rank 52", Assert.Throws<VortexFormatException>(() => refused.MergeEncoded(encoded)).Message, StringComparison.Ordinal);
        Assert.Equal(0, refused.Estimate());
    }

    /// <summary>
    /// The sketches of a slot over values of every width, by rows and by ranges, against each value hashed alone into its
    /// group's: nulls, a selection of half the rows, of few and of none, a float's zeros and NaNs one value each.
    /// </summary>
    [Fact]
    public void ASlotsSketchesAreThoseOfItsValuesHashedAlone()
    {
        Check(StorageKind.Primitive, PType.I8, random => (sbyte)random.Next(-128, 128));
        Check(StorageKind.Primitive, PType.U16, random => (ushort)random.Next(65_536));
        Check(StorageKind.Primitive, PType.I32, random => random.Next(100_000));
        Check(StorageKind.Primitive, PType.I64, random => random.NextInt64(1L << 40));
        Check(StorageKind.Primitive, PType.F16, random => random.Next(9) switch { 0 => Half.NaN, 1 => Half.NegativeZero, 2 => Half.Zero, _ => (Half)(random.Next(4_000) / 8.0) });
        Check(StorageKind.Primitive, PType.F32, random => random.Next(9) switch { 0 => -float.NaN, 1 => -0f, 2 => 0f, 3 => float.NaN, _ => random.NextSingle() });
        Check(StorageKind.Primitive, PType.F64, random => random.Next(9) switch { 0 => -double.NaN, 1 => -0d, 2 => 0d, 3 => double.NaN, _ => random.NextDouble() });
        Check(StorageKind.Decimal, default, random => new Int128((ulong)random.Next(3), (ulong)random.NextInt64()));

        static void Check<TValue>(StorageKind kind, PType type, Func<Random, TValue> value)
            where TValue : unmanaged
        {
            const int Rows = 3_010;
            Random random = new Random(3);
            FixedCardinalitySlot<TValue> slot = new FixedCardinalitySlot<TValue>(kind);
            Dictionary<int, CardinalitySketch> expected = [];
            for (int batch = 1; batch <= 8; batch++)
            {
                CanonicalArena arena = new CanonicalArena();
                TValue[] values = new TValue[Rows];
                bool[] taken = new bool[Rows];
                bool nulls = batch % 2 == 0;
                int one = (batch / 2) switch { 0 => 0, 1 => 2, 2 => 20, _ => 0 };
                Vorticity.Buffers.VortexBuffer bits = arena.Allocate((Rows + 7) / 8, 8, out Span<byte> valid);
                ulong[] selection = one == 0 ? [] : new ulong[(Rows + 63) / 64];
                valid.Clear();
                for (int row = 0; row < Rows; row++)
                {
                    values[row] = value(random);
                    taken[row] = true;
                    if (nulls && random.Next(10) == 0)
                    {
                        taken[row] = false;
                    }
                    else
                    {
                        valid[row >> 3] |= (byte)(1 << (row & 7));
                    }

                    if (one > 0 && random.Next(one) == 0)
                    {
                        selection[row >> 6] |= 1UL << (row & 63);
                    }
                    else if (one > 0)
                    {
                        taken[row] = false;
                    }
                }

                Validity validity = !nulls
                    ? Validity.NonNullable
                    : Validity.Bitmap(arena.AddBool(new DTypeArena().Bool(Nullability.NonNullable), Rows, Validity.NonNullable, bits, 0));
                Vorticity.Buffers.VortexBuffer data = arena.Allocate(Rows * System.Runtime.CompilerServices.Unsafe.SizeOf<TValue>(), 16, out Span<byte> bytes);
                System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()).CopyTo(bytes);
                Nullability nullability = nulls ? Nullability.Nullable : Nullability.NonNullable;
                int node = kind == StorageKind.Decimal
                    ? arena.AddDecimal(new DTypeArena().Decimal(38, 0, nullability), Rows, validity, DecimalStorageType.I128, 38, 0, data)
                    : arena.AddPrimitive(new DTypeArena().Primitive(type, nullability), Rows, validity, type, data);

                // Forty groups of some rows each, one of nearly all, one of a few in the middle of a word, one of every row but few taken.
                int[] groups = [.. Enumerable.Range(0, Rows).Select(_ => random.Next(40))];
                BatchInput input = new BatchInput(batch, arena, node, Rows, selection);
                slot.EnsureGroups(43);
                slot.StepRows(input, groups);
                slot.StepRange(input, 70, 3_009, 40);
                slot.StepRange(input, 130, 133, 41);
                slot.StepRange(input, 0, Rows, 42);
                slot.StepRange(input, 64, 64, 42);
                for (int row = 0; row < Rows; row++)
                {
                    if (taken[row])
                    {
                        ulong hash = CardinalitySlot.Hash(BytesOf(values[row]));
                        Of(groups[row]).Add(hash);
                        Of(42).Add(hash);
                        if (row is >= 70 and < 3_009)
                        {
                            Of(40).Add(hash);
                        }

                        if (row is >= 130 and < 133)
                        {
                            Of(41).Add(hash);
                        }
                    }
                }
            }

            for (int group = 0; group < 43; group++)
            {
                Assert.Equal(Of(group).Estimate(), slot.Result(group));
                if (slot.Held(group) is { } sketch)
                {
                    Assert.Equal(Words(Of(group)), Words(sketch));
                    Assert.Equal(sketch.CountedBytes, sketch.Bytes);
                }
            }

            CardinalitySketch Of(int group)
            {
                if (!expected.TryGetValue(group, out CardinalitySketch? sketch))
                {
                    expected[group] = sketch = new CardinalitySketch();
                }

                return sketch;
            }
        }

        static byte[] BytesOf<TValue>(TValue value)
            where TValue : unmanaged =>
            value switch
            {
                double d => BitConverter.GetBytes(double.IsNaN(d) ? double.NaN : d == 0 ? 0d : d),
                float f => BitConverter.GetBytes(float.IsNaN(f) ? float.NaN : f == 0 ? 0f : f),
                Half h => BitConverter.GetBytes(Half.IsNaN(h) ? Half.NaN : h == Half.Zero ? Half.Zero : h),
                _ => System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<TValue>(in value)).ToArray(),
            };
    }

    /// <summary>A group by's approximate counts of a number and a text, close to the exact ones and the same at every degree.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(14)]
    public async Task AGroupsApproximateCountsAreCloseAndTheSameAtEveryDegree(int degree)
    {
        (Visit[] rows, string path) = await Fixture.Async;
        await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
        await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);

        List<KeyCounts> found = [];
        await foreach (KeyCounts row in file.Scan<Visit>().GroupBy(r => r.Site)
            .Select(g => (g.Key, g.ApproximateCountDistinct(r => r.User), g.ApproximateCountDistinct(r => r.Page), g.CountDistinct(r => r.User)))
            .As<KeyCounts>().ToRecordsAsync(Ct))
        {
            found.Add(row);
        }

        Dictionary<int, (HashSet<long> Users, HashSet<string> Pages)> exact = [];
        foreach (Visit row in rows)
        {
            if (!exact.TryGetValue(row.Site, out var sets))
            {
                sets = ([], []);
                exact[row.Site] = sets;
            }

            sets.Users.Add(row.User);
            sets.Pages.Add(row.Page);
        }

        // Each group's sketches made here, a value's bytes hashed at each row: the query's estimates are theirs exactly,
        // whether a page's text came from a dictionary, hashed once an entry, or row by row.
        Dictionary<int, (CardinalitySketch Users, CardinalitySketch Pages)> sketches = [];
        foreach (Visit row in rows)
        {
            if (!sketches.TryGetValue(row.Site, out var held))
            {
                held = (new CardinalitySketch(), new CardinalitySketch());
                sketches[row.Site] = held;
            }

            held.Users.Add(CardinalitySlot.Hash(BitConverter.GetBytes(row.User)));
            held.Pages.Add(CardinalitySlot.Hash(System.Text.Encoding.UTF8.GetBytes(row.Page)));
        }

        Assert.Equal(exact.Count, found.Count);
        foreach (KeyCounts row in found)
        {
            (HashSet<long> users, HashSet<string> pages) = exact[row.Site];
            Assert.Equal(users.Count, row.Users);
            Assert.InRange(row.ApproximateUsers, users.Count * (1 - Tolerance), users.Count * (1 + Tolerance));
            Assert.InRange(row.ApproximatePages, pages.Count * (1 - Tolerance), pages.Count * (1 + Tolerance));
            Assert.Equal(sketches[row.Site].Users.Estimate(), row.ApproximateUsers);
            Assert.Equal(sketches[row.Site].Pages.Estimate(), row.ApproximatePages);
        }

        // Every degree gives the counts degree 1 gives.
        await using VortexSession one = VortexSession.Create(options => options.MaxDegreeOfParallelism = 1);
        await using VortexFile alone = await one.OpenAsync(path, cancellationToken: Ct);
        long all = await alone.Scan<Visit>().AggregateAsync(a => a.ApproximateCountDistinct(r => r.User), Ct);
        Assert.Equal(all, await file.Scan<Visit>().AggregateAsync(a => a.ApproximateCountDistinct(r => r.User), Ct));
        Assert.InRange(all, exact.Values.SelectMany(s => s.Users).Distinct().Count() * (1 - Tolerance), exact.Values.SelectMany(s => s.Users).Distinct().Count() * (1 + Tolerance));
    }

    /// <summary>
    /// Thirty thousand groups of one to eight distinct values each, every value met two or three times, a number and a text:
    /// each group's approximate counts are its exact ones, at every degree, whether the lanes' groups held their first
    /// values in line or had sketched them past four, and whatever lane met which.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    [InlineData(14)]
    public async Task ManySmallGroupsCountExactlyAtEveryDegree(int degree)
    {
        Random random = new Random(14);
        List<Visit> rows = [];
        for (int site = 0; site < 30_000; site++)
        {
            int distinct = 1 + random.Next(8);
            for (int value = 0; value < distinct; value++)
            {
                for (int seen = 0; seen < 2 + random.Next(2); seen++)
                {
                    rows.Add(new Visit(site, (site * 31L) + value, $"/page/{(site * 7) + value}"));
                }
            }
        }

        Visit[] shuffled = [.. rows.OrderBy(_ => random.Next())];
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-approximate-small-{Guid.NewGuid():N}.vortex");
        try
        {
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Visit>(path))
            {
                await writer.WriteAsync<Visit>(shuffled, Ct);
                await writer.CompleteAsync(Ct);
            }

            await using VortexSession session = VortexSession.Create(options => options.MaxDegreeOfParallelism = degree);
            await using VortexFile file = await session.OpenAsync(path, cancellationToken: Ct);
            Dictionary<int, int> exact = rows.GroupBy(static r => r.Site).ToDictionary(static g => g.Key, static g => g.Select(static r => r.User).Distinct().Count());
            int groups = 0;
            await foreach (KeyCounts row in file.Scan<Visit>().GroupBy(r => r.Site)
                .Select(g => (g.Key, g.ApproximateCountDistinct(r => r.User), g.ApproximateCountDistinct(r => r.Page), g.CountDistinct(r => r.User)))
                .As<KeyCounts>().ToRecordsAsync(Ct))
            {
                Assert.Equal(exact[row.Site], row.Users);
                Assert.Equal(row.Users, row.ApproximateUsers);
                Assert.Equal(row.Users, row.ApproximatePages);
                groups++;
            }

            Assert.Equal(exact.Count, groups);
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    // Hashes held in line, none to four, written and encoded as an exact sketch of them, with no sketch made: the same words
    // and the same bytes as the sketch they would make, which reads back to the same count.
    [Fact]
    public void FirstHashesWriteAndEncodeAsTheExactSketchOfThem()
    {
        for (int count = 0; count <= 4; count++)
        {
            ulong[] hashes = [.. Enumerable.Range(0, count).Select(i => Hash(1_000 + (i * 37))).Order()];
            CardinalitySketch sketch = new CardinalitySketch();
            foreach (ulong hash in hashes)
            {
                sketch.Add(hash);
            }

            System.Buffers.ArrayBufferWriter<byte> encoded = new System.Buffers.ArrayBufferWriter<byte>();
            sketch.Encode(encoded);
            byte[] exact = new byte[CardinalitySketch.ExactBytes(count)];
            Assert.Equal(encoded.WrittenSpan.ToArray(), exact.AsSpan(0, CardinalitySketch.EncodeExact(hashes, exact)).ToArray());

            SpillBuffer spill = SpillBuffer.Writing(null);
            CardinalitySketch.WriteExact(hashes, spill);
            Assert.Equal(Words(sketch), [.. System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(spill.Written.Span).ToArray()]);
            Assert.Equal(count, CardinalitySketch.Read(new SpillWords(spill.Written).Next).Estimate());
        }
    }

    /// <summary>The words of a spill, handed out one at a time.</summary>
    private sealed class SpillWords(ReadOnlyMemory<byte> written)
    {
        private int _at;

        internal long Next() => System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(written.Span[(8 * _at++)..]);
    }

    private static ulong Hash(int value) => CardinalitySlot.Hash(BitConverter.GetBytes((long)value));

    private static List<long> Words(CardinalitySketch sketch)
    {
        List<long> words = [];
        sketch.Write(words.Add);
        return words;
    }

    private static class Fixture
    {
        internal static readonly Task<(Visit[] Rows, string Path)> Async = WriteAsync();

        private static async Task<(Visit[], string)> WriteAsync()
        {
            Random random = new Random(13);
            Visit[] rows = [.. Enumerable.Range(0, 300_000).Select(i => new Visit(random.Next(20), random.Next(i % 3 == 0 ? 50 : 40_000), $"/page/{random.Next(5_000)}"))];
            string path = Path.Combine(Path.GetTempPath(), $"vorticity-approximate-{Guid.NewGuid():N}.vortex");
            await using (VortexFileWriter writer = VortexSession.Default.CreateWriter<Visit>(path))
            {
                await writer.WriteAsync<Visit>(rows, default);
                await writer.CompleteAsync(default);
            }

            return (rows, path);
        }
    }

    [VortexRecord]
    public partial record struct Visit(int Site, long User, string Page);

    [VortexRecord]
    public partial record struct KeyCounts(int Site, long ApproximateUsers, long ApproximatePages, long Users);
}
