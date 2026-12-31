// The best rows of an order, kept as the batches come: a value before the edge's, or the edge's own at an earlier place,
// whatever the order the batches' places come in. Integer rows past the first trim are judged on vectors against the edge
// (TopKeep.Beating): every case here crosses it, with values many rows share, nulls, and rows a selection leaves out.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Paging;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Aggregation;

public sealed class TopKeepTests
{
    private const int BatchRows = 1_000;
    private const int Batches = 40;
    private const int Keep = 100;

    public static TheoryData<bool, bool, bool> Cases => new TheoryData<bool, bool, bool>
    {
        { false, false, false },
        { true, false, false },
        { false, true, false },
        { true, true, true },
        { false, false, true },
        { true, true, false },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task KeepsTheBestRowsTiesToTheEarlierPlace(bool descending, bool nulls, bool selected)
    {
        Random random = new Random((descending ? 1 : 0) + (nulls ? 2 : 0) + (selected ? 4 : 0));

        // Values of few kinds, so that thousands of rows tie with the edge, signed; each batch at its own place.
        long?[] values = new long?[Batches * BatchRows];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = nulls && i % 17 == 0 ? null : random.Next(-25, 25);
        }

        int[] order = [.. Enumerable.Range(0, Batches)];
        random.Shuffle(order);
        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, nulls ? Nullability.Nullable : Nullability.NonNullable);
        List<long> kept = [];
        using (Work work = QueryMemoryBudget.Start(VortexSession.Default))
        await using (TopKeep top = new TopKeep(VortexSession.Default, nulls ? VortexType.Int64.Nullable : VortexType.Int64, descending, Keep, work))
        {
            foreach (int batch in order)
            {
                CanonicalArena arena = new CanonicalArena();
                VortexBuffer buffer = arena.Allocate(BatchRows * sizeof(long), sizeof(long), out Span<byte> bytes);
                Span<long> held = MemoryMarshal.Cast<byte, long>(bytes);
                bool[] valid = new bool[BatchRows];
                for (int row = 0; row < BatchRows; row++)
                {
                    long? value = values[(batch * BatchRows) + row];
                    held[row] = value ?? 0;
                    valid[row] = value is not null;
                }

                int node = arena.AddPrimitive(i64, BatchRows, nulls ? Bitmap(arena, valid) : Validity.NonNullable, PType.I64, buffer);
                ulong[] selection = selected ? Selection(batch) : [];
                await AddAsync(top, arena, node, selection, (long)batch * BatchRows);
            }

            kept.AddRange(await top.PlacesAsync(TestContext.Current.CancellationToken));
        }

