using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// A mergeable sketch of a distribution with a relative error: counts per bucket of a log-linear grid,
/// whose buckets split each power of two into <c>2^k</c> equal parts. A value's bucket is the top bits
/// of its double, its exponent and the first <c>k</c> bits of its mantissa, so it is the same integer on
/// every machine and never asks for a logarithm. Every count is an integer and a merge adds them bucket
/// by bucket, so a sketch merged in any order holds the same counts.
/// </summary>
/// <remarks>
/// <para>
/// A bucket <c>[L, U)</c> has <c>U ≤ L (1 + 2^-k)</c>, and a quantile answers it with <c>2LU / (L + U)</c>,
/// within <c>2^-k / (2 + 2^-k)</c> of any value of it, relatively: 0.77 % at <c>k = 6</c>, the bits a
/// requested error of 1 % takes. That is about 213 buckets a decade, where DDSketch's logarithmic grid at
/// 1 % takes 115, the price of a bucket found by a shift.
/// </para>
/// <para>
/// Positive and negative values keep stores of their own, by magnitude, and zeros a count; a NaN is
/// skipped, an infinity falls in the bucket past the largest double. A store is sparse, sorted indices
/// and their counts, while it holds few buckets, then a dense window over the indices it spans, and past
/// <see cref="MaxWindow"/> of them a map of the buckets that hold values, so that its bytes follow the
/// values it holds and not the range they span.
/// </para>
/// <para>
/// A sketch made for a query takes its arrays under the query's account, whole blocks of the pool, which the next
/// question's sketches find again, and gives them back when its slot lets it go (<see cref="Release"/>): a quantile
/// asked again allocates nothing, where 600 services' sketches took 11.1 MB a question.
/// </para>
/// <para>
/// A group by meets the values of its groups in no order, a value here and one there (<see cref="Wait(double)"/>): each
/// group's wait as their buckets, four bytes each, and are counted together once they weigh what a window over them would.
/// Counted as they came, each value went to a window of its own, in no cache, and each lane held a window a group for the
/// few values it met of it: a percentile by a thousand groups took longer at 16 lanes than at one.
/// </para>
/// </remarks>
internal sealed class QuantileSketch : IGroupSketch<QuantileSketch>
{
    /// <summary>The buckets a store keeps sorted before it becomes a dense window.</summary>
    internal const int SparseLimit = 32;

    /// <summary>The most mantissa bits a grid takes: a relative error near 5 × 10⁻⁷.</summary>
    internal const int MaxBits = 20;

    /// <summary>
    /// The most buckets a store's dense window spans: 512 KiB of counts. A grid of many bits over a wide range, which a
    /// relative error of 5 × 10⁻⁷ asks, spans a million buckets a power of two, 8 MiB of counts a binade; past this, a
    /// store keeps a map of the buckets that hold values instead, its bytes those values' and not their range's.
    /// </summary>
    internal const int MaxWindow = 1 << 16;

    /// <summary>The bytes a bucket of a store's map takes: its entry, and its share of the map's buckets.</summary>
    private const int WideEntryBytes = 32;

    /// <summary>The buckets that wait in the sketch itself, for which it takes no block.</summary>
    private const int FewWaiting = 8;

    /// <summary>The buckets that wait whatever they span: as many weigh half of the least window.</summary>
    private const int LeastWaiting = 64;

    /// <summary>The most buckets that wait, 8 KiB of them, however wide a window they would take.</summary>
    private const int MostWaiting = 2048;

    /// <summary>The buckets put in order for a quantile of those that wait; more are counted.</summary>
    private const int SortedWaiting = 64;

    /// <summary>The span of buckets counted on the stack, 8 KiB of counts of <see cref="MostWaiting"/> at most each.</summary>
    private const int CountedSpan = 4096;

    private readonly int _shift;
    private TableArrays? _account;

    // The buckets of the values that wait to be counted in the stores, in the order they came: a positive value's index, and
    // a negative one's complement, so that their order is that of the values. The first few in the sketch itself: a lane that
    // meets fifty thousand groups a few times each took as many blocks from the pool, half its time waiting for its lock.
    private Few _few;
    private ScratchBlock<int> _waiting;
    private int _waits;
    private int _room = FewWaiting;
    private Store _positive;
    private Store _negative;

