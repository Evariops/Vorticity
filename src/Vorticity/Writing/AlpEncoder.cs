using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Arrays.Decoders.Compressed;
using Vorticity.Compute;
using Vorticity.Types;

namespace Vorticity.Writing;

/// <summary>
/// One column encoded with ALP: the exponents, the integers, and the exceptions. A float with few
/// significant digits scales to a small integer that bit-packs like any other, and the encoder's
/// whole job is choosing the pair of exponents; a value is encoded only when decoding its integer
/// reproduces the original bit pattern exactly, and every other value is carried verbatim as a
/// patch, which is what turns a lossy transform into a lossless encoding. The comparison is bitwise
/// on purpose: <c>-0.0</c> must not round-trip to <c>+0.0</c> and a NaN must not round-trip to a
/// different NaN, or the writer would silently change values that compare equal without being the
/// same.
/// </summary>
internal readonly struct AlpPlan
{
    private readonly Block<byte> _encoded;
    private readonly Block<int> _patchIndices;
    private readonly Block<byte> _patchValues;
    private readonly int _patchWidth;

    private AlpPlan(
        byte exponentE, byte exponentF, Block<byte> encoded, int encodedLength, PType encodedPType,
        Block<int> patchIndices, Block<byte> patchValues, int patchCount, int patchWidth, long encodedSize)
    {
        ExponentE = exponentE;
        ExponentF = exponentF;
        _encoded = encoded;
        EncodedLength = encodedLength;
        EncodedPType = encodedPType;
        _patchIndices = patchIndices;
        _patchValues = patchValues;
        PatchCount = patchCount;
        _patchWidth = patchWidth;
        EncodedSize = encodedSize;
    }

    /// <summary>The <c>10^e</c> exponent, applied at encode and undone at decode.</summary>
    internal byte ExponentE { get; }

    /// <summary>The <c>10^-f</c> exponent.</summary>
    internal byte ExponentF { get; }

    /// <summary>The encoded integers, little-endian, one per row; not to be read once given back.</summary>
    internal ReadOnlySpan<byte> Encoded => _encoded.AsSpan(0, EncodedLength);

    /// <summary>How many bytes of the block the integers occupy.</summary>
    internal int EncodedLength { get; }

    /// <summary>Their physical type: <c>i32</c> for f32, <c>i64</c> for f64.</summary>
    internal PType EncodedPType { get; }

    /// <summary>The rows that could not be represented, ascending.</summary>
    internal ReadOnlySpan<int> PatchIndices => _patchIndices.AsSpan(0, PatchCount);

    /// <summary>Their original values, at the column's own float width; not to be read once handed on.</summary>
    internal ReadOnlySpan<byte> PatchValues => _patchValues.AsSpan(0, PatchCount * _patchWidth);

    /// <summary>How many rows are patches.</summary>
    internal int PatchCount { get; }

    /// <summary>The estimated size of this encoding once the integers are bit-packed.</summary>
    internal long EncodedSize { get; }

    /// <summary>
    /// The patch values' block and the bytes of it that are values, at the column's own float
    /// width, for the one caller that hands them on to be given back.
    /// </summary>
    internal (Block<byte> Values, int Length) PatchValueRental => (_patchValues, PatchCount * _patchWidth);

    /// <summary>
    /// Hands back the rentals no one has taken over: the integers unless
    /// <paramref name="encodedBack"/>, the patch indices, the patch values unless
    /// <paramref name="valuesHanded"/>.
    /// </summary>
    /// <param name="encodedBack">Whether the integers went back already.</param>
    /// <param name="valuesHanded">Whether the patch values passed to someone who gives them back.</param>
    /// <remarks>
    /// A plan is a value, so what it owns is given back by the one party that consumes it, once:
    /// the encoder that writes it, or the chooser for a plan nothing will write.
    /// </remarks>
    internal void Release(bool encodedBack = false, bool valuesHanded = false)
    {
        if (!encodedBack)
        {
            ReturnEncoded();
        }

        Blocks.Return(_patchIndices);
        if (!valuesHanded)
        {
            Blocks.Return(_patchValues);
        }
    }

    /// <summary>Hands the integers back to the pool, once they live somewhere else.</summary>
    internal void ReturnEncoded() => Blocks.Return(_encoded);

    /// <summary>The largest <c>e</c> each width searches: 10^18 is the last power of ten an i64 holds.</summary>
    private const int MaxExponentDouble = 18;

    /// <summary>The same for f32, bounded by i32.</summary>
    private const int MaxExponentSingle = 10;

    /// <summary>Values the exponent search looks at, in runs, however long the column is.</summary>
    private const int SampleSize = 64;

    /// <summary>The length of each run, so the sample sees locality rather than a stride.</summary>
    private const int SampleBlock = 8;

    /// <summary>What an ALP node costs beyond its data: the node, its metadata, two patch children.</summary>
    private const int Overhead = 512;

    /// <summary>
    /// Encodes a float column, or returns null when ALP does not pay.
    /// </summary>
    /// <param name="arena">The arena holding the column.</param>
    /// <param name="nodeIndex">A canonical Primitive node of F32 or F64.</param>
    /// <param name="plain">What the column costs written as it is.</param>
    /// <returns>The plan, or null.</returns>
    internal static AlpPlan? TryBuild(CanonicalArena arena, int nodeIndex, long plain)
    {
        CanonicalNode node = arena.GetNode(nodeIndex);
        return node.PType switch
        {
            PType.F64 => BuildDouble(arena, node, plain),
            PType.F32 => BuildSingle(arena, node, plain),
            _ => null,
        };
    }

    private static AlpPlan? BuildDouble(CanonicalArena arena, CanonicalNode node, long plain)
    {
        int rows = node.Length;
        ReadOnlySpan<double> values = MemoryMarshal.Cast<byte, double>(node.Values.Span)[..rows];
        ValidityMask mask = ValidityMask.From(arena, node.Validity);

        (int e, int f) = BestExponentsDouble(values, mask, rows);

        // The integers go straight into the bytes the plan will carry, so a candidate never builds
        // the column twice. Leaving the rental uninitialized is safe because every slot is written
        // before it is read: the loop writes the valid unpatched rows and `FillGaps` writes the
        // invalid and the patched ones, which is what `FillGaps` is for. It is rented for the same
        // reason as the patch buffers below: every float column is priced with ALP whether or not
        // ALP wins, and these integers are the column itself, so a losing candidate would otherwise
        // hand the heap a whole copy of it. The rental goes back when the plan is refused here, or
        // when the writer has laid the integers in the arena.
        int encodedLength = rows * sizeof(long);
        Block<byte> encodedBytes = Blocks.Rent<byte>(encodedLength);
        Span<long> encoded = MemoryMarshal.Cast<byte, long>(encodedBytes.AsSpan());

        // The patch buffers are rented and sized for the worst case, which is every row a patch. A
        // `List` that grows by doubling is cheap when ALP fits and ruinous when it does not: a
        // column built to defeat ALP turns every row into a patch, and the two lists reallocating
        // their way up dominate the write. Rented, so the worst case costs the pool and not the
        // heap.
        Block<int> indices = Blocks.Rent<int>(rows);
        Block<double> patches = Blocks.Rent<double>(rows);
        bool kept = false;
        try
        {
            int patchCount = EncodeRows(values, mask, rows, e, f, encoded, indices, patches);
            long size = Estimate<long>(encoded, patchCount, sizeof(double), sizeof(long));
            if (size + Overhead >= plain)
            {
                return null;
            }

            AlpPlan plan = new AlpPlan(
                (byte)e, (byte)f, encodedBytes, encodedLength, PType.I64,
                RentedCopy<int>(indices.AsSpan(0, patchCount)),
                RentedCopy<byte>(MemoryMarshal.AsBytes(patches.AsSpan(0, patchCount))),
                patchCount, sizeof(double), size);
            kept = true;
            return plan;
        }
        finally
        {
            Blocks.Return(indices);
            Blocks.Return(patches);
            if (!kept)
            {
                Blocks.Return(encodedBytes);
            }
        }
    }

    private static AlpPlan? BuildSingle(CanonicalArena arena, CanonicalNode node, long plain)
    {
        int rows = node.Length;
        ReadOnlySpan<float> values = MemoryMarshal.Cast<byte, float>(node.Values.Span)[..rows];
        ValidityMask mask = ValidityMask.From(arena, node.Validity);

        (int e, int f) = BestExponentsSingle(values, mask, rows);

        int encodedLength = rows * sizeof(int);
        Block<byte> encodedBytes = Blocks.Rent<byte>(encodedLength);
        Span<int> encoded = MemoryMarshal.Cast<byte, int>(encodedBytes.AsSpan());
        Block<int> indices = Blocks.Rent<int>(rows);
        Block<float> patches = Blocks.Rent<float>(rows);
        bool kept = false;
        try
        {
            int patchCount = EncodeRows(values, mask, rows, e, f, encoded, indices, patches);
            long size = Estimate<int>(encoded, patchCount, sizeof(float), sizeof(int));
            if (size + Overhead >= plain)
            {
                return null;
            }

            AlpPlan plan = new AlpPlan(
                (byte)e, (byte)f, encodedBytes, encodedLength, PType.I32,
                RentedCopy<int>(indices.AsSpan(0, patchCount)),
                RentedCopy<byte>(MemoryMarshal.AsBytes(patches.AsSpan(0, patchCount))),
                patchCount, sizeof(float), size);
            kept = true;
            return plan;
        }
        finally
        {
            Blocks.Return(indices);
            Blocks.Return(patches);
            if (!kept)
            {
                Blocks.Return(encodedBytes);
            }
        }
    }

    /// <summary>
    /// The exponents a sample of <paramref name="values"/>, none null, prices cheapest: the pair ALP
    /// encodes them at, with <c>e</c> below 18.
    /// </summary>
    internal static (int E, int F) BestExponents(ReadOnlySpan<double> values) =>
        BestExponentsDouble(values, ValidityMask.NonNullable, values.Length);

    /// <inheritdoc cref="BestExponents(ReadOnlySpan{double})"/>
    internal static (int E, int F) BestExponents(ReadOnlySpan<float> values) =>
        BestExponentsSingle(values, ValidityMask.NonNullable, values.Length);

    /// <summary>
    /// Encodes <paramref name="values"/>, none null, at <paramref name="e"/> and <paramref name="f"/>:
    /// each value's integer into <paramref name="encoded"/> where decoding it, times <c>10^f</c> then
    /// <c>10^-e</c>, gives the value's very bits, else its row into <paramref name="indices"/> and the
    /// value into <paramref name="patches"/>, both of a row a value at least, its slot then taking the
    /// first integer kept. The patches' count.
    /// </summary>
    internal static int Encode(ReadOnlySpan<double> values, int e, int f, Span<long> encoded, Span<int> indices, Span<double> patches) =>
        EncodeRows(values, ValidityMask.NonNullable, values.Length, e, f, encoded, indices, patches);

    /// <inheritdoc cref="Encode(ReadOnlySpan{double}, int, int, Span{long}, Span{int}, Span{double})"/>
    internal static int Encode(ReadOnlySpan<float> values, int e, int f, Span<int> encoded, Span<int> indices, Span<float> patches) =>
        EncodeRows(values, ValidityMask.NonNullable, values.Length, e, f, encoded, indices, patches);

    /// <summary>
    /// The rows of <paramref name="values"/> at <paramref name="e"/> and <paramref name="f"/>: a
    /// valid row's integer where it decodes to the row's very bits, else a patch; then the patched and
    /// the null rows' slots filled with the first integer kept. The patches' count.
    /// </summary>
    private static int EncodeRows(
        ReadOnlySpan<double> values, ValidityMask mask, int rows, int e, int f, Span<long> encoded, Span<int> indices, Span<double> patches)
    {
        double scale = AlpTables.F10Double[e];
        double inverse = AlpTables.If10Double[f];
        double back = AlpTables.F10Double[f];
        double backInverse = AlpTables.If10Double[e];
        int patchCount = 0;
        long? fill = null;
        int done = mask.AllInvalid ? 0
            : Vector256.IsHardwareAccelerated
                ? LanesDouble256(values, encoded, e, f, LaneValidity(in mask, rows), mask.BitOffset, indices, patches, ref patchCount, ref fill)
            : Vector128.IsHardwareAccelerated
                ? LanesDouble(values, encoded, e, f, LaneValidity(in mask, rows), mask.BitOffset, indices, patches, ref patchCount, ref fill)
            : 0;

        for (int i = done; i < rows; i++)
        {
            if (!mask.IsValid(i))
            {
                // A null row's float is unspecified and its decoded value is masked out anyway, so
                // patching it would spend bytes on something no reader can observe.
                encoded[i] = 0;
                continue;
            }

            double value = values[i];
            long integer = ToInt64(FastRound(value * scale * inverse));
            if (BitConverter.DoubleToInt64Bits(integer * back * backInverse)
                == BitConverter.DoubleToInt64Bits(value))
            {
                encoded[i] = integer;
                fill ??= integer;
                continue;
            }

            indices[patchCount] = i;
            patches[patchCount] = value;
            patchCount++;
        }

        // Patched and null slots take a real encoded value rather than zero: the integers are
        // bit-packed downstream over their own range, and a stray zero among values near 10^9
        // widens that range for nothing.
        FillGaps(encoded, indices[..patchCount], mask, rows, fill ?? 0);
        return patchCount;
    }

    /// <inheritdoc cref="EncodeRows(ReadOnlySpan{double}, ValidityMask, int, int, int, Span{long}, Span{int}, Span{double})"/>
    private static int EncodeRows(
        ReadOnlySpan<float> values, ValidityMask mask, int rows, int e, int f, Span<int> encoded, Span<int> indices, Span<float> patches)
    {
        float scale = AlpTables.F10Single[e];
        float inverse = AlpTables.If10Single[f];
        float back = AlpTables.F10Single[f];
        float backInverse = AlpTables.If10Single[e];
        int patchCount = 0;
        int? fill = null;
        int done = mask.AllInvalid ? 0
            : Vector512.IsHardwareAccelerated
                ? LanesSingle512(values, encoded, e, f, LaneValidity(in mask, rows), mask.BitOffset, indices, patches, ref patchCount, ref fill)
            : Vector128.IsHardwareAccelerated
                ? LanesSingle(values, encoded, e, f, LaneValidity(in mask, rows), mask.BitOffset, indices, patches, ref patchCount, ref fill)
            : 0;

        for (int i = done; i < rows; i++)
        {
            if (!mask.IsValid(i))
            {
                encoded[i] = 0;
                continue;
            }

            float value = values[i];
            int integer = ToInt32(FastRound(value * scale * inverse));
            if (BitConverter.SingleToInt32Bits(integer * back * backInverse)
                == BitConverter.SingleToInt32Bits(value))
            {
                encoded[i] = integer;
                fill ??= integer;
                continue;
            }

            indices[patchCount] = i;
            patches[patchCount] = value;
            patchCount++;
        }

        FillGaps(encoded, indices[..patchCount], mask, rows, fill ?? 0);
        return patchCount;
    }

    /// <summary>
    /// The patches a plan keeps, copied out of the worst-case blocks into blocks of their own
    /// size, so that a plan holds what it has rather than a row's worth per row until it is
    /// written; the empty block when there are none.
    /// </summary>
    private static Block<T> RentedCopy<T>(ReadOnlySpan<T> patches)
        where T : unmanaged
    {
        Block<T> copy = Blocks.Rent<T>(patches.Length);
        patches.CopyTo(copy);
        return copy;
    }

    /// <summary>
    /// The encode loop, two doubles per step: scale, round, convert, convert back, and compare the
    /// bit patterns, as the scalar loop does per row.
    /// </summary>
    /// <remarks>
    /// The same arithmetic in the same order, element-wise, so every lane rounds as the scalar row
    /// would: the products are left to right, and <see cref="Vector128.ConvertToInt64(Vector128{double})"/>
    /// saturates and sends a NaN to zero, which is <see cref="ToInt64(double)"/>. A lane that does
    /// not come back is a patch; its integer is stored anyway and <see cref="FillGaps"/> overwrites it.
    /// A null lane is encoded like the others, its garbage never a patch nor the filler, and
    /// <see cref="FillGaps"/> overwrites it too.
    /// </remarks>
    /// <returns>The rows handled: the largest multiple of two.</returns>
    private static int LanesDouble(
        ReadOnlySpan<double> values, Span<long> encoded, int e, int f, ReadOnlySpan<byte> bits, int bitOffset,
        Span<int> indices, Span<double> patches, ref int patchCount, ref long? fill)
    {
        int length = values.Length & ~1;
        Vector128<double> scale = Vector128.Create(AlpTables.F10Double[e]);
        Vector128<double> inverse = Vector128.Create(AlpTables.If10Double[f]);
        Vector128<double> back = Vector128.Create(AlpTables.F10Double[f]);
        Vector128<double> backInverse = Vector128.Create(AlpTables.If10Double[e]);
        Vector128<double> sweet = Vector128.Create((double)((1UL << 52) + (1UL << 51)));
        ref double source = ref MemoryMarshal.GetReference(values);
        ref long destination = ref MemoryMarshal.GetReference(encoded);
        bool masked = !bits.IsEmpty;
        ref byte bit = ref MemoryMarshal.GetReference(bits);
        int patched = patchCount;
        for (int i = 0; i < length; i += 2)
        {
            Vector128<double> value = Vector128.LoadUnsafe(ref source, (nuint)i);
            Vector128<long> integer = Vector128.ConvertToInt64((((value * scale) * inverse) + sweet) - sweet);
            Vector128<double> decoded = (Vector128.ConvertToDouble(integer) * back) * backInverse;
            integer.StoreUnsafe(ref destination, (nuint)i);
            uint same = Vector128.Equals(decoded.AsInt64(), value.AsInt64()).ExtractMostSignificantBits();
            uint valid = masked ? LaneBits(ref bit, bitOffset + i, 2) : 0b11;
            if ((valid & ~same) == 0 && fill.HasValue)
            {
                continue;
            }

            for (int lane = 0; lane < 2; lane++)
            {
                if ((valid & (1u << lane)) == 0)
                {
                    continue;
                }

                if ((same & (1u << lane)) != 0)
                {
                    fill ??= integer.GetElement(lane);
                    continue;
                }

                indices[patched] = i + lane;
                patches[patched] = value.GetElement(lane);
                patched++;
            }
        }

        patchCount = patched;
        return length;
    }

    /// <summary>The single-precision form of <see cref="LanesDouble"/>, four floats per step.</summary>
    /// <returns>The rows handled: the largest multiple of four.</returns>
    private static int LanesSingle(
        ReadOnlySpan<float> values, Span<int> encoded, int e, int f, ReadOnlySpan<byte> bits, int bitOffset,
        Span<int> indices, Span<float> patches, ref int patchCount, ref int? fill)
    {
        int length = values.Length & ~3;
        Vector128<float> scale = Vector128.Create(AlpTables.F10Single[e]);
        Vector128<float> inverse = Vector128.Create(AlpTables.If10Single[f]);
        Vector128<float> back = Vector128.Create(AlpTables.F10Single[f]);
        Vector128<float> backInverse = Vector128.Create(AlpTables.If10Single[e]);
        Vector128<float> sweet = Vector128.Create((float)((1 << 23) + (1 << 22)));
        ref float source = ref MemoryMarshal.GetReference(values);
        ref int destination = ref MemoryMarshal.GetReference(encoded);
        bool masked = !bits.IsEmpty;
        ref byte bit = ref MemoryMarshal.GetReference(bits);
        int patched = patchCount;
        for (int i = 0; i < length; i += 4)
        {
            Vector128<float> value = Vector128.LoadUnsafe(ref source, (nuint)i);
            Vector128<int> integer = Vector128.ConvertToInt32((((value * scale) * inverse) + sweet) - sweet);
            Vector128<float> decoded = (Vector128.ConvertToSingle(integer) * back) * backInverse;
            integer.StoreUnsafe(ref destination, (nuint)i);
            uint same = Vector128.Equals(decoded.AsInt32(), value.AsInt32()).ExtractMostSignificantBits();
            uint valid = masked ? LaneBits(ref bit, bitOffset + i, 4) : 0b1111;
            if ((valid & ~same) == 0 && fill.HasValue)
            {
                continue;
            }

            for (int lane = 0; lane < 4; lane++)
            {
                if ((valid & (1u << lane)) == 0)
                {
                    continue;
                }

                if ((same & (1u << lane)) != 0)
                {
                    fill ??= integer.GetElement(lane);
                    continue;
                }

                indices[patched] = i + lane;
                patches[patched] = value.GetElement(lane);
                patched++;
            }
        }

        patchCount = patched;
        return length;
    }

    /// <summary>
    /// <see cref="LanesDouble"/> four doubles per step, where the machine has 256-bit vectors. A step whose four lanes round
    /// below 2⁵¹ converts by the bits, the rounding's own constant holding the integer in its low bits, and back the same
    /// way, exact there; another converts as the scalar does, so that every lane encodes as on any machine. Without
    /// AVX-512DQ the conversions between doubles and 64-bit integers are made a lane at a time, 4.4 ns a double of two
    /// decimals on AVX2, 0.45 by the bits; with it, eight lanes a step converted as they are took 1.0 ns, these four 0.45,
    /// and 1.0 against 0.74 with a patch in ten.
    /// </summary>
    /// <returns>The rows handled: the largest multiple of four.</returns>
    private static int LanesDouble256(
        ReadOnlySpan<double> values, Span<long> encoded, int e, int f, ReadOnlySpan<byte> bits, int bitOffset,
        Span<int> indices, Span<double> patches, ref int patchCount, ref long? fill)
    {
        int length = values.Length & ~3;
        Vector256<double> scale = Vector256.Create(AlpTables.F10Double[e]);
        Vector256<double> inverse = Vector256.Create(AlpTables.If10Double[f]);
        Vector256<double> back = Vector256.Create(AlpTables.F10Double[f]);
        Vector256<double> backInverse = Vector256.Create(AlpTables.If10Double[e]);
        Vector256<double> sweet = Vector256.Create((double)((1UL << 52) + (1UL << 51)));
        Vector256<long> sweetBits = sweet.AsInt64();
        Vector256<double> reach = Vector256.Create((double)(1UL << 51));
        ref double source = ref MemoryMarshal.GetReference(values);
        ref long destination = ref MemoryMarshal.GetReference(encoded);
        bool masked = !bits.IsEmpty;
        ref byte bit = ref MemoryMarshal.GetReference(bits);
        int patched = patchCount;
        for (int i = 0; i < length; i += 4)
        {
            Vector256<double> value = Vector256.LoadUnsafe(ref source, (nuint)i);
            Vector256<double> scaled = (value * scale) * inverse;
            Vector256<double> rounded = scaled + sweet;
            Vector256<long> integer;
            Vector256<double> decoded;
            if (Vector256.LessThanAll(Vector256.Abs(scaled), reach))
            {
                integer = rounded.AsInt64() - sweetBits;
                decoded = (((integer + sweetBits).AsDouble() - sweet) * back) * backInverse;
            }
            else
            {
                integer = Vector256.ConvertToInt64(rounded - sweet);
                decoded = (Vector256.ConvertToDouble(integer) * back) * backInverse;
            }

            integer.StoreUnsafe(ref destination, (nuint)i);
            uint same = Vector256.Equals(decoded.AsInt64(), value.AsInt64()).ExtractMostSignificantBits();
            uint valid = masked ? LaneBits(ref bit, bitOffset + i, 4) : 0b1111;
            if ((valid & ~same) == 0 && fill.HasValue)
            {
                continue;
            }

            for (int lane = 0; lane < 4; lane++)
            {
                if ((valid & (1u << lane)) == 0)
                {
                    continue;
                }

                if ((same & (1u << lane)) != 0)
                {
                    fill ??= integer.GetElement(lane);
                    continue;
                }

                indices[patched] = i + lane;
                patches[patched] = value.GetElement(lane);
                patched++;
            }
        }

        patchCount = patched;
        return length;
    }

    /// <summary>Lane <c>k</c> holding bit <c>k</c>, to spread sixteen bits of a mask over sixteen 32-bit lanes.</summary>
    private static Vector512<int> LaneBits32 => Vector512.Create(1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 2048, 4096, 8192, 16384, 32768);

    /// <summary><see cref="LanesSingle"/> sixteen floats per step, where the machine has 512-bit vectors.</summary>
    /// <returns>The rows handled: the largest multiple of sixteen.</returns>
    private static int LanesSingle512(
        ReadOnlySpan<float> values, Span<int> encoded, int e, int f, ReadOnlySpan<byte> bits, int bitOffset,
        Span<int> indices, Span<float> patches, ref int patchCount, ref int? fill)
    {
        int length = values.Length & ~15;
        Vector512<float> scale = Vector512.Create(AlpTables.F10Single[e]);
        Vector512<float> inverse = Vector512.Create(AlpTables.If10Single[f]);
        Vector512<float> back = Vector512.Create(AlpTables.F10Single[f]);
        Vector512<float> backInverse = Vector512.Create(AlpTables.If10Single[e]);
        Vector512<float> sweet = Vector512.Create((float)((1 << 23) + (1 << 22)));
        ref float source = ref MemoryMarshal.GetReference(values);
        ref int destination = ref MemoryMarshal.GetReference(encoded);
        bool masked = !bits.IsEmpty;
        int patched = patchCount;
        ref int patchIndex = ref MemoryMarshal.GetReference(indices);
        ref float patchValue = ref MemoryMarshal.GetReference(patches);
        for (int i = 0; i < length; i += 16)
        {
            Vector512<float> value = Vector512.LoadUnsafe(ref source, (nuint)i);
            Vector512<int> integer = Vector512.ConvertToInt32((((value * scale) * inverse) + sweet) - sweet);
            Vector512<float> decoded = (Vector512.ConvertToSingle(integer) * back) * backInverse;
            integer.StoreUnsafe(ref destination, (nuint)i);
            uint same = (uint)Vector512.Equals(decoded.AsInt32(), value.AsInt32()).ExtractMostSignificantBits();
            uint valid = masked ? (uint)(BitWords.Load(bits, bitOffset + i) & 0xFFFF) : 0xFFFFu;
            uint patch = valid & ~same;
            if (!fill.HasValue && (valid & same) != 0)
            {
                fill = integer.GetElement(BitOperations.TrailingZeroCount(valid & same));
            }

            if (patch == 0)
            {
                continue;
            }

            Vector512<int> lanes = Vector512.Equals(Vector512.Create((int)patch) & LaneBits32, LaneBits32);
            Avx512F.Compress(Vector512<float>.Zero, lanes.AsSingle(), value).StoreUnsafe(ref patchValue, (nuint)patched);
            Avx512F.Compress(Vector512<int>.Zero, lanes, Vector512.CreateSequence(i, 1)).StoreUnsafe(ref patchIndex, (nuint)patched);
            patched += BitOperations.PopCount(patch);
        }

        patchCount = patched;
        return length;
    }

    /// <summary>Branchless round-to-nearest: add the sweet spot and take it away.</summary>
    /// <remarks>
    /// Adding 1.5 * 2^52 forces every fractional bit out of the mantissa under the hardware's own
    /// rounding mode, and subtracting it leaves the rounded value. It is deliberately not
    /// <c>Math.Round</c>, which disagrees on halfway cases: the integers have to be the ones every
    /// other writer of this encoding produces, or a file would not decode to the same floats.
    /// </remarks>
    private static double FastRound(double value)
    {
        const double Sweet = (1UL << 52) + (1UL << 51);
        return (value + Sweet) - Sweet;
    }

    private static float FastRound(float value)
    {
        const float Sweet = (1 << 23) + (1 << 22);
        return (value + Sweet) - Sweet;
    }

    /// <summary>Saturating cast, so an out-of-range value is deterministic rather than undefined.</summary>
    private static long ToInt64(double value) => value switch
    {
        >= 9.2233720368547758E18 => long.MaxValue,
        <= -9.2233720368547758E18 => long.MinValue,
        _ => double.IsNaN(value) ? 0 : (long)value,
    };

    private static int ToInt32(float value) => value switch
    {
        >= 2147483648f => int.MaxValue,
        <= -2147483648f => int.MinValue,
        _ => float.IsNaN(value) ? 0 : (int)value,
    };

    /// <summary>
    /// The validity of <paramref name="lanes"/> rows from bit <paramref name="at"/>, lane <c>k</c>
    /// at bit <c>k</c>, as the lanes' equality mask holds them.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint LaneBits(ref byte bits, int at, int lanes)
    {
        uint valid = 0;
        for (int lane = 0; lane < lanes; lane++)
        {
            int position = at + lane;
            valid |= (uint)((Unsafe.Add(ref bits, position >> 3) >> (position & 7)) & 1) << lane;
        }

        return valid;
    }

    /// <summary>The validity bitmap the lanes read, covering the rows; empty when no row is null.</summary>
    private static ReadOnlySpan<byte> LaneValidity(in ValidityMask mask, int rows) =>
        mask.AllValid ? default : mask.Bits[..((mask.BitOffset + rows + 7) >> 3)];

    /// <summary>
    /// The patched rows and the null ones take <paramref name="filler"/>: a null row's slot keeps
    /// what the lanes wrote only when its validity bit says so, a select rather than a branch.
    /// </summary>
    private static void FillGaps<T>(Span<T> encoded, ReadOnlySpan<int> indices, ValidityMask mask, int rows, T filler)
        where T : unmanaged
    {
        foreach (int index in indices)
        {
            encoded[index] = filler;
        }

        if (mask.AllValid)
        {
            return;
        }

        if (mask.AllInvalid)
        {
            encoded[..rows].Fill(filler);
            return;
        }

        ref byte bits = ref MemoryMarshal.GetReference(mask.Bits[..((mask.BitOffset + rows + 7) >> 3)]);
        ref T slot = ref MemoryMarshal.GetReference(encoded[..rows]);
        nint first = 0;

        // With AVX-512, 64 rows a validity word, a word of no null untouched and a mixed one a
        // blend per vector of its rows' lanes.
        if (WordBytes.IsAccelerated && Vector512<T>.IsSupported)
        {
            WordBytes spread = WordBytes.Create();
            Vector512<T> fillers = Vector512.Create(filler);
            int lanes = Vector512<T>.Count;
            for (; first + 64 <= rows; first += 64)
            {
                ulong word = BitWords.Load(mask.Bits, mask.BitOffset + (int)first);
                if (word == ulong.MaxValue)
                {
                    continue;
                }

                for (int group = 0; group * lanes < 64; group++)
                {
                    nuint at = (nuint)(first + (group * lanes));
                    Vector512.ConditionalSelect(spread.Lanes<T>(word, group), Vector512.LoadUnsafe(ref slot, at), fillers)
                        .StoreUnsafe(ref slot, at);
                }
            }
        }

        for (nint i = first; i < rows; i++)
        {
            nint at = mask.BitOffset + i;
            bool valid = ((Unsafe.Add(ref bits, at >> 3) >> (int)(at & 7)) & 1) != 0;
            Unsafe.Add(ref slot, i) = valid ? Unsafe.Add(ref slot, i) : filler;
        }
    }

    /// <summary>
    /// The bytes this encoding will occupy, assuming the integers get a frame of reference and are
    /// bit-packed - which they will, because the writer compresses the encoded child like any other
    /// column.
    /// </summary>
    private static long Estimate<T>(ReadOnlySpan<T> encoded, int patchCount, int floatWidth, int intWidth)
        where T : unmanaged, IComparable<T>
    {
        ulong span = Span(encoded, intWidth);
        int bits = span == 0 ? 0 : 64 - System.Numerics.BitOperations.LeadingZeroCount(span);
        long encodedBytes = (((long)encoded.Length * bits) + 7) / 8;

        // A patch costs its value and its index; the index is a u32 in the shape we write.
        return encodedBytes + ((long)patchCount * (floatWidth + sizeof(uint)));
    }

    private static ulong Span<T>(ReadOnlySpan<T> encoded, int intWidth)
        where T : unmanaged, IComparable<T>
    {
        if (encoded.Length == 0)
        {
            return 0;
        }

        // The statistics pass's bounds, on the machine's widest registers, where this pass had four 128-bit ones.
        if (intWidth == sizeof(long))
        {
            BlockStatsPass.Bounds(MemoryMarshal.Cast<T, long>(encoded), out long min, out long max);
            return unchecked((ulong)max) - unchecked((ulong)min);
        }

        BlockStatsPass.Bounds(MemoryMarshal.Cast<T, int>(encoded), out int lo, out int hi);
        return unchecked((ulong)(uint)hi) - unchecked((ulong)(uint)lo);
    }

    // ------------------------------------------------------------------------- exponent search

    /// <summary>
    /// Picks (e, f) by estimating the encoded size of a sample under every candidate pair.
    /// </summary>
    /// <remarks>
    /// The search runs e downward and f up to e, and that order decides the tie-break: among pairs
    /// of equal estimated size the smaller `e - f` wins, because that is the one that scales least
    /// and therefore rounds least.
    /// <para>
    /// A pair is left at the first values whose cost alone rules it out (<see cref="EstimateSampleDouble"/>),
    /// which changes no choice: most of the 171 pairs scale too much or too little for the values and show
    /// it in the first few, so that the search over a sample of prices reads less than half of it a pair.
    /// </para>
    /// </remarks>
    private static (int E, int F) BestExponentsDouble(
        ReadOnlySpan<double> values, ValidityMask mask, int rows)
    {
        Span<double> taken = stackalloc double[SampleSize];
        ReadOnlySpan<double> sample = taken[..Sample(values, mask, rows, taken)];
        int bestE = 0;
        int bestF = 0;
        long best = EstimateSampleDouble(sample, 0, 0, long.MaxValue);

        for (int e = MaxExponentDouble - 1; e >= 0; e--)
        {
            for (int f = 0; f <= e; f++)
            {
                // The dearest this pair may be and still be taken: as dear as the best where it scales less, cheaper otherwise.
                long bar = e - f < bestE - bestF ? best : best - 1;
                long size = EstimateSampleDouble(sample, e, f, bar);
                if (size <= bar)
                {
                    best = size;
                    bestE = e;
                    bestF = f;
                }
            }
        }

        return (bestE, bestF);
    }

    private static (int E, int F) BestExponentsSingle(
        ReadOnlySpan<float> values, ValidityMask mask, int rows)
    {
        Span<float> taken = stackalloc float[SampleSize];
        ReadOnlySpan<float> sample = taken[..Sample(values, mask, rows, taken)];
        int bestE = 0;
        int bestF = 0;
        long best = EstimateSampleSingle(sample, 0, 0, long.MaxValue);

        for (int e = MaxExponentSingle - 1; e >= 0; e--)
        {
            for (int f = 0; f <= e; f++)
            {
                // The dearest this pair may be and still be taken: as dear as the best where it scales less, cheaper otherwise.
                long bar = e - f < bestE - bestF ? best : best - 1;
                long size = EstimateSampleSingle(sample, e, f, bar);
                if (size <= bar)
                {
                    best = size;
                    bestE = e;
                    bestF = f;
                }
            }
        }

        return (bestE, bestF);
    }

    /// <summary>
    /// The bytes <paramref name="sample"/> takes at <paramref name="e"/> and <paramref name="f"/>; or, once those of the
    /// values read pass <paramref name="bar"/>, a size past it, the rest left unread.
    /// </summary>
    /// <remarks>
    /// A value read only adds to the size: it is a patch more, or it widens the integers' range or leaves it as it is. So a
    /// pair past the bar on a part of its sample is past it on the whole.
    /// </remarks>
    internal static long EstimateSampleDouble(ReadOnlySpan<double> sample, int e, int f, long bar)
    {
        if (sample.Length == 0)
        {
            return 0;
        }

        double scale = AlpTables.F10Double[e];
        double inverse = AlpTables.If10Double[f];
        double back = AlpTables.F10Double[f];
        double backInverse = AlpTables.If10Double[e];

        long min = long.MaxValue;
        long max = long.MinValue;
        int patches = 0;
        int i = 0;

        // With 512-bit vectors the sample is eight doubles a step, the same arithmetic per lane as the
        // scalar row, the extremes kept under the lanes that come back and the others counted. The size
        // is judged every other step, since taking the extremes out of the lanes costs about a step.
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<double> scaleV = Vector512.Create(scale);
            Vector512<double> inverseV = Vector512.Create(inverse);
            Vector512<double> backV = Vector512.Create(back);
            Vector512<double> backInverseV = Vector512.Create(backInverse);
            Vector512<double> sweet = Vector512.Create((double)((1UL << 52) + (1UL << 51)));
            Vector512<long> lows = Vector512.Create(long.MaxValue);
            Vector512<long> highs = Vector512.Create(long.MinValue);
            ref double from = ref MemoryMarshal.GetReference(sample);
            for (; i <= sample.Length - 8; i += 8)
            {
                Vector512<double> value = Vector512.LoadUnsafe(ref from, (nuint)i);
                Vector512<long> integer = Vector512.ConvertToInt64((((value * scaleV) * inverseV) + sweet) - sweet);
                Vector512<double> decoded = (Vector512.ConvertToDouble(integer) * backV) * backInverseV;
                Vector512<long> same = Vector512.Equals(decoded.AsInt64(), value.AsInt64());
                patches += 8 - BitOperations.PopCount(same.ExtractMostSignificantBits());
                lows = Vector512.Min(lows, Vector512.ConditionalSelect(same, integer, Vector512.Create(long.MaxValue)));
                highs = Vector512.Max(highs, Vector512.ConditionalSelect(same, integer, Vector512.Create(long.MinValue)));
                if ((i & 8) == 0)
                {
                    continue;
                }

                long read = SampleCost(sample.Length, patches, Least(lows), Most(highs), sizeof(double));
                if (read > bar)
                {
                    return read;
                }
            }

            min = Least(lows);
            max = Most(highs);
        }
        else if (Vector256.IsHardwareAccelerated)
        {
            // Four doubles a step, converted by the bits below 2⁵¹ as LanesDouble256 converts them, since AVX2 has no
            // conversion between doubles and 64-bit integers and makes one a lane at a time.
            Vector256<double> scaleV = Vector256.Create(scale);
            Vector256<double> inverseV = Vector256.Create(inverse);
            Vector256<double> backV = Vector256.Create(back);
            Vector256<double> backInverseV = Vector256.Create(backInverse);
            Vector256<double> sweet = Vector256.Create((double)((1UL << 52) + (1UL << 51)));
            Vector256<double> reach = Vector256.Create((double)(1UL << 51));
            Vector256<long> lows = Vector256.Create(long.MaxValue);
            Vector256<long> highs = Vector256.Create(long.MinValue);
            ref double from = ref MemoryMarshal.GetReference(sample);
            for (; i <= sample.Length - 4; i += 4)
            {
                Vector256<double> value = Vector256.LoadUnsafe(ref from, (nuint)i);
                Vector256<double> scaled = (value * scaleV) * inverseV;
                Vector256<double> rounded = scaled + sweet;
                Vector256<double> whole = rounded - sweet;
                Vector256<long> integer;
                if (Vector256.LessThanAll(Vector256.Abs(scaled), reach))
                {
                    // A double this close to zero holds its integer exactly, so that the way back starts from it.
                    integer = rounded.AsInt64() - sweet.AsInt64();
                }
                else
                {
                    integer = Vector256.ConvertToInt64(whole);
                    whole = Vector256.ConvertToDouble(integer);
                }

                Vector256<long> same = Vector256.Equals(((whole * backV) * backInverseV).AsInt64(), value.AsInt64());
                patches += 4 - BitOperations.PopCount(same.ExtractMostSignificantBits());
                lows = Vector256.Min(lows, Vector256.ConditionalSelect(same, integer, Vector256.Create(long.MaxValue)));
                highs = Vector256.Max(highs, Vector256.ConditionalSelect(same, integer, Vector256.Create(long.MinValue)));
                if ((i & 4) == 0)
                {
                    continue;
                }

                long read = SampleCost(sample.Length, patches, Least(lows), Most(highs), sizeof(double));
                if (read > bar)
                {
                    return read;
                }
            }

            min = Least(lows);
            max = Most(highs);
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<double> scaleV = Vector128.Create(scale);
            Vector128<double> inverseV = Vector128.Create(inverse);
            Vector128<double> backV = Vector128.Create(back);
            Vector128<double> backInverseV = Vector128.Create(backInverse);
            Vector128<double> sweet = Vector128.Create((double)((1UL << 52) + (1UL << 51)));
            Vector128<long> lows = Vector128.Create(long.MaxValue);
            Vector128<long> highs = Vector128.Create(long.MinValue);
            ref double from = ref MemoryMarshal.GetReference(sample);
            for (; i <= sample.Length - 2; i += 2)
            {
                Vector128<double> value = Vector128.LoadUnsafe(ref from, (nuint)i);
                Vector128<long> integer = Vector128.ConvertToInt64((((value * scaleV) * inverseV) + sweet) - sweet);
                Vector128<double> decoded = (Vector128.ConvertToDouble(integer) * backV) * backInverseV;
                Vector128<long> same = Vector128.Equals(decoded.AsInt64(), value.AsInt64());
                patches += 2 - BitOperations.PopCount(same.ExtractMostSignificantBits());
                lows = Vector128.Min(lows, Vector128.ConditionalSelect(same, integer, Vector128.Create(long.MaxValue)));
                highs = Vector128.Max(highs, Vector128.ConditionalSelect(same, integer, Vector128.Create(long.MinValue)));
                if ((i & 6) != 6)
                {
                    continue;
                }

                long read = SampleCost(sample.Length, patches, Least(lows), Most(highs), sizeof(double));
                if (read > bar)
                {
                    return read;
                }
            }

            min = Least(lows);
            max = Most(highs);
        }

        long size = SampleCost(sample.Length, patches, min, max, sizeof(double));
        while (i < sample.Length && size <= bar)
        {
            foreach (double value in sample.Slice(i, Math.Min(SampleBlock, sample.Length - i)))
            {
                long integer = ToInt64(FastRound(value * scale * inverse));
                if (BitConverter.DoubleToInt64Bits(integer * back * backInverse)
                    != BitConverter.DoubleToInt64Bits(value))
                {
                    patches++;
                    continue;
                }

                min = Math.Min(min, integer);
                max = Math.Max(max, integer);
            }

            i += SampleBlock;
            size = SampleCost(sample.Length, patches, min, max, sizeof(double));
        }

        return size;
    }

    /// <inheritdoc cref="EstimateSampleDouble"/>
    internal static long EstimateSampleSingle(ReadOnlySpan<float> sample, int e, int f, long bar)
    {
        if (sample.Length == 0)
        {
            return 0;
        }

        float scale = AlpTables.F10Single[e];
        float inverse = AlpTables.If10Single[f];
        float back = AlpTables.F10Single[f];
        float backInverse = AlpTables.If10Single[e];

        long min = long.MaxValue;
        long max = long.MinValue;
        int patches = 0;
        int i = 0;
        if (Vector512.IsHardwareAccelerated)
        {
            Vector512<float> scaleV = Vector512.Create(scale);
            Vector512<float> inverseV = Vector512.Create(inverse);
            Vector512<float> backV = Vector512.Create(back);
            Vector512<float> backInverseV = Vector512.Create(backInverse);
            Vector512<float> sweet = Vector512.Create((float)((1 << 23) + (1 << 22)));
            Vector512<int> lows = Vector512.Create(int.MaxValue);
            Vector512<int> highs = Vector512.Create(int.MinValue);
            ref float from = ref MemoryMarshal.GetReference(sample);
            for (; i <= sample.Length - 16; i += 16)
            {
                Vector512<float> value = Vector512.LoadUnsafe(ref from, (nuint)i);
                Vector512<int> integer = Vector512.ConvertToInt32((((value * scaleV) * inverseV) + sweet) - sweet);
                Vector512<float> decoded = (Vector512.ConvertToSingle(integer) * backV) * backInverseV;
                Vector512<int> same = Vector512.Equals(decoded.AsInt32(), value.AsInt32());
                patches += 16 - BitOperations.PopCount(same.ExtractMostSignificantBits());
                lows = Vector512.Min(lows, Vector512.ConditionalSelect(same, integer, Vector512.Create(int.MaxValue)));
                highs = Vector512.Max(highs, Vector512.ConditionalSelect(same, integer, Vector512.Create(int.MinValue)));
                long read = SampleCost(sample.Length, patches, Least(lows), Most(highs), sizeof(float));
                if (read > bar)
                {
                    return read;
                }
            }

            min = Least(lows);
            max = Most(highs);
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            Vector128<float> scaleV = Vector128.Create(scale);
            Vector128<float> inverseV = Vector128.Create(inverse);
            Vector128<float> backV = Vector128.Create(back);
            Vector128<float> backInverseV = Vector128.Create(backInverse);
            Vector128<float> sweet = Vector128.Create((float)((1 << 23) + (1 << 22)));
            Vector128<int> lows = Vector128.Create(int.MaxValue);
            Vector128<int> highs = Vector128.Create(int.MinValue);
            ref float from = ref MemoryMarshal.GetReference(sample);
            for (; i <= sample.Length - 4; i += 4)
            {
                Vector128<float> value = Vector128.LoadUnsafe(ref from, (nuint)i);
                Vector128<int> integer = Vector128.ConvertToInt32((((value * scaleV) * inverseV) + sweet) - sweet);
                Vector128<float> decoded = (Vector128.ConvertToSingle(integer) * backV) * backInverseV;
                Vector128<int> same = Vector128.Equals(decoded.AsInt32(), value.AsInt32());
                patches += 4 - BitOperations.PopCount(same.ExtractMostSignificantBits());
                lows = Vector128.Min(lows, Vector128.ConditionalSelect(same, integer, Vector128.Create(int.MaxValue)));
                highs = Vector128.Max(highs, Vector128.ConditionalSelect(same, integer, Vector128.Create(int.MinValue)));
                if ((i & 4) == 0)
                {
                    continue;
                }

                long read = SampleCost(sample.Length, patches, Least(lows), Most(highs), sizeof(float));
                if (read > bar)
                {
                    return read;
                }
            }

            min = Least(lows);
            max = Most(highs);
        }

        long size = SampleCost(sample.Length, patches, min, max, sizeof(float));
        while (i < sample.Length && size <= bar)
        {
            foreach (float value in sample.Slice(i, Math.Min(SampleBlock, sample.Length - i)))
            {
                int integer = ToInt32(FastRound(value * scale * inverse));
                if (BitConverter.SingleToInt32Bits(integer * back * backInverse)
                    != BitConverter.SingleToInt32Bits(value))
                {
                    patches++;
                    continue;
                }

                min = Math.Min(min, integer);
                max = Math.Max(max, integer);
            }

            i += SampleBlock;
            size = SampleCost(sample.Length, patches, min, max, sizeof(float));
        }

        return size;
    }

    /// <summary>The least of the lanes, by halves.</summary>
    private static long Least(Vector512<long> lanes) => Least(Vector256.Min(lanes.GetLower(), lanes.GetUpper()));

    /// <summary>The least of the lanes, by halves.</summary>
    private static long Least(Vector256<long> lanes) => Least(Vector128.Min(lanes.GetLower(), lanes.GetUpper()));

    /// <summary>The least of the lanes.</summary>
    private static long Least(Vector128<long> lanes) => Math.Min(lanes.ToScalar(), lanes.GetElement(1));

    /// <summary>The greatest of the lanes, by halves.</summary>
    private static long Most(Vector512<long> lanes) => Most(Vector256.Max(lanes.GetLower(), lanes.GetUpper()));

    /// <summary>The greatest of the lanes, by halves.</summary>
    private static long Most(Vector256<long> lanes) => Most(Vector128.Max(lanes.GetLower(), lanes.GetUpper()));

    /// <summary>The greatest of the lanes.</summary>
    private static long Most(Vector128<long> lanes) => Math.Max(lanes.ToScalar(), lanes.GetElement(1));

    /// <summary>The least of the lanes, by halves.</summary>
    private static int Least(Vector512<int> lanes)
    {
        Vector256<int> half = Vector256.Min(lanes.GetLower(), lanes.GetUpper());
        return Least(Vector128.Min(half.GetLower(), half.GetUpper()));
    }

    /// <summary>The greatest of the lanes, by halves.</summary>
    private static int Most(Vector512<int> lanes)
    {
        Vector256<int> half = Vector256.Max(lanes.GetLower(), lanes.GetUpper());
        return Most(Vector128.Max(half.GetLower(), half.GetUpper()));
    }

    /// <summary>The least of the lanes, by halves.</summary>
    private static int Least(Vector128<int> lanes)
    {
        Vector128<int> pair = Vector128.Min(lanes, Vector128.Shuffle(lanes, Vector128.Create(2, 3, 0, 1)));
        return Math.Min(pair.ToScalar(), pair.GetElement(1));
    }

    /// <summary>The greatest of the lanes, by halves.</summary>
    private static int Most(Vector128<int> lanes)
    {
        Vector128<int> pair = Vector128.Max(lanes, Vector128.Shuffle(lanes, Vector128.Create(2, 3, 0, 1)));
        return Math.Max(pair.ToScalar(), pair.GetElement(1));
    }

    private static long SampleCost(int count, int patches, long min, long max, int floatWidth)
    {
        // Every value patched: the estimate is the patches alone, and the bit width is irrelevant.
        int bits = min > max
            ? 0
            : Bits(unchecked((ulong)max) - unchecked((ulong)min));
        return ((((long)count * bits) + 7) / 8) + ((long)patches * (floatWidth + sizeof(ushort)));
    }

    private static int Bits(ulong span) =>
        span == 0 ? 0 : 64 - System.Numerics.BitOperations.LeadingZeroCount(span);

    /// <summary>
    /// Samples in runs rather than at a stride: adjacent values share a magnitude and a number of
    /// significant digits, and a stride would see one value from each run and miss that entirely.
    /// </summary>
    /// <returns>The valid values taken, at the head of <paramref name="sample"/>.</returns>
    private static int Sample<T>(ReadOnlySpan<T> values, ValidityMask mask, int rows, Span<T> sample)
    {
        int taken = 0;
        if (rows <= SampleSize)
        {
            for (int i = 0; i < rows; i++)
            {
                if (mask.IsValid(i))
                {
                    sample[taken++] = values[i];
                }
            }

            return taken;
        }

        int blocks = SampleSize / SampleBlock;
        for (int b = 0; b < blocks; b++)
        {
            int start = (int)((long)b * (rows - SampleBlock) / Math.Max(blocks - 1, 1));
            for (int i = start; i < start + SampleBlock; i++)
            {
                if (mask.IsValid(i))
                {
                    sample[taken++] = values[i];
                }
            }
        }

        return taken;
    }
}
