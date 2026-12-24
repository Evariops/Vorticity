using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Vorticity.Compute;

/// <summary>
/// One vector register of <typeparamref name="T"/> at a width of this machine: what a loop over rows and their validity asks
/// of it, so that the loop is written once and compiled at 512, 256 and 128 bits.
/// </summary>
/// <typeparam name="TSelf">The register.</typeparam>
/// <typeparam name="T">A lane: an integer or a float of 1 to 8 bytes.</typeparam>
internal interface IRegister<TSelf, T>
    where TSelf : struct, IRegister<TSelf, T>
    where T : unmanaged
{
    /// <summary>Whether this machine has registers of the width, and spreads a word of rows over their lanes.</summary>
    static abstract bool IsAccelerated { get; }

    /// <summary>Lanes: a power of two up to 64.</summary>
    static abstract int Count { get; }

    static abstract TSelf Load(ref T from, nuint at);

    static abstract TSelf All(T value);

    /// <summary>All ones in each lane whose bit of the low <see cref="Count"/> of <paramref name="bits"/> is set, zeros in the others.</summary>
    static abstract TSelf Held(ulong bits);

    static abstract TSelf Min(TSelf a, TSelf b);

    static abstract TSelf Max(TSelf a, TSelf b);

    /// <summary>All ones in each lane where the two are equal: of a value with itself, the lanes that hold no NaN.</summary>
    static abstract TSelf Equal(TSelf a, TSelf b);

    static abstract TSelf And(TSelf a, TSelf b);

    static abstract TSelf Or(TSelf a, TSelf b);

    /// <summary><paramref name="a"/> without the bits of <paramref name="b"/>.</summary>
    static abstract TSelf Without(TSelf a, TSelf b);

    /// <summary><paramref name="a"/>'s lanes where <paramref name="held"/> is all ones, <paramref name="b"/>'s where it is zero.</summary>
    static abstract TSelf Select(TSelf held, TSelf a, TSelf b);

    /// <summary>Whether a bit of any lane is set.</summary>
    static abstract bool Any(TSelf value);

    /// <summary>The top bit of each lane, lane 0's lowest.</summary>
    static abstract ulong Bits(TSelf value);

    T Lane(int index);
}

/// <summary>512 bits, where the runtime takes them.</summary>
internal readonly struct Register512<T>(Vector512<T> value) : IRegister<Register512<T>, T>
    where T : unmanaged
{
    private readonly Vector512<T> _value = value;

    public static bool IsAccelerated => WordBytes.IsAccelerated && Vector512<T>.IsSupported;

    public static int Count => Vector512<T>.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> Load(ref T from, nuint at) => new(Vector512.LoadUnsafe(ref from, at));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> All(T value) => new(Vector512.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> Held(ulong bits) => new(WordBytes.Create().Lanes<T>(bits, 0));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> Min(Register512<T> a, Register512<T> b) => new(Vector512.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> Max(Register512<T> a, Register512<T> b) => new(Vector512.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> Equal(Register512<T> a, Register512<T> b) => new(Vector512.Equals(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> And(Register512<T> a, Register512<T> b) => new(a._value & b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> Or(Register512<T> a, Register512<T> b) => new(a._value | b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> Without(Register512<T> a, Register512<T> b) => new(Vector512.AndNot(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register512<T> Select(Register512<T> held, Register512<T> a, Register512<T> b) =>
        new(Vector512.ConditionalSelect(held._value, a._value, b._value));

    // As integers: the lanes of a mask read as floats are NaN, which compares equal to nothing.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Any(Register512<T> value) => value._value.AsUInt64() != Vector512<ulong>.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Bits(Register512<T> value) => value._value.ExtractMostSignificantBits();

    public T Lane(int index) => _value.GetElement(index);
}

/// <summary>256 bits, on x64 machines without 512-bit vectors.</summary>
internal readonly struct Register256<T>(Vector256<T> value) : IRegister<Register256<T>, T>
    where T : unmanaged
{
    private readonly Vector256<T> _value = value;

    public static bool IsAccelerated => Vector256.IsHardwareAccelerated && Avx2.IsSupported && Vector256<T>.IsSupported;

    public static int Count => Vector256<T>.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> Load(ref T from, nuint at) => new(Vector256.LoadUnsafe(ref from, at));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> All(T value) => new(Vector256.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> Held(ulong bits) => new(WordBytes.Lanes256<T>(bits));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> Min(Register256<T> a, Register256<T> b) => new(Vector256.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> Max(Register256<T> a, Register256<T> b) => new(Vector256.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> Equal(Register256<T> a, Register256<T> b) => new(Vector256.Equals(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> And(Register256<T> a, Register256<T> b) => new(a._value & b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> Or(Register256<T> a, Register256<T> b) => new(a._value | b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> Without(Register256<T> a, Register256<T> b) => new(Vector256.AndNot(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register256<T> Select(Register256<T> held, Register256<T> a, Register256<T> b) =>
        new(Vector256.ConditionalSelect(held._value, a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Any(Register256<T> value) => value._value.AsUInt64() != Vector256<ulong>.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Bits(Register256<T> value) => value._value.ExtractMostSignificantBits();

    public T Lane(int index) => _value.GetElement(index);
}

/// <summary>128 bits, on Arm and on x64 machines without AVX2.</summary>
internal readonly struct Register128<T>(Vector128<T> value) : IRegister<Register128<T>, T>
    where T : unmanaged
{
    private readonly Vector128<T> _value = value;

    public static bool IsAccelerated => WordBytes.IsAccelerated128 && Vector128<T>.IsSupported;

    public static int Count => Vector128<T>.Count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> Load(ref T from, nuint at) => new(Vector128.LoadUnsafe(ref from, at));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> All(T value) => new(Vector128.Create(value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> Held(ulong bits) => new(WordBytes.Lanes128<T>(bits));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> Min(Register128<T> a, Register128<T> b) => new(Vector128.Min(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> Max(Register128<T> a, Register128<T> b) => new(Vector128.Max(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> Equal(Register128<T> a, Register128<T> b) => new(Vector128.Equals(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> And(Register128<T> a, Register128<T> b) => new(a._value & b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> Or(Register128<T> a, Register128<T> b) => new(a._value | b._value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> Without(Register128<T> a, Register128<T> b) => new(Vector128.AndNot(a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Register128<T> Select(Register128<T> held, Register128<T> a, Register128<T> b) =>
        new(Vector128.ConditionalSelect(held._value, a._value, b._value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Any(Register128<T> value) => value._value.AsUInt64() != Vector128<ulong>.Zero;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Bits(Register128<T> value) => value._value.ExtractMostSignificantBits();

    public T Lane(int index) => _value.GetElement(index);
}