    /// <summary>
    /// An empty sketch whose buckets split each power of two into <c>2^bits</c>, its arrays from <paramref name="account"/>
    /// when one is given, until <see cref="Release"/> gives them back.
    /// </summary>
    internal QuantileSketch(int bits, TableArrays? account = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bits, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bits, MaxBits);
        Bits = bits;
        _shift = ShiftOf(bits);
        _account = account;
    }

    /// <summary>The bits a magnitude's bits are shifted by for its bucket on a grid of <paramref name="bits"/> mantissa bits.</summary>
    internal static int ShiftOf(int bits) => 52 - bits;

    /// <summary>The bucket of a positive <paramref name="magnitude"/> on the grid of shift <paramref name="shift"/> (<see cref="ShiftOf"/>).</summary>
    internal static int Index(double magnitude, int shift) => (int)(BitConverter.DoubleToInt64Bits(magnitude) >> shift);

    /// <summary>The mantissa bits of the grid.</summary>
    internal int Bits { get; }

    /// <summary>The values counted: every one but the NaN.</summary>
    internal long Count { get; private set; }

    /// <summary>The zeros among them.</summary>
    internal long Zeros { get; private set; }

    /// <inheritdoc/>
    public static int ObjectBytes => IntPtr.Size == 8 ? 184 : 136;

    /// <summary>The bytes the sketch holds in its arrays, which grow as it meets buckets.</summary>
    public long Bytes => _positive.Bytes + _negative.Bytes + ((long)_waiting.Length * sizeof(int));

    /// <inheritdoc/>
    public long Told { get; private set; }

    /// <inheritdoc/>
    public long Untold()
    {
        long uncounted = _account is null ? Bytes : _positive.UncountedBytes + _negative.UncountedBytes;
        long more = uncounted - Told;
        Told = uncounted;
        return more;
    }

    /// <summary>
    /// What stands for a zero among the codes of values (<see cref="CodeOf"/>), past every bucket's, the infinity's among them.
    /// </summary>
    private const int ZeroCode = int.MaxValue;

    /// <summary>
    /// What a value other than a NaN is to a sketch whose grid is of <paramref name="bits"/>, in four bytes: its bucket, a
    /// negative one's complement, or what stands for a zero. A slot keeps a group's first values so (<see cref="Wait(int)"/>).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int CodeOf(double value, int bits) =>
        value > 0 ? Index(value, ShiftOf(bits))
        : value < 0 ? ~Index(-value, ShiftOf(bits))
        : ZeroCode;

    /// <summary>Counts once the value whose code is <paramref name="code"/>, as <see cref="Wait(double)"/> does the value.</summary>
    internal long Wait(int code)
    {
        if (code == ZeroCode)
        {
            Count++;
            Zeros++;
            return 0;
        }

        return WaitBucket(code);
    }

    /// <summary>The fewest mantissa bits whose buckets answer within <paramref name="relativeError"/>: <c>2^-k / (2 + 2^-k)</c> at most.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The error is not in (0, 1).</exception>
    internal static int BitsFor(double relativeError)
    {
        if (!(relativeError > 0 && relativeError < 1))
        {
            throw new ArgumentOutOfRangeException(nameof(relativeError), relativeError, "A relative error lies strictly between 0 and 1.");
        }

        // 2^-k / (2 + 2^-k) = 1 / (2^(k+1) + 1).
        int bits = 1;
        while (bits < MaxBits && 1.0 / ((1L << (bits + 1)) + 1) > relativeError)
        {
            bits++;
        }

        return bits;
    }

    /// <summary>The relative error a grid of <paramref name="bits"/> guarantees.</summary>
    internal static double ErrorOf(int bits) => 1.0 / ((1L << (bits + 1)) + 1);

    /// <summary>Counts <paramref name="value"/> once, and returns the bytes the sketch grew by: zero but when an array grew.</summary>
    internal long Add(double value) => Add(value, 1);

    /// <summary>Counts <paramref name="value"/> <paramref name="count"/> times, and returns the bytes the sketch grew by.</summary>
    internal long Add(double value, long count)
    {
        if (double.IsNaN(value) || count == 0)
        {
            return 0;
        }

        // Counted once its bucket has it: refused room, the value is not in the sketch.
        long grown = 0;
        if (value > 0)
        {
            grown = _positive.Add(Index(value), count, _account);
        }
        else if (value < 0)
        {
            grown = _negative.Add(Index(-value), count, _account);
        }
        else
        {
            Zeros += count;
        }

        Count += count;
        return grown;
    }

    /// <summary>
    /// Counts <paramref name="value"/> once, as <see cref="Add(double)"/> does, its bucket left to wait with the ones before
    /// it, and returns the bytes the sketch grew by: for values that come one here and one there, a group by's.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long Wait(double value)
    {
        int index;
        if (value > 0)
        {
            index = Index(value);
        }
        else if (value < 0)
        {
            index = ~Index(-value);
        }
        else
        {
            long zero = value == 0 ? 1 : 0;
            Count += zero;
            Zeros += zero;
            return 0;
        }

        return WaitBucket(index);
    }

    /// <summary>Leaves a bucket to wait and counts its value, and returns the bytes the sketch grew by.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long WaitBucket(int index)
    {
        long grown = _waits < _room ? 0 : MakeRoom();
        if (_waiting.IsDefault)
        {
            _few[_waits++] = index;
        }
        else
        {
            _waiting[_waits++] = index;
        }

        Count++;
        return grown;
    }

    /// <summary>The first buckets that wait, in the sketch.</summary>
    [InlineArray(FewWaiting)]
    private struct Few
    {
        private int _bucket;
    }

    /// <summary>The buckets that wait, and the room for more.</summary>
    private Span<int> Room => _waiting.IsDefault ? _few : _waiting.AsSpan();

    /// <summary>
    /// Room for one more bucket to wait, and the bytes the sketch grew by: twice the room, while the buckets weigh less than
    /// the window they would be counted in; or the same, once they are counted in the stores.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long MakeRoom()
    {
        long before = Bytes;
        int length = _room;
        if (length < LeastWaiting || (length < MostWaiting && _positive.IsEmpty && _negative.IsEmpty && 2L * length * sizeof(int) <= WindowBytes(Room)))
        {
            // From the sketch to a block four times as long, then twice.
            ScratchBlock<int> held = _waiting;
            ScratchBlock<int> longer = Store.Take<int>(_account, held.IsDefault ? 4 * length : 2 * length);
            Room[.._waits].CopyTo(longer);
            Store.Give(_account, held);
            _waiting = longer;
            _room = longer.Length;
        }
        else
        {
            Settle();
        }

        return Bytes - before;
    }

    /// <summary>The bytes of the window <paramref name="buckets"/> would be counted in, those of one sign; of the widest for both.</summary>
    private static long WindowBytes(ReadOnlySpan<int> buckets)
    {
        (int least, int greatest) = Extent(buckets);
        long span = least < 0 && greatest >= 0 ? MaxWindow : (long)greatest - least + 1;
        return Math.Min(span, MaxWindow) * sizeof(long);
    }

    /// <summary>The least and the greatest of <paramref name="buckets"/>, one at least.</summary>
    private static (int Least, int Greatest) Extent(ReadOnlySpan<int> buckets)
    {
        int least = buckets[0];
        int greatest = least;
        int i = 0;
        if (Vector256.IsHardwareAccelerated && buckets.Length >= Vector256<int>.Count)
        {
            ref int first = ref MemoryMarshal.GetReference(buckets);
            Vector256<int> low = Vector256.Create(least);
            Vector256<int> high = low;
            for (; i <= buckets.Length - Vector256<int>.Count; i += Vector256<int>.Count)
            {
                Vector256<int> eight = Vector256.LoadUnsafe(ref first, (nuint)i);
                low = Vector256.Min(low, eight);
                high = Vector256.Max(high, eight);
            }

            for (int lane = 0; lane < Vector256<int>.Count; lane++)
            {
                least = Math.Min(least, low[lane]);
                greatest = Math.Max(greatest, high[lane]);
            }
        }

        for (; i < buckets.Length; i++)
        {
            least = Math.Min(least, buckets[i]);
            greatest = Math.Max(greatest, buckets[i]);
        }

        return (least, greatest);
    }

    /// <summary>
    /// Counts the buckets that wait in the stores, whose arrays grow to hold them: in their windows all at once, or one after
    /// the other from the last. Refused room, those not counted still wait.
    /// </summary>
    private void Settle()
    {
        Span<int> waiting = Room[.._waits];
        (int least, int greatest) = Extent(waiting);
        int negative = least < 0 ? SignsApart(waiting) : 0;
        Span<int> below = waiting[..negative];
        Span<int> above = waiting[negative..];
        if (Covers(ref _negative, below, complements: true) && Covers(ref _positive, above, complements: false))
        {
            _negative.Count(below, complements: true);
            _positive.Count(above, complements: false);
            _waits = 0;
            return;
        }

        while (_waits > 0)
        {
            int bucket = Room[_waits - 1];
            _ = bucket < 0 ? _negative.Add(~bucket, 1, _account) : _positive.Add(bucket, 1, _account);
            _waits--;
        }
    }

    /// <summary>Whether a window of <paramref name="store"/> holds every one of <paramref name="buckets"/>, those of one sign, made or widened for them.</summary>
    private bool Covers(ref Store store, ReadOnlySpan<int> buckets, bool complements)
    {
        if (buckets.IsEmpty)
        {
            return true;
        }

        (int least, int greatest) = Extent(buckets);
        return complements ? store.Cover(~greatest, ~least, buckets.Length, _account) : store.Cover(least, greatest, buckets.Length, _account);
    }
        (int least, int greatest) = Extent(waiting);
        if (least >= 0)
        {
            _positive.AddEach(waiting, least, greatest, _account);
            _waits = 0;
            return;
        }

        int negative = SignsApart(waiting);
        Span<int> negatives = waiting[..negative];
        for (int i = 0; i < negatives.Length; i++)
        {
            negatives[i] = ~negatives[i];
        }

        (least, greatest) = Extent(negatives);
        _negative.AddEach(negatives, least, greatest, _account);
        if (negative < waiting.Length)
        {
            (least, greatest) = Extent(waiting[negative..]);
            _positive.AddEach(waiting[negative..], least, greatest, _account);
        }

        _waits = 0;
    }

    /// <summary>
    /// The buckets of the negative values put before the others', and how many they are: each swapped with the first of the
    /// others, with no branch on a sign nothing foretells.
    /// </summary>
    private static int SignsApart(Span<int> waiting)
    {
        int negative = 0;
        for (int i = 0; i < waiting.Length; i++)
        {
            int bucket = waiting[i];
            waiting[i] = waiting[negative];
            waiting[negative] = bucket;
            negative += (int)((uint)bucket >> 31);
        }

        return negative;
    }

    /// <summary>
    /// The buckets of one sign that hold values and their counts, ascending: the store's, and those that wait, which stay as
    /// they are but for their order. No array is taken: a table is written to the scratch when its query is refused memory.
    /// </summary>
    private List<(int Index, long Count)> Entries(bool negative)
    {
        List<(int Index, long Count)> held = negative ? _negative.Entries() : _positive.Entries();
        Span<int> waiting = Room[.._waits];
        waiting.Sort();
        int split = FirstPositive(waiting);
        waiting = negative ? waiting[..split] : waiting[split..];
        if (waiting.IsEmpty)
        {
            return held;
        }

        List<(int Index, long Count)> all = new List<(int Index, long Count)>(held.Count + waiting.Length);
        int next = 0;
        for (int i = 0; i < waiting.Length;)
        {
            // The complements of the negative values' buckets ascend from the last.
            int bucket = negative ? ~waiting[^(i + 1)] : waiting[i];
            long count = 0;
            while (i < waiting.Length && (negative ? ~waiting[^(i + 1)] : waiting[i]) == bucket)
            {
                count++;
                i++;
            }

            while (next < held.Count && held[next].Index < bucket)
            {
                all.Add(held[next++]);
            }

            if (next < held.Count && held[next].Index == bucket)
            {
                count += held[next++].Count;
            }

            all.Add((bucket, count));
        }

        all.AddRange(CollectionsMarshal.AsSpan(held)[next..]);
        return all;
    }

    /// <summary>
    /// Counts each of <paramref name="values"/> once, as <see cref="Add(double)"/> one at a time would, and returns the
    /// bytes the sketch grew by.
    /// </summary>
    /// <remarks>
    /// A positive value whose bucket the positive store's dense window holds, the run of a distribution's values once its
    /// buckets are known, is counted in a loop of its own, the window, its first index and the count held in locals:
    /// a value at a time, <see cref="Add(double)"/> wrote the sketch's count and read the store's fields back for every
    /// one, about eight cycles a value and half of a lane's over a percentile of 540 million durations. Any other value,
    /// a zero, a negative, a NaN, a bucket past the window or a store still sparse, goes through <see cref="Add(double)"/>,
    /// and the loop goes on with the window that left.
    /// </remarks>
    internal long AddAll<TValue>(ReadOnlySpan<TValue> values)
        where TValue : unmanaged, INumberBase<TValue>
    {
        int taken = 0;
        return AddAll(values, ref taken);
    }

    /// <summary><see cref="AddAll{TValue}(ReadOnlySpan{TValue})"/>, <paramref name="taken"/> the values counted when it is refused room halfway.</summary>
    internal long AddAll<TValue>(ReadOnlySpan<TValue> values, ref int taken)
        where TValue : unmanaged, INumberBase<TValue>
    {
        if (typeof(TValue) == typeof(long))
        {
            return AddLongs(MemoryMarshal.Cast<TValue, long>(values), ref taken);
        }

        long grown = 0;
        int i = 0;
        while (i < values.Length)
        {
            if (_positive.Dense(out Span<long> window, out int low))
            {
                int start = i;
                int shift = _shift;
                for (; i < values.Length; i++)
                {
                    double value = double.CreateTruncating(values[i]);
                    int at = (int)(BitConverter.DoubleToInt64Bits(value) >> shift) - low;
                    if (!(value > 0) || (uint)at >= (uint)window.Length)
                    {
                        break;
                    }

                    window[at]++;
                }

                Count += i - start;
                if (i == values.Length)
                {
                    break;
                }
            }

            taken = i;
            grown += Add(double.CreateTruncating(values[i]));
            i++;
        }

        taken = values.Length;
        return grown;
    }

    /// <summary>
    /// <see cref="AddAll{TValue}"/> over integers of 64 bits, a loop of its own: the generic one converted each value
    /// through a call, its result through memory, and its locals spilled where a slot inlined it, 39 % of a percentile's
    /// fold waiting on one reload (2026-11-02). Past that, eight values a step at 512 bits while all lie in the dense
    /// window, their buckets found together and counted one by one; the first that does not ends the step's block.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private long AddLongs(ReadOnlySpan<long> values, ref int taken)
    {
        long grown = 0;
        int i = 0;
        ref long first = ref MemoryMarshal.GetReference(values);
        Span<long> at = stackalloc long[Vector512<long>.Count];
        while (i < values.Length)
        {
            if (_positive.Dense(out Span<long> window, out int low))
            {
                int start = i;
                int shift = _shift;
                if (Vector512.IsHardwareAccelerated && Avx512DQ.IsSupported)
                {
                    Vector512<long> origin = Vector512.Create((long)low);
                    Vector512<ulong> width = Vector512.Create((ulong)window.Length);
                    for (; i <= values.Length - Vector512<long>.Count; i += Vector512<long>.Count)
                    {
                        Vector512<long> value = Vector512.LoadUnsafe(ref first, (nuint)i);
                        Vector512<long> bucket = Vector512.ShiftRightArithmetic(Avx512DQ.ConvertToVector512Double(value).AsInt64(), shift) - origin;
                        if (!Vector512.EqualsAll(Vector512.GreaterThan(value, Vector512<long>.Zero) & Vector512.LessThan(bucket.AsUInt64(), width).AsInt64(), Vector512<long>.AllBitsSet))
                        {
                            break;
                        }

                        bucket.CopyTo(at);
                        for (int lane = 0; lane < at.Length; lane++)
                        {
                            window[(int)at[lane]]++;
                        }
                    }
                }

                for (; i < values.Length; i++)
                {
                    double value = Unsafe.Add(ref first, i);
                    int bucket = (int)(BitConverter.DoubleToInt64Bits(value) >> shift) - low;
                    if (!(value > 0) || (uint)bucket >= (uint)window.Length)
                    {
                        break;
                    }

                    window[bucket]++;
                }

                Count += i - start;
                if (i == values.Length)
                {
                    break;
                }
            }

            taken = i;
            grown += Add(Unsafe.Add(ref first, i));
            i++;
        }

        taken = values.Length;
        return grown;
    }

    /// <summary>
    /// Forgets every value and gives its arrays back to the account they came from: the sketch, which its slot lets go, is
    /// not used again.
    /// </summary>
    internal void Release()
    {
        Count = 0;
        Zeros = 0;
        _positive.Release(_account);
        _negative.Release(_account);
        Store.Give(_account, _waiting);
        _waiting = default;
        _waits = 0;
        _room = FewWaiting;
    }

        }

        _account = account;
        return true;
    }

    /// <summary>Forgets every value, its arrays kept for the next ones: a sketch that counts an hour after another.</summary>
    public void Clear()
    {
        Count = 0;
        Zeros = 0;
        _waits = 0;
        _positive.Clear();
        _negative.Clear();
    }

    /// <inheritdoc/>
    public bool IsEmpty => Count == 0;

    /// <inheritdoc/>
    public void Drain(QuantileSketch other)
    {
        if (other.Bits != Bits)
        {
            throw new ArgumentException($"A sketch of {other.Bits} mantissa bits merges into one of {Bits}: a grid merges with itself.", nameof(other));
        }

        other._positive.DrainTo(ref _positive, _account);
        other._negative.DrainTo(ref _negative, _account);
        while (other._waits > 0)
        {
            if (_waits == _room)
            {
                MakeRoom();
            }

            int taken = Math.Min(other._waits, _room - _waits);
            other.Room[(other._waits - taken)..other._waits].CopyTo(Room[_waits..]);
            _waits += taken;
            other._waits -= taken;
        }

        // The values and the zeros last, once their buckets are here, all of them.
        Count += other.Count;
        Zeros += other.Zeros;
        other.Count = 0;
        other.Zeros = 0;
    }

    /// <summary>Adds <paramref name="other"/>'s counts, a sketch of the same grid.</summary>
    /// <exception cref="ArgumentException">The grids differ.</exception>
    internal void Merge(QuantileSketch other)
    {
        if (other.Bits != Bits)
        {
            throw new ArgumentException($"A sketch of {other.Bits} mantissa bits merges into one of {Bits}: a grid merges with itself.", nameof(other));
        }

        Count += other.Count;
        Zeros += other.Zeros;
        other._positive.AddTo(ref _positive, _account);
        other._negative.AddTo(ref _negative, _account);
        for (ReadOnlySpan<int> theirs = other.Room[..other._waits]; !theirs.IsEmpty;)
        {
            if (_waits == _room)
            {
                MakeRoom();
            }

            int taken = Math.Min(theirs.Length, _room - _waits);
            theirs[..taken].CopyTo(Room[_waits..]);
            _waits += taken;
            theirs = theirs[taken..];
        }
    }

    /// <summary>The buckets that hold values, in ascending order of value, and the zeros among them.</summary>
    internal IEnumerable<(double Lower, double Upper, long Count)> Buckets()
    {
        List<(int Index, long Count)> negative = Entries(negative: true);
        for (int i = negative.Count - 1; i >= 0; i--)
        {
            (double lower, double upper) = BoundsOf(negative[i].Index);
            yield return (-upper, -lower, negative[i].Count);
        }

        if (Zeros > 0)
        {
            yield return (0, 0, Zeros);
        }

        foreach ((int index, long count) in Entries(negative: false))
        {
            (double lower, double upper) = BoundsOf(index);
            yield return (lower, upper, count);
        }
    }

    /// <summary>
    /// The value at <paramref name="q"/> of the values counted, as their distribution answers it
    /// (<see cref="Distribution.Quantile"/>): the estimate of the first bucket, in ascending order of value, whose values
    /// reach past the rank <c>q (n - 1)</c>; walked in place, with no histogram made, null for no value.
    /// </summary>
    internal double? Quantile(double q)
    {
        if (Count == 0)
        {
            return null;
        }

        double rank = q * (Count - 1);
        if (_waits > 0)
        {
            return Waiting(rank);
        }

        long below = 0;
        if (_negative.Find(descending: true, rank, ref below) is int negative)
        {
            (double lower, double upper) = BoundsOf(negative);
            return Estimate(-upper, -lower);
        }

        below += Zeros;
        if (Zeros > 0 && below > rank)
        {
            return 0;
        }

        if (_positive.Find(descending: false, rank, ref below) is int positive)
        {
            (double low, double high) = BoundsOf(positive);
            return Estimate(low, high);
        }

        // The rank lies below the count, so a bucket reaches past it; should rounding say otherwise, the distribution's
        // own search answers.
        return new Distribution(this).Quantile(q);
    }

    /// <summary>
    /// The value at <paramref name="rank"/>, in the values' order, of a sketch some of whose buckets wait: those a window
    /// holds are counted in it, and the others, in order, lie before it or past it. No array is taken.
    /// </summary>
    private double Waiting(double rank)
    {
        if (!_negative.IsWindowOrEmpty || !_positive.IsWindowOrEmpty)
        {
            // Beside sorted buckets or a map of them, the buckets of both walked together.
            double last = 0;
            long passed = 0;
            foreach ((double lower, double upper, long count) in Buckets())
            {
                last = Estimate(lower, upper);
                passed += count;
                if (passed > rank)
                {
                    break;
                }
            }

            return last;
        }

        CountHeld();
        Span<int> waiting = Room[.._waits];
        int split;
        if (waiting.Length > SortedWaiting && _negative.IsEmpty && _positive.IsEmpty)
        {
            long at = (long)rank;
            split = SignsApart(waiting);
            return at < split ? Of(InOrder(waiting[..split], (int)at))
                : at < split + Zeros ? 0
                : Of(InOrder(waiting[split..], (int)Math.Min(at - split - Zeros, waiting.Length - split - 1)));
        }

        waiting.Sort();
        split = FirstPositive(waiting);
        Span<int> negative = waiting[..split];
        Span<int> positive = waiting[split..];
        long below = 0;

        // The negative values by descending index: past their window, in it, before it; the zeros; the positive ones, by
        // ascending index.
        bool windowed = _negative.Dense(out _, out int low);
        int before = windowed ? Before(negative, ~low) : 0;
        if (Lies(negative[..before], rank, ref below, out int bucket))
        {
            return Of(bucket);
        }

        if (windowed && _negative.Find(descending: true, rank, ref below) is int counted)
        {
            return Of(~counted);
        }

        if (Lies(negative[before..], rank, ref below, out bucket))
        {
            return Of(bucket);
        }

        below += Zeros;
        if (Zeros > 0 && below > rank)
        {
            return 0;
        }

        windowed = _positive.Dense(out _, out low);
        before = windowed ? Before(positive, low) : 0;
        if (Lies(positive[..before], rank, ref below, out bucket))
        {
            return Of(bucket);
        }

        if (windowed && _positive.Find(descending: false, rank, ref below) is int found)
        {
            return Of(found);
        }

        Lies(positive[before..], rank, ref below, out bucket);
        return Of(bucket);
    }

    /// <summary>
    /// The bucket that lies <paramref name="at"/> others past the least of <paramref name="buckets"/>, one of a sign: found by
    /// their counts where they span few enough for the stack, which takes a third of the time of putting them in order.
    /// </summary>
    private static int InOrder(Span<int> buckets, int at)
    {
        (int least, int greatest) = Extent(buckets);
        long span = (long)greatest - least + 1;
        if (span > CountedSpan)
        {
            buckets.Sort();
            return buckets[at];
        }

        Span<ushort> counts = stackalloc ushort[CountedSpan];
        counts = counts[..(int)span];
        counts.Clear();
        foreach (int bucket in buckets)
        {
            counts[bucket - least]++;
        }

        int offset = 0;
        for (int below = counts[0]; below <= at; below += counts[offset])
        {
            offset++;
        }

        return least + offset;
    }

    /// <summary>What a bucket that waits answers with: a positive value's index, or a negative one's complement.</summary>
    private double Of(int bucket)
    {
        (double lower, double upper) = BoundsOf(bucket >= 0 ? bucket : ~bucket);
        return bucket >= 0 ? Estimate(lower, upper) : Estimate(-upper, -lower);
    }

    /// <summary>Whether <paramref name="rank"/> lies in <paramref name="buckets"/>, a value each in order, past the values <paramref name="below"/>: the bucket it lies at, or their count added.</summary>
    private static bool Lies(ReadOnlySpan<int> buckets, double rank, ref long below, out int bucket)
    {
        if (below + buckets.Length > rank)
        {
            bucket = buckets[(int)((long)rank - below)];
            return true;
        }

        below += buckets.Length;
        bucket = buckets.IsEmpty ? 0 : buckets[^1];
        return false;
    }

    /// <summary>How many of <paramref name="buckets"/>, ascending, lie before <paramref name="bound"/>.</summary>
    private static int Before(ReadOnlySpan<int> buckets, int bound)
    {
        int low = 0;
        int high = buckets.Length;
        while (low < high)
        {
            int middle = (low + high) >> 1;
            if (buckets[middle] < bound)
            {
                low = middle + 1;
            }
            else
            {
                high = middle;
            }
        }

        return low;
    }

    /// <summary>Where the positive values' buckets start among <paramref name="waiting"/>, ascending.</summary>
    private static int FirstPositive(ReadOnlySpan<int> waiting) => Before(waiting, 0);

    /// <summary>Counts, of the buckets that wait, those a window holds; the others wait on.</summary>
    private void CountHeld()
    {
        bool positive = _positive.Dense(out Span<long> above, out int firstAbove);
        bool negative = _negative.Dense(out Span<long> under, out int firstUnder);
        if (!positive && !negative)
        {
            return;
        }

        Span<int> waiting = Room[.._waits];
        int kept = 0;
        for (int i = 0; i < waiting.Length; i++)
        {
            int bucket = waiting[i];
            Span<long> window = bucket >= 0 ? above : under;
            int at = bucket >= 0 ? bucket - firstAbove : ~bucket - firstUnder;
            if ((uint)at < (uint)window.Length)
            {
                window[at]++;
            }
            else
            {
                waiting[kept++] = bucket;
            }
        }

        _waits = kept;
    }

    /// <summary>The value a bucket answers with: <c>2LU / (L + U)</c>, as close relatively to either end; 0 for the zeros.</summary>
    internal static double Estimate(double lower, double upper)
    {
        if (lower == 0 && upper == 0)
        {
            return 0;
        }

        if (double.IsInfinity(lower) || double.IsInfinity(upper))
        {
            return double.IsInfinity(lower) ? lower : upper;
        }

        return 2 * lower * (upper / (lower + upper));
    }

    /// <summary>The buckets of each store, written for a spill or a state: zeros and count, then each store's entries.</summary>
    public void Write(Action<long> word)
    {
        word(Count);
        word(Zeros);
        for (int side = 0; side < 2; side++)
        {
            List<(int Index, long Count)> entries = Entries(negative: side == 0);
            word(entries.Count);
            foreach ((int index, long count) in entries)
            {
                word(index);
                word(count);
            }
        }
    }

    /// <summary>
    /// The sketch as a table of sketches holds it, in varints: its grid's bits, its zeros, then each store's buckets, the
    /// negative's then the positive's, as their count and each one's index, the gap from the one before, and its count.
    /// A bucket's gap takes a byte where its neighbours hold values, and a count of fewer than 128 another.
    /// </summary>
    public void Encode(IBufferWriter<byte> into)
    {
        Span<byte> head = into.GetSpan(3 * MaxVarint);
        int at = Varint(head, (ulong)Bits);
        at += Varint(head[at..], (ulong)Zeros);
        into.Advance(at);
        if (_waits > 0)
        {
            Store.Encode(Entries(negative: true), into);
            Store.Encode(Entries(negative: false), into);
            return;
        }

        _negative.Encode(into);
        _positive.Encode(into);
    }

    /// <summary>
    /// Adds the counts of a sketch <see cref="Encode"/> wrote to this one's: its buckets mapped onto this grid, which is
    /// as fine or coarser, a bucket of <c>k</c> bits the bucket of <c>k - s</c> bits its index shifted by <c>s</c> names,
    /// so that the counts are those this grid gives the same values.
    /// </summary>
    /// <exception cref="VortexFormatException">The bytes do not hold a sketch, or one of a coarser grid.</exception>
    public void MergeEncoded(ReadOnlySpan<byte> bytes)
    {
        try
        {
            MergeEncodedChecked(bytes);
        }
        catch (OverflowException overflow)
        {
            // Bytes that count past a long, or name a bucket past an int, hold no sketch: a format error, as every other
            // bytes that hold none, not the arithmetic's own.
            throw new VortexFormatException("A sketch counts past a long, or names a bucket past an int.", overflow);
        }
    }

    private void MergeEncodedChecked(ReadOnlySpan<byte> bytes)
    {
        int at = 0;
        int bits = checked((int)ReadVarint(bytes, ref at));
        if (bits < Bits || bits > MaxBits)
        {
            throw new VortexFormatException($"A sketch of {bits} mantissa bits merges into one of {Bits}: a grid merges into itself or a coarser one.");
        }

        int shift = bits - Bits;
        long zeros = checked((long)ReadVarint(bytes, ref at));
        long count = zeros;
        for (int side = 0; side < 2; side++)
        {
            ulong entries = ReadVarint(bytes, ref at);
            if (entries > (ulong)bytes.Length)
            {
                throw new VortexFormatException($"A sketch's store says {entries} buckets in {bytes.Length} bytes.");
            }

            // A store that holds nothing yet, a group's first, takes the buckets as they come, sorted.
            ref Store store = ref side == 0 ? ref _negative : ref _positive;
            if (store.IsEmpty)
            {
                count = checked(count + store.Load(bytes, ref at, (int)entries, shift, _account));
                continue;
            }

            long index = 0;
            for (ulong e = 0; e < entries; e++)
            {
                index = checked(index + (long)ReadVarint(bytes, ref at));
                long held = checked((long)ReadVarint(bytes, ref at));
                count = checked(count + held);
                store.Add(checked((int)(index >> shift)), held, _account);
            }
        }

        if (at != bytes.Length)
        {
            throw new VortexFormatException($"A sketch holds {bytes.Length - at} bytes past its buckets.");
        }

        Count += count;
        Zeros += zeros;
    }

    /// <summary>The most bytes a varint of 64 bits takes.</summary>
    internal const int MaxVarint = 10;

    /// <summary>Writes <paramref name="value"/> as the varint <see cref="Encode"/> writes, and returns its bytes.</summary>
    internal static int Varint(Span<byte> into, ulong value)
    {
        int at = 0;
        while (value >= 0x80)
        {
            into[at++] = (byte)(value | 0x80);
            value >>= 7;
        }

        into[at++] = (byte)value;
        return at;
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> bytes, ref int at)
    {
        ulong value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (at >= bytes.Length)
            {
                throw new VortexFormatException("A sketch ends inside a varint.");
            }

            byte b = bytes[at++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80)
            {
                return value;
            }
        }

        throw new VortexFormatException("A sketch holds a varint of more than 64 bits.");
    }

    /// <summary>A sketch read back from the words <see cref="Write"/> wrote, a spill's or a test's, its arrays from <paramref name="account"/> when one is given.</summary>
    internal static QuantileSketch Read<TWords>(int bits, ref TWords words, TableArrays? account = null)
        where TWords : IWordSource, allows ref struct
    {
        QuantileSketch sketch = new QuantileSketch(bits, account);
        bool read = false;
        try
        {
            sketch.ReadFrom(ref words);
            read = true;
            return sketch;
        }
        finally
        {
            if (!read)
            {
                sketch.Release();
            }
        }
    }

    private void ReadFrom<TWords>(ref TWords words)
        where TWords : IWordSource, allows ref struct
    {
        long count = words.NextWord();
        long zeros = words.NextWord();
        for (int side = 0; side < 2; side++)
        {
            long entries = words.NextWord();
            for (long e = 0; e < entries; e++)
            {
                // A bucket's index is never negative, and a store's window never reaches below zero to hold one: a negative
                // index, of a spill's file gone wrong, widened the window without end.
                long index = words.NextWord();
                if ((ulong)index > int.MaxValue)
                {
                    throw new VortexFormatException($"A sketch read back names bucket {index}, outside the indices a sketch holds.");
                }

                AddBucket(negative: side == 0, (int)index, words.NextWord());
            }
        }

        SetTotals(count, zeros);
    }

    /// <summary>A sketch read back from the words <paramref name="word"/> hands out one at a time.</summary>
    internal static QuantileSketch Read(int bits, Func<long> word)
    {
        WordsOf words = new WordsOf(word);
        return Read(bits, ref words);
    }

    /// <summary>Adds a bucket's count as read back, its values already counted by <see cref="SetTotals"/>.</summary>
    internal void AddBucket(bool negative, int index, long count)
    {
        if (negative)
        {
            _negative.Add(index, count, _account);
        }
        else
        {
            _positive.Add(index, count, _account);
        }
    }

    /// <summary>Sets the values counted and the zeros among them, as read back with the buckets.</summary>
    internal void SetTotals(long count, long zeros)
    {
        Count = count;
        Zeros = zeros;
    }

    private int Index(double magnitude) => Index(magnitude, _shift);

    /// <summary>A bucket's bounds; the infinity's bucket is the infinity alone, past which the bits name NaNs.</summary>
    private (double Lower, double Upper) BoundsOf(int index)
    {
        double lower = BitConverter.Int64BitsToDouble((long)index << _shift);
        return double.IsInfinity(lower) ? (lower, lower) : (lower, BitConverter.Int64BitsToDouble((long)(index + 1) << _shift));
    }

    /// <summary>
    /// The counts of one sign's buckets: sorted indices while few, a dense window past them, and past a window of
    /// <see cref="MaxWindow"/> buckets a map of the buckets that hold values.
    /// </summary>
    private struct Store
    {
        // Blocks of the pool, a power of two of elements each, held as their bytes alone: a sketch a group by the hundred
        // thousand, its fields 8 bytes each as arrays were.
        private ScratchBlock<int> _keys;
        private ScratchBlock<long> _counts;
        private int _sparse;

        // The dense window, none while sparse: counts of indices from _low on.
        private ScratchBlock<long> _window;
        private int _low;

        // The buckets of values too far apart for a window, by index: what a grid of many bits over a wide range holds.
        private Dictionary<int, long>? _wide;

        internal readonly long Bytes =>
            _wide is { } wide ? (long)wide.Count * WideEntryBytes
            : !_window.IsDefault ? (long)_window.Length * sizeof(long)
            : ((long)_keys.Length * sizeof(int)) + ((long)_counts.Length * sizeof(long));

        /// <summary>The bytes of the store no account counts by itself: its map.</summary>
        internal readonly long UncountedBytes => (long)(_wide?.Count ?? 0) * WideEntryBytes;

        /// <summary>Whether the store holds no bucket and no window or map: a sparse one, empty, perhaps with its blocks.</summary>
        internal readonly bool IsEmpty => _sparse == 0 && _window.IsDefault && _wide is null;

        /// <summary>Whether the store is a dense window, or holds no bucket.</summary>
        internal readonly bool IsWindowOrEmpty => !_window.IsDefault || (_sparse == 0 && _wide is null);

        /// <summary>Whether the store is a dense window, and its counts and the index of its first, which a run of adds reads in place.</summary>
        internal readonly bool Dense(out Span<long> window, out int low)
        {
            window = _window.AsSpan();
            low = _low;
            return !_window.IsDefault;
        }

        /// <summary>Adds a bucket's count, and returns the bytes the store grew by: zero unless an array grew, from <paramref name="account"/> when one is given.</summary>
        internal long Add(int index, long count, TableArrays? account)
        {
            if (_wide is { } wide)
            {
                ref long held = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(wide, index, out bool existed);
                held += count;
                return existed ? 0 : WideEntryBytes;
            }

            if (!_window.IsDefault)
            {
                int at = index - _low;
                if ((uint)at < (uint)_window.Length)
                {
                    _window[at] += count;
                    return 0;
                }

                long before = Bytes;
                Widen(index, account);
                Add(index, count, account);
                return Bytes - before;
            }

            long grown = 0;
            if (_keys.IsDefault)
            {
                (_keys, _counts) = TakeBoth(account, 4);
                grown = Bytes;
            }

            int found = _keys.AsSpan(0, _sparse).BinarySearch(index);
            if (found >= 0)
            {
                _counts[found] += count;
                return grown;
            }

            int insert = ~found;
            if (_sparse == _keys.Length)
            {
                long before = Bytes;
                if (_sparse >= SparseLimit)
                {
                    Densify(account);
                    Add(index, count, account);
                    return grown + Bytes - before;
                }

                (ScratchBlock<int> keys, ScratchBlock<long> counts) = TakeBoth(account, _keys.Length * 2);
                _keys.AsSpan().CopyTo(keys.AsSpan());
                _counts.AsSpan().CopyTo(counts.AsSpan());
                Give(account, _keys);
                Give(account, _counts);
                (_keys, _counts) = (keys, counts);
                grown += Bytes - before;
            }

            _keys.AsSpan(insert, _sparse - insert).CopyTo(_keys.AsSpan(insert + 1));
            _counts.AsSpan(insert, _sparse - insert).CopyTo(_counts.AsSpan(insert + 1));
            _keys[insert] = index;
            _counts[insert] = count;
            _sparse++;
            return grown;
        }

        /// <summary>
        /// Whether the store is a window that holds every index of [<paramref name="low"/>, <paramref name="high"/>], made or
        /// widened for them: for <paramref name="indices"/> of them, more than a sparse store holds.
        /// </summary>
        internal bool Cover(int low, int high, int indices, TableArrays? account)
        {
            if (_wide is null && _window.IsDefault && (indices > SparseLimit || _sparse == SparseLimit))
            {
                int first = _sparse == 0 ? low : Math.Min(low, _keys[0]);
                long span = (long)(_sparse == 0 ? high : Math.Max(high, _keys[_sparse - 1])) - first + 1;
                if (span <= MaxWindow)
                {
                    Densify(first, (int)span, account);
                }
            }

            if (!_window.IsDefault && low < _low)
            {
                Widen(low, account);
            }

            if (!_window.IsDefault && high >= _low + _window.Length)
            {
                Widen(high, account);
            }

            return !_window.IsDefault;
        }

        /// <summary>Counts each of <paramref name="indices"/> once, or of their complements, in the window that holds them (<see cref="Cover"/>).</summary>
        internal readonly void Count(ReadOnlySpan<int> indices, bool complements)
        {
            if (indices.IsEmpty)
            {
                return;
            }

            Span<long> window = _window;
            int origin = _low;
            int flip = complements ? -1 : 0;
            foreach (int index in indices)
            {
                window[(index ^ flip) - origin]++;
            }
        }
                long span = (long)(_sparse == 0 ? high : Math.Max(high, _keys[_sparse - 1])) - first + 1;
                if (span <= MaxWindow)
                {
                    Densify(first, (int)span, account);
                }
            }

            if (!_window.IsDefault && low < _low)
            {
                Widen(low, account);
            }

            if (!_window.IsDefault && high >= _low + _window.Length)
            {
                Widen(high, account);
            }

            if (_window.IsDefault)
            {
                foreach (int index in indices)
                {
                    Add(index, 1, account);
                }

                return;
            }

            Span<long> window = _window;
            int origin = _low;
            foreach (int index in indices)
            {
                window[index - origin]++;
            }
        }

        /// <summary>Forgets every count and gives its arrays back to <paramref name="account"/>, when they came from one.</summary>
        internal void Release(TableArrays? account)
        {
            if (account is not null)
            {
                Give(account, _keys);
                Give(account, _counts);
                Give(account, _window);
            }

            _keys = default;
            _counts = default;
            _window = default;
            _wide = null;
            _sparse = 0;
        }

        /// <summary>Forgets every count, a dense window or a map kept as it is, emptied.</summary>
        internal void Clear()
        {
            _window.Clear();

            _wide?.Clear();
            _sparse = 0;
        }

        /// <summary>
        /// Fills the store, which holds no bucket (<see cref="IsEmpty"/>), with the <paramref name="entries"/> buckets of an
        /// encoded store that <paramref name="bytes"/> holds from <paramref name="at"/> on, ascending, each index brought
        /// <paramref name="shift"/> bits coarser, and returns their counts: its arrays taken once, at the length and in the
        /// form the buckets need, sparse, a window or a map, as adding them one by one would leave them, which grew the arrays
        /// four times from the account, gave each back, and searched the indices for each bucket.
        /// </summary>
        internal long Load(ReadOnlySpan<byte> bytes, ref int at, int entries, int shift, TableArrays? account)
        {
            // A first pass for the buckets the indices fall in, once coarser, and the first and the last of them.
            int from = at;
            long index = 0;
            long first = -1;
            long last = -1;
            int buckets = 0;
            for (int e = 0; e < entries; e++)
            {
                index = checked(index + (long)ReadVarint(bytes, ref at));
                _ = ReadVarint(bytes, ref at);
                long bucket = index >> shift;
                if (bucket != last)
                {
                    first = buckets++ == 0 ? bucket : first;
                    last = bucket;
                }
            }

            at = from;
            long span = last - first + 1;
            if (buckets > SparseLimit)
            {
                // A window over the buckets, or a map of them past MaxWindow, as Densify leaves the sorted indices.
                Give(account, _keys);
                Give(account, _counts);
                _keys = default;
                _counts = default;
                if (span > MaxWindow)
                {
                    _wide = new Dictionary<int, long>(2 * buckets);
                }
                else
                {
                    _window = Take<long>(account, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max((int)span, SparseLimit * 2)));
                    _low = checked((int)first);
                }
            }
            else if (buckets > 0 && _keys.Length < buckets)
            {
                Give(account, _keys);
                Give(account, _counts);
                (_keys, _counts) = (default, default);
                (_keys, _counts) = TakeBoth(account, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(buckets, 4)));
            }

            long count = 0;
            index = 0;
            for (int e = 0; e < entries; e++)
            {
                index = checked(index + (long)ReadVarint(bytes, ref at));
                long held = checked((long)ReadVarint(bytes, ref at));
                count = checked(count + held);
                int bucket = checked((int)(index >> shift));
                if (_wide is { } wide)
                {
                    System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(wide, bucket, out _) += held;
                }
                else if (!_window.IsDefault)
                {
                    _window[bucket - _low] += held;
                }
                else if (_sparse > 0 && _keys[_sparse - 1] == bucket)
                {
                    _counts[_sparse - 1] += held;
                }
                else
                {
                    _keys[_sparse] = bucket;
                    _counts[_sparse] = held;
                    _sparse++;
                }
            }

            return count;
        }

        /// <summary>Adds this store's counts into <paramref name="into"/>, whose arrays come from <paramref name="account"/> when one is given.</summary>
        internal readonly void AddTo(ref Store into, TableArrays? account)
        {
            // A store that holds nothing yet, a group's first, takes this one's form and counts at once.
            if (into.IsEmpty)
            {
                into.CopyFrom(in this, account);
                return;
            }

            if (_wide is { } wide)
            {
                foreach ((int index, long count) in wide)
                {
                    into.Add(index, count, account);
                }

                return;
            }

            if (!_window.IsDefault)
            {
                ScratchBlock<long> window = _window;
                for (int i = 0; i < window.Length; i++)
                {
                    if (window[i] != 0)
                    {
                        into.Add(_low + i, window[i], account);
                    }
                }

                return;
            }

            for (int i = 0; i < _sparse; i++)
            {
                into.Add(_keys[i], _counts[i], account);
            }
        }

        /// <summary>
        /// Moves this store's counts into <paramref name="into"/>, each gone from here once it is there: refused room halfway,
        /// those left are here still.
        /// </summary>
        internal void DrainTo(ref Store into, TableArrays? account)
        {
            if (IsEmpty)
            {
                return;
            }

            if (into.IsEmpty)
            {
                into.CopyFrom(in this, account);
                Clear();
                return;
            }

            if (_wide is { } wide)
            {
                foreach ((int index, long count) in wide)
                {
                    into.Add(index, count, account);
                    wide.Remove(index);
                }

                return;
            }

            ScratchBlock<long> window = _window;
            for (int i = 0; i < window.Length; i++)
            {
                if (window[i] != 0)
                {
                    into.Add(_low + i, window[i], account);
                    window[i] = 0;
                }
            }

            for (; _sparse > 0; _sparse--)
            {
                into.Add(_keys[_sparse - 1], _counts[_sparse - 1], account);
            }
        }

        /// <summary>
        /// Takes the form and the counts of <paramref name="source"/> into the store, which holds no bucket
        /// (<see cref="IsEmpty"/>): a sparse store's sorted indices, a window or a map, its arrays from
        /// <paramref name="account"/> when one is given.
        /// </summary>
        private void CopyFrom(in Store source, TableArrays? account)
        {
            if (source._wide is null && source._window.IsDefault)
            {
                int buckets = source._sparse;
                if (buckets > 0 && _keys.Length < buckets)
                {
                    Give(account, _keys);
                    Give(account, _counts);
                    (_keys, _counts) = (default, default);
                    (_keys, _counts) = TakeBoth(account, source._keys.Length);
                }

                source._keys.AsSpan(0, buckets).CopyTo(_keys);
                source._counts.AsSpan(0, buckets).CopyTo(_counts);
                _sparse = buckets;
                return;
            }

            Give(account, _keys);
            Give(account, _counts);
            _keys = default;
            _counts = default;
            if (source._wide is { } wide)
            {
                _wide = new Dictionary<int, long>(wide);
                return;
            }

            ScratchBlock<long> window = Take<long>(account, source._window.Length);
            source._window.AsSpan().CopyTo(window);
            _window = window;
            _low = source._low;
        }

        /// <summary>The buckets of <paramref name="sorted"/>, ascending, as <see cref="QuantileSketch.Encode"/> writes them.</summary>
        internal static void Encode(List<(int Index, long Count)> sorted, IBufferWriter<byte> into)
        {
            Span<byte> count = into.GetSpan(MaxVarint);
            into.Advance(Varint(count, (ulong)sorted.Count));
            int last = 0;
            foreach ((int index, long held) in sorted)
            {
                Span<byte> entry = into.GetSpan(2 * MaxVarint);
                int at = Varint(entry, (ulong)(index - last));
                at += Varint(entry[at..], (ulong)held);
                into.Advance(at);
                last = index;
            }
        }

        /// <summary>The buckets that hold values, as <see cref="QuantileSketch.Encode"/> writes them: their count, then each one's gap and count.</summary>
        internal readonly void Encode(IBufferWriter<byte> into)
        {
            // A map's buckets, put in order first.
            if (_wide is not null)
            {
                Encode(Entries(), into);
                return;
            }

            int entries = 0;
            bool dense = !_window.IsDefault;
            if (dense)
            {
                foreach (long count in _window.AsSpan())
                {
                    entries += count != 0 ? 1 : 0;
                }
            }
            else
            {
                entries = _sparse;
            }

            Span<byte> head = into.GetSpan(MaxVarint);
            into.Advance(Varint(head, (ulong)entries));
            int previous = 0;
            for (int i = 0; i < (dense ? _window.Length : _sparse); i++)
            {
                (int index, long count) = dense ? (_low + i, _window[i]) : (_keys[i], _counts[i]);
                if (count == 0)
                {
                    continue;
                }

                Span<byte> entry = into.GetSpan(2 * MaxVarint);
                int at = Varint(entry, (ulong)(index - previous));
                at += Varint(entry[at..], (ulong)count);
                into.Advance(at);
                previous = index;
            }
        }

        /// <summary>
        /// The index of the first bucket, in ascending order of index or descending, at which the counts added to
        /// <paramref name="below"/> pass <paramref name="rank"/>; null when none does, every count added.
        /// </summary>
        internal readonly int? Find(bool descending, double rank, ref long below)
        {
            if (_wide is not null)
            {
                List<(int Index, long Count)> sorted = Entries();
                for (int i = 0; i < sorted.Count; i++)
                {
                    (int index, long count) = sorted[descending ? sorted.Count - 1 - i : i];
                    below += count;
                    if (below > rank)
                    {
                        return index;
                    }
                }

                return null;
            }

            if (!_window.IsDefault)
            {
                ScratchBlock<long> window = _window;
                for (int i = 0; i < window.Length; i++)
                {
                    int at = descending ? window.Length - 1 - i : i;
                    below += window[at];
                    if (window[at] != 0 && below > rank)
                    {
                        return _low + at;
                    }
                }

                return null;
            }

            for (int i = 0; i < _sparse; i++)
            {
                int at = descending ? _sparse - 1 - i : i;
                below += _counts[at];
                if (below > rank)
                {
                    return _keys[at];
                }
            }

            return null;
        }

        /// <summary>The indices that hold values and their counts, ascending.</summary>
        internal readonly List<(int Index, long Count)> Entries()
        {
            List<(int Index, long Count)> entries = [];
            if (_wide is { } wide)
            {
                foreach ((int index, long count) in wide)
                {
                    if (count != 0)
                    {
                        entries.Add((index, count));
                    }
                }

                entries.Sort(static (left, right) => left.Index.CompareTo(right.Index));
                return entries;
            }

            if (!_window.IsDefault)
            {
                ScratchBlock<long> window = _window;
                for (int i = 0; i < window.Length; i++)
                {
                    if (window[i] != 0)
                    {
                        entries.Add((_low + i, window[i]));
                    }
                }

                return entries;
            }

            for (int i = 0; i < _sparse; i++)
            {
                entries.Add((_keys[i], _counts[i]));
            }

            return entries;
        }

        /// <summary>
        /// Leaves the sorted indices for a dense window over the ones they span, a power of two long, or for a map of them
        /// when that window would pass <see cref="MaxWindow"/> buckets; the indices' arrays go back to <paramref name="account"/>.
        /// </summary>
        private void Densify(TableArrays? account)
        {
            int low = _keys[0];
            long span = (long)_keys[_sparse - 1] - low + 1;
            if (span > MaxWindow)
            {
                Dictionary<int, long> wide = new Dictionary<int, long>(2 * _sparse);
                for (int i = 0; i < _sparse; i++)
                {
                    wide[_keys[i]] = _counts[i];
                }

                _wide = wide;
            }
            else
            {
                Densify(low, (int)span, account);
                return;
            }

            Give(account, _keys);
            Give(account, _counts);
            _keys = default;
            _counts = default;
            _sparse = 0;
        }

        /// <summary>Leaves the sorted indices for a dense window of <paramref name="span"/> buckets at least from <paramref name="low"/> on, which holds them.</summary>
        private void Densify(int low, int span, TableArrays? account)
        {
            ScratchBlock<long> window = Take<long>(account, (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(span, SparseLimit * 2)));
            for (int i = 0; i < _sparse; i++)
            {
                window[_keys[i] - low] = _counts[i];
            }

            _window = window;
            _low = low;
            Give(account, _keys);
            Give(account, _counts);
            _keys = default;
            _counts = default;
            _sparse = 0;
        }

        /// <summary>
        /// Grows the window to hold <paramref name="index"/>, by half its length again at least each way it grows, a power
        /// of two long; or, when it would pass <see cref="MaxWindow"/> buckets, leaves it for a map of the buckets it holds.
        /// The window it leaves goes back to <paramref name="account"/>.
        /// </summary>
        private void Widen(int index, TableArrays? account)
        {
            ScratchBlock<long> window = _window;
            int low = Math.Min(_low, index);
            int high = Math.Max(_low + window.Length - 1, index);
            int slack = window.Length / 2;
            int newLow = index < _low ? Math.Max(0, low - slack) : _low;
            long length = (long)high - newLow + 1 + (index > _low ? slack : 0);
            if (length > MaxWindow)
            {
                Dictionary<int, long> wide = new Dictionary<int, long>();
                for (int i = 0; i < window.Length; i++)
                {
                    if (window[i] != 0)
                    {
                        wide[_low + i] = window[i];
                    }
                }

                _wide = wide;
                _window = default;
                Give(account, window);
                return;
            }

            ScratchBlock<long> grown = Take<long>(account, (int)BitOperations.RoundUpToPowerOf2((uint)length));
            window.AsSpan().CopyTo(grown.AsSpan(_low - newLow));
            Give(account, window);
            _window = grown;
            _low = newLow;
        }

        /// <summary>
        /// A block of <paramref name="length"/> zeros, a power of two, rented under <paramref name="account"/> when one is
        /// given, made at its size otherwise, as a sketch with no account's arrays were, which its answers may keep; held
        /// whole.
        /// </summary>
        internal static ScratchBlock<T> Take<T>(TableArrays? account, int length)
            where T : unmanaged =>
            ScratchBlock<T>.Whole(account is null ? Blocks.Allocate<T>(length) : account.Rent<T>(length, zeroed: true));

        /// <summary>Indices and counts, <paramref name="length"/> of each: both, or neither.</summary>
        private static (ScratchBlock<int> Keys, ScratchBlock<long> Counts) TakeBoth(TableArrays? account, int length)
        {
            account?.Ahead(Blocks.BytesFor<int>(length) + Blocks.BytesFor<long>(length));
            return (Take<int>(account, length), Take<long>(account, length));
        }

        /// <summary>Gives <paramref name="block"/> back to <paramref name="account"/>, when both are: a sketch with no account leaves its blocks to the collector.</summary>
        internal static void Give<T>(TableArrays? account, ScratchBlock<T> block)
            where T : unmanaged
        {
            if (account is not null && !block.IsDefault)
            {
                account.Return(block.Block);
            }
        }

            block.AsSpan().CopyTo(grown.AsSpan());
            Give(account, block);
            block = grown;
        }
    }
}
