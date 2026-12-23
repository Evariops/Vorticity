// The granules a filter's sets keep of an object that says where its values lie, asked object by object: the set's values
// are encoded once a question, told apart by their hashes, in the order the filter gives them.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using Vorticity.Dataset;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Dataset;

public sealed class GranuleAlgebraTests
{
    /// <summary>
    /// 200 000 identifiers, half of them said twice: each is asked of an object's index once, in the order they first come.
    /// Told apart by a walk of those held, they compare ten billion pairs. The next object encodes none: it allocates
    /// its map of granules and no array a value.
    /// </summary>
    [Fact]
    public void ASetsValuesAreEncodedOnceForEveryObject()
    {
        FilterLiteral[] literals = [.. Enumerable.Range(0, 200_000).Select(static i => FilterLiteral.From($"trace-{(i * 7L) % 100_000:D8}"))];
        VortexExpr filter = Expr.In(Expr.Field("Id"), literals);
        DType schema = Schema();
        Asked first = new Asked();
        Stopwatch clock = Stopwatch.StartNew();
        ulong[]? granules = GranuleAlgebra.May(filter, schema, _ => first, first.Granules);
        clock.Stop();

        Assert.Equal([1UL], granules!);
        Assert.Equal(literals.Take(100_000).Select(static literal => Encoding.UTF8.GetString(literal.BytesValue)), first.Values.Select(Encoding.UTF8.GetString));
        Assert.True(clock.ElapsedMilliseconds < 10_000, $"{literals.Length} values took {clock.ElapsedMilliseconds} ms");

        Asked second = new Asked(keeps: false);
        long before = GC.GetAllocatedBytesForCurrentThread();
        GranuleAlgebra.May(filter, schema, _ => second, second.Granules);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(100_000, second.Count);
        Assert.True(allocated < 1_024, $"{allocated} bytes allocated");
    }

    /// <summary>
    /// A set asked of a column of another type is encoded for it: one filter over columns of 32 and 64 bits, then of the
    /// first again. A zero of a float is asked by its two encodings, once each, whichever of them the set says.
    /// </summary>
    [Fact]
    public void ASetIsEncodedAsEachColumnStoresIt()
    {
        InExpr set = (InExpr)Expr.In(Expr.Field("Id"), [FilterLiteral.From(7L), FilterLiteral.From(9L), FilterLiteral.From(7L)]);
        DTypeArena types = new DTypeArena();
        DType narrow = types.Primitive(PType.I32, Nullability.NonNullable);
        DType wide = types.Primitive(PType.I64, Nullability.NonNullable);
        foreach ((DType type, int width) in new[] { (narrow, 4), (wide, 8), (narrow, 4) })
        {
            List<byte[]> values = CountsAnswer.ValuesOf(set, type)!;
            Assert.Equal([7, 9], values.Select(static value => (int)value[0]));
            Assert.All(values, value => Assert.Equal(width, value.Length));
        }

        InExpr zeros = (InExpr)Expr.In(Expr.Field("Id"), [FilterLiteral.From(0.0), FilterLiteral.From(-0.0), FilterLiteral.From(1.5)]);
        List<byte[]> floats = CountsAnswer.ValuesOf(zeros, types.Primitive(PType.F64, Nullability.NonNullable))!;
        Assert.Equal([0L, long.MinValue, BitConverter.DoubleToInt64Bits(1.5)], floats.Select(static value => BitConverter.ToInt64(value)));
        Assert.Null(CountsAnswer.ValuesOf(new InExpr(Expr.Field("Id"), [FilterLiteral.From(7L), FilterLiteral.Null]), wide));
    }

    /// <summary>A disjunction whose first side keeps every granule asks nothing of its second, whose granules could not change it.</summary>
    [Fact]
    public void ADisjunctionOfAllGranulesAsksNoMore()
    {
        VortexExpr filter = Expr.Or(
            Expr.Gt(Expr.Field("Id"), Expr.Literal(FilterLiteral.From("b"))), Expr.Eq(Expr.Field("Id"), Expr.Literal(FilterLiteral.From("a"))));
        Asked asked = new Asked();
        Assert.Null(GranuleAlgebra.May(filter, Schema(), _ => asked, asked.Granules));
        Assert.Equal(0, asked.Count);
    }

    /// <summary>A schema of one column of text, <c>Id</c>.</summary>
    private static DType Schema()
    {
        DTypeArena types = new DTypeArena();
        return types.Struct([types.InternName("Id"u8)], [types.Utf8(Nullability.NonNullable)], Nullability.NonNullable);
    }

    /// <summary>An index of 64 granules whose first holds every value, that counts the values it is asked, and keeps them when it <paramref name="keeps"/>.</summary>
    private sealed class Asked(bool keeps = true) : IValueGranules
    {
        internal List<byte[]> Values { get; } = [];

        internal int Count { get; private set; }

        public int Granules => 64;

        public void OrValue(ReadOnlySpan<byte> value, Span<ulong> granules)
        {
            Count++;
            granules[0] |= 1;
            if (keeps)
            {
                Values.Add(value.ToArray());
            }
        }

        public bool TryOrPrefix(ReadOnlySpan<byte> prefix, Span<ulong> granules) => false;
    }
}
