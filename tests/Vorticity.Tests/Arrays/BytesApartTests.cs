// The bytes a decode reads and its result seldom does: given back as soon as nothing kept reads them, the batch's when a
// node does, through a buffer of its own, of its validity or of a node it holds.
using System;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Tests.Buffers;
using Vorticity.Types;
using Xunit;

namespace Vorticity.Tests.Arrays;

public sealed class BytesApartTests
{
    private const int Length = 1 << 20;

    private readonly DTypeArena _types = new DTypeArena();
    private readonly BlockPool _pool = new BlockPool();

    [Fact]
    public void BytesNoNodeReadsGoBackAtOnce()
    {
        CanonicalArena arena = Arena();
        BlockOwner apart = arena.RentApart(Length, 64);
        int copied = arena.AddPrimitive(_types.Primitive(PType.I32, Nullability.NonNullable), 4, Validity.NonNullable, PType.I32, arena.Allocate(16, 4));
        long before = _pool.ParkedBytes;
        arena.Settle(apart, [copied, -1]);
        Assert.Equal(before + Length, _pool.ParkedBytes);
    }

    [Fact]
    public void BytesOfADecodeThatFailedGoBack()
    {
        CanonicalArena arena = Arena();
        arena.Settle(arena.RentApart(Length, 64), [-1]);
        arena.Settle(arena.RentApart(Length, 64), []);
        Assert.Equal(Length, _pool.ParkedBytes);
    }

    /// <summary>The reader's values, its validity's bits, its texts' bytes and a field's of a struct each keep the block for the batch.</summary>
    [Theory]
    [InlineData("values")]
    [InlineData("validity")]
    [InlineData("texts")]
    [InlineData("field")]
    [InlineData("dictionary")]
    public void BytesANodeReadsAreTheBatchs(string reader)
    {
        CanonicalArena arena = Arena();
        BlockOwner apart = arena.RentApart(Length, 64);
        VortexBuffer bytes = apart.Buffer;
        apart.WritableSpan.Clear();
        DType ints = _types.Primitive(PType.I32, Nullability.NonNullable);
        int node = reader switch
        {
            "values" => arena.AddPrimitive(ints, 4, Validity.NonNullable, PType.I32, bytes.Slice(Length - 16, 16)),
            "validity" => arena.AddPrimitive(
                _types.Primitive(PType.I32, Nullability.Nullable), 4,
                Validity.Bitmap(arena.AddBool(_types.Bool(Nullability.NonNullable), 4, Validity.NonNullable, bytes.Slice(64, 1), 0)), PType.I32, arena.Allocate(16, 4)),
            "texts" => arena.AddVarBinView(_types.Utf8(Nullability.NonNullable), 1, Validity.NonNullable, arena.Allocate(16, 16), [bytes.Slice(0, 100)]),
            "field" => arena.AddStruct(
                _types.Struct((ReadOnlySpan<string>)["a"], [ints], Nullability.NonNullable), 4, Validity.NonNullable,
                [arena.AddPrimitive(ints, 4, Validity.NonNullable, PType.I32, bytes.Slice(0, 16))]),
            _ => arena.AddDictionary(
                ints, 4, Validity.NonNullable, arena.Allocate(16, 4),
                arena.AddPrimitive(ints, 2, Validity.NonNullable, PType.I32, bytes.Slice(4_096, 8))),
        };
        long before = _pool.ParkedBytes;
        arena.Settle(apart, [node]);
        Assert.Equal(before, _pool.ParkedBytes);

        // With the batch's other blocks, once it is read.
        arena.Reset();
        Assert.True(_pool.ParkedBytes >= before + Length, $"{_pool.ParkedBytes} bytes parked, {before} before");
    }

    private CanonicalArena Arena() => new CanonicalArena(16, TestAccount.Shared, _pool);
}