        // The rows the order ranks first: a null last whichever the direction, a tie to the earlier place.
        IEnumerable<int> candidates = Enumerable.Range(0, values.Length).Where(i => !selected || (Selection(i / BatchRows)[(i % BatchRows) >> 6] >> (i % BatchRows & 63) & 1) != 0);
        List<long> expected = [.. candidates
            .OrderBy(i => values[i] is null)
            .ThenBy(i => descending ? -(values[i] ?? 0) : values[i] ?? 0)
            .ThenBy(i => i)
            .Take(Keep)
            .Select(i => (long)i)
            .Order()];
        Assert.Equal(expected, kept);
    }

    /// <summary>
    /// Float rows past the first trim are judged by their keys in the order against the edge's (TopKeep.FloatBeating):
    /// NaN after every number, so last ascending and first descending, both zeros one value, a null last either way.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public async Task KeepsTheBestFloatRowsAsTheOrderRanksThem(bool descending, bool nulls, bool selected)
    {
        Random random = new Random(8 + (descending ? 1 : 0) + (nulls ? 2 : 0) + (selected ? 4 : 0));
        double?[] values = new double?[Batches * BatchRows];
        for (int i = 0; i < values.Length; i++)
        {
            values[i] = nulls && i % 17 == 0 ? null
                : i % 23 == 0 ? double.NaN
                : i % 29 == 0 ? -0.0
                : i % 31 == 0 ? 0.0
                : random.Next(-12, 12) / 4.0;
        }

        int[] order = [.. Enumerable.Range(0, Batches)];
        random.Shuffle(order);
        DTypeArena types = new DTypeArena();
        DType f64 = types.Primitive(PType.F64, nulls ? Nullability.Nullable : Nullability.NonNullable);
        List<long> kept = [];
        using (Work work = QueryMemoryBudget.Start(VortexSession.Default))
        await using (TopKeep top = new TopKeep(VortexSession.Default, nulls ? VortexType.Float64.Nullable : VortexType.Float64, descending, Keep, work))
        {
            foreach (int batch in order)
            {
                CanonicalArena arena = new CanonicalArena();
                VortexBuffer buffer = arena.Allocate(BatchRows * sizeof(double), sizeof(double), out Span<byte> bytes);
                Span<double> held = MemoryMarshal.Cast<byte, double>(bytes);
                bool[] valid = new bool[BatchRows];
                for (int row = 0; row < BatchRows; row++)
                {
                    double? value = values[(batch * BatchRows) + row];
                    held[row] = value ?? 0;
                    valid[row] = value is not null;
                }

                int node = arena.AddPrimitive(f64, BatchRows, nulls ? Bitmap(arena, valid) : Validity.NonNullable, PType.F64, buffer);
                ulong[] selection = selected ? Selection(batch) : [];
                await AddAsync(top, arena, node, selection, (long)batch * BatchRows);
            }

            kept.AddRange(await top.PlacesAsync(TestContext.Current.CancellationToken));
        }

        IEnumerable<int> candidates = Enumerable.Range(0, values.Length).Where(i => !selected || (Selection(i / BatchRows)[(i % BatchRows) >> 6] >> (i % BatchRows & 63) & 1) != 0);
        List<long> expected = [.. candidates
            .OrderBy(i => values[i] is null)
            .ThenBy(i => values[i] is double v && double.IsNaN(v) != descending)
            .ThenBy(i => values[i] is double v && !double.IsNaN(v) ? (descending ? -v : v) : 0)
            .ThenBy(i => i)
            .Take(Keep)
            .Select(i => (long)i)
            .Order()];
        Assert.Equal(expected, kept);
    }

    /// <summary>
    /// Batches that come against the order, each of rows that beat every row before, trim the top by a sort of every row
    /// (TopKeep.Trim, by radix): the batches come at places that fall, and runs of equal values span two batches, so a
    /// tie between rows of two batches goes to the earlier place, not to the row that came first; nulls come last.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task KeepsTheBestRowsOfBatchesThatComeAgainstTheOrder(bool descending, bool nulls)
    {
        // The value at each place: batch k of the arrival lies at places (Batches - 1 - k) * BatchRows on, and its values
        // pass every value of the batches before it, a run of 1,500 equal values at a time.
        long?[] values = new long?[Batches * BatchRows];
        for (int k = 0; k < Batches; k++)
        {
            for (int row = 0; row < BatchRows; row++)
            {
                int place = ((Batches - 1 - k) * BatchRows) + row;
                long run = ((long)k * BatchRows + row) / 1_500;
                values[place] = nulls && place % 13 == 0 ? null : descending ? run : -run;
            }
        }

        DTypeArena types = new DTypeArena();
        DType i64 = types.Primitive(PType.I64, nulls ? Nullability.Nullable : Nullability.NonNullable);
        List<long> kept = [];
        using (Work work = QueryMemoryBudget.Start(VortexSession.Default))
        await using (TopKeep top = new TopKeep(VortexSession.Default, nulls ? VortexType.Int64.Nullable : VortexType.Int64, descending, Keep, work))
        {
            for (int k = 0; k < Batches; k++)
            {
                int start = (Batches - 1 - k) * BatchRows;
                CanonicalArena arena = new CanonicalArena();
                VortexBuffer buffer = arena.Allocate(BatchRows * sizeof(long), sizeof(long), out Span<byte> bytes);
                Span<long> held = MemoryMarshal.Cast<byte, long>(bytes);
                bool[] valid = new bool[BatchRows];
                for (int row = 0; row < BatchRows; row++)
                {
                    long? value = values[start + row];
                    held[row] = value ?? 0;
                    valid[row] = value is not null;
                }

                int node = arena.AddPrimitive(i64, BatchRows, nulls ? Bitmap(arena, valid) : Validity.NonNullable, PType.I64, buffer);
                await AddAsync(top, arena, node, [], start);
            }

            kept.AddRange(await top.PlacesAsync(TestContext.Current.CancellationToken));
        }

        List<long> expected = [.. Enumerable.Range(0, values.Length)
            .OrderBy(i => values[i] is null)
            .ThenBy(i => descending ? -(values[i] ?? 0) : values[i] ?? 0)
            .ThenBy(i => i)
            .Take(Keep)
            .Select(i => (long)i)
            .Order()];
        Assert.Equal(expected, kept);
    }

    /// <summary>The rows of <paramref name="node"/> that <paramref name="selection"/> keeps, all without one, the first at place <paramref name="start"/>.</summary>
    private static async Task AddAsync(TopKeep top, CanonicalArena arena, int node, ulong[] selection, long start)
    {
        using RecordBatch batch = RecordBatch.Over(arena, node, start, spare: null);
        if (selection.Length > 0)
        {
            VortexBuffer words = arena.Allocate(selection.Length * sizeof(ulong), sizeof(ulong), out Span<byte> bytes);
            MemoryMarshal.AsBytes<ulong>(selection).CopyTo(bytes);
            batch.Select(words, selection.Sum(static word => BitOperations.PopCount(word)));
        }

        await top.AddAsync(batch, node, start, TestContext.Current.CancellationToken);
    }

    /// <summary>The rows of batch <paramref name="batch"/> a selection keeps: two in three.</summary>
    private static ulong[] Selection(int batch)
    {
        ulong[] words = new ulong[(BatchRows + 63) / 64];
        for (int row = 0; row < BatchRows; row++)
        {
            if ((row + batch) % 3 != 0)
            {
                words[row >> 6] |= 1UL << (row & 63);
            }
        }

        return words;
    }

    private static Validity Bitmap(CanonicalArena arena, bool[] valid)
    {
        VortexBuffer bits = arena.Allocate((valid.Length + 7) / 8, 8, out Span<byte> bytes);
        bytes.Clear();
        for (int i = 0; i < valid.Length; i++)
        {
            if (valid[i])
            {
                bytes[i >> 3] |= (byte)(1 << (i & 7));
            }
        }

        DTypeArena types = new DTypeArena();
        return Validity.Bitmap(arena.AddBool(types.Bool(Nullability.NonNullable), valid.Length, Validity.NonNullable, bits, 0));
    }
}
