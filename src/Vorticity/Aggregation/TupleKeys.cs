using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Paging;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Aggregating;

/// <summary>
/// The values of a key of several columns side by side in 64 bytes, eight words: each text a word, each
/// integer its bytes, a byte of flags for the nulls (<see cref="TupleLayout"/>). Its words compared at
/// once; its order is the words', which only a table needs.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct KeyTuple : IEquatable<KeyTuple>, IComparable<KeyTuple>
{
    internal ulong W0;
    internal ulong W1;
    internal ulong W2;
    internal ulong W3;
    internal ulong W4;
    internal ulong W5;
    internal ulong W6;
    internal ulong W7;

    public readonly bool Equals(KeyTuple other) =>
        ((W0 ^ other.W0) | (W1 ^ other.W1) | (W2 ^ other.W2) | (W3 ^ other.W3) | (W4 ^ other.W4) | (W5 ^ other.W5) | (W6 ^ other.W6) | (W7 ^ other.W7)) == 0;

    public readonly int CompareTo(KeyTuple other)
    {
        int c = W0.CompareTo(other.W0);
        c = c != 0 ? c : W1.CompareTo(other.W1);
        c = c != 0 ? c : W2.CompareTo(other.W2);
        c = c != 0 ? c : W3.CompareTo(other.W3);
        c = c != 0 ? c : W4.CompareTo(other.W4);
        c = c != 0 ? c : W5.CompareTo(other.W5);
        c = c != 0 ? c : W6.CompareTo(other.W6);
        return c != 0 ? c : W7.CompareTo(other.W7);
    }

    public override readonly bool Equals(object? obj) => obj is KeyTuple other && Equals(other);

    public override readonly int GetHashCode() => (int)KeyWords.Of(this).Low;

    /// <summary>
    /// The tuple's eight words folded into two by four products of 128 bits, the halves of each xored, as
    /// rapidhash mixes: a table that hashes the two words weakly, unseeded, still spreads tuples that differ
    /// in any word.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal readonly (ulong Low, ulong High) Words() =>
        (Fold(W0 ^ 0x2D35_8DCC_AA6C_78A5UL, W1 ^ 0x8BB8_4B93_962E_ACC9UL) ^ Fold(W2 ^ 0x4B33_A62E_D433_D4A3UL, W3 ^ 0x4D5A_2DA5_1DE1_AA47UL),
         Fold(W4 ^ 0xA076_1D64_78BD_642FUL, W5 ^ 0xE703_7ED1_A0B4_28DBUL) ^ Fold(W6 ^ 0x9E37_79B9_7F4A_7C15UL, W7 ^ 0xC2B2_AE3D_27D4_EB4FUL));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Fold(ulong a, ulong b)
    {
        ulong high = Math.BigMul(a, b, out ulong low);
        return low ^ high;
    }
}

/// <summary>
/// Where each column of a key lies in a <see cref="KeyTuple"/>: a text a word of 16 bytes, its
/// length then its bytes as a canonical view holds a value of 12 bytes or less (<see cref="TextWord"/>);
/// an integer its bytes, as wide as its type; the nulls a bit each in the last byte. A text longer than a
/// word is a mark, a length no word has, then its number among the long texts of its table, and its hash, which is the same
/// in every table: a table finds a tuple by its words, and two tables tell one tuple by the same hash.
/// </summary>
internal sealed class TupleLayout
{
    /// <summary>The bytes of a tuple.</summary>
    internal const int Bytes = 64;

    /// <summary>The byte of the null flags, a bit a column.</summary>
    internal const int FlagsAt = Bytes - 1;

    /// <summary>The bytes of a text's word.</summary>
    internal const int WordBytes = 16;

    /// <summary>The length a long text's mark holds in place of a word's: none has it.</summary>
    private const uint LongMark = uint.MaxValue;

    private TupleLayout(ColumnShape[] shapes, int[] offsets)
    {
        Shapes = shapes;
        Offsets = offsets;
        TextColumns = Array.FindAll(Numbers.Upto(shapes.Length).ToArray(), Text);
    }

    internal ColumnShape[] Shapes { get; }

    /// <summary>The byte each column starts at.</summary>
    internal int[] Offsets { get; }

    /// <summary>The columns that are texts.</summary>
    internal int[] TextColumns { get; }

    /// <summary>
    /// The layout of a key of <paramref name="shapes"/>, or null when a tuple cannot hold it: more than eight columns, a column neither a text nor an integer, or more
    /// than 63 bytes. Texts first, each on a word, then the integers from the widest down.
    /// </summary>
    internal static TupleLayout? Of(ColumnShape[] shapes)
    {
        if (!Fits(shapes))
        {
            return null;
        }

        int[] offsets = new int[shapes.Length];
        int at = 0;
        ReadOnlySpan<int> order = [WordBytes, 8, 4, 2, 1];
        foreach (int width in order)
        {
            for (int p = 0; p < shapes.Length; p++)
            {
                if (WidthOf(shapes[p]) == width)
                {
                    offsets[p] = at;
                    at += width;
                }
            }
        }

        return new TupleLayout(shapes, offsets);
    }

    /// <summary>Whether a tuple can hold a key of <paramref name="shapes"/>, as <see cref="Of"/> decides, without making its layout.</summary>
    internal static bool Fits(ColumnShape[] shapes)
    {
        if (shapes.Length is < 2 or > 8)
        {
            return false;
        }

        int bytes = 0;
        foreach (ColumnShape shape in shapes)
        {
            int width = WidthOf(shape);
            if (width == 0)
            {
                return false;
            }

            bytes += width;
        }

        return bytes <= FlagsAt;
    }

    /// <summary>The bytes column <paramref name="shape"/> takes in a tuple: a word for a text, its width for an integer; 0 for any other.</summary>
    private static int WidthOf(ColumnShape shape) => shape.Kind switch
    {
        StorageKind.Bytes => WordBytes,
        StorageKind.Primitive => shape.PType switch
        {
            PType.I8 or PType.U8 => 1,
            PType.I16 or PType.U16 => 2,
            PType.I32 or PType.U32 => 4,
            PType.I64 or PType.U64 => 8,
            _ => 0,
        },
        _ => 0,
    };

    /// <summary>Whether column <paramref name="component"/> is a text.</summary>
    internal bool Text(int component) => Shapes[component].Kind == StorageKind.Bytes;

    /// <summary>The word of a text longer than a word holds: its mark, its number <paramref name="id"/> and its <paramref name="hash"/>.</summary>
    internal static TextWord LongWord(int id, ulong hash) => new TextWord(LongMark | ((ulong)(uint)id << 32), hash);

    /// <summary>The number of the long text a word stands for.</summary>
    internal static int LongId(TextWord word) => (int)(word.Low >> 32);

    /// <summary>The word of a long text, its number left out: the same in every table.</summary>
    internal static TextWord Shared(TextWord word) => new TextWord(LongMark, word.High);

    /// <summary>Whether a word holds a long text's mark and number rather than a text.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsLong(TextWord word) => (uint)word.Low == LongMark;

}

/// <summary>
/// A key of two to eight text and integer columns as the tuple of its values (<see cref="KeyTuple"/>): one
/// table of tuples, where <see cref="PackedKeys{TKey}"/> numbers each column in an index of its own, then
/// the tuple of the numbers. Its table is that of <see cref="FixedKeys{TValue}"/> of tuples, and beside it the texts too long
/// for a word, each once; its columns come out of the tuples, each in its type.
/// </summary>
internal sealed class TupleKeys : GroupKeys
{
    /// <summary>
    /// The rows whose tuples are made and found at a time: 64 KB of tuples a lane, in the first level of
    /// cache of current cores.
    /// </summary>
    private const int Chunk = 1 << 10;

    private readonly TupleLayout _layout;
    private readonly FixedKeys<KeyTuple> _tuples;

    // The texts longer than a word, by the number their word holds; past a keep, some of groups let go.
    private readonly ByteKeyTable _longs;
    private ScratchBlock<KeyTuple> _block;
    private ScratchBlock<TextWord> _words;

    // The words of the entries of each text column's dictionary (DictionaryTexts), and the number of the block being assigned.
    private EntryWords[]? _entries;
    private long _assigned;

    /// <summary>The texts no kept group holds any more that a keep leaves at least, not worth a pass over them.</summary>
    private const int LeastForgotten = 1_024;

    /// <summary>The keys of a plan's columns as tuples, their arrays from <paramref name="account"/>.</summary>
    internal TupleKeys(TupleLayout layout, int probeAhead, TableArrays? account)
        : this(layout, new FixedKeys<KeyTuple>(TupleShape(layout), sorted: false, probeAhead: probeAhead, account: account), account)
    {
    }

    private TupleKeys(TupleLayout layout, FixedKeys<KeyTuple> tuples, TableArrays? account)
    {
        _layout = layout;
        _tuples = tuples;
        _longs = new ByteKeyTable(account);
    }

    /// <summary>The shape a tuple's table reads: the first column's, which it never reads by.</summary>
    private static ColumnShape TupleShape(TupleLayout layout) => layout.Shapes[0];

    /// <summary>The long texts numbered so far.</summary>
    internal int LongTexts => _longs.Count;

    private TextWord LongWord(ReadOnlySpan<byte> value) => LongWord(value, MergeHash.Of(value, MergeHash.Seed));

    /// <summary>The word of a long text of hash <paramref name="hash"/>, numbered the first time.</summary>
    private TextWord LongWord(ReadOnlySpan<byte> value, ulong hash) => TupleLayout.LongWord(_longs.GetOrAdd(value, hash, out _), hash);

    /// <summary>The bytes of the text a word holds, through <paramref name="buffer"/> of 16 bytes for a short one.</summary>
    private ReadOnlySpan<byte> TextOf(TextWord word, Span<byte> buffer) =>
        TupleLayout.IsLong(word) ? _longs.KeyOf(TupleLayout.LongId(word)) : ShortTextKeys.BytesOf(word, buffer);

    internal override bool Assign(CanonicalArena arena, ReadOnlySpan<int> nodes, int rows, ReadOnlySpan<ulong> selection, Block<int> rowGroups, GroupRanges ranges)
    {
        _assigned++;
        Scratch.Grow(ref _block, Math.Min(rows, Chunk));
        for (int start = 0; start < rows; start += Chunk)
        {
            int end = Math.Min(rows, start + Chunk);
            _tuples.AssignChunk(Fill(arena, nodes, start, end), start, selection, rowGroups);
        }

        Count = _tuples.Count;
        return false;
    }

    /// <summary>The tuples of rows <paramref name="start"/> to <paramref name="end"/>, from the scratch's start.</summary>
    private Span<KeyTuple> Fill(CanonicalArena arena, ReadOnlySpan<int> nodes, int start, int end)
    {
        Span<KeyTuple> block = _block.AsSpan(0, end - start);
        block.Clear();
        ref byte first = ref Unsafe.As<KeyTuple, byte>(ref MemoryMarshal.GetReference(block));
        for (int p = 0; p < _layout.Shapes.Length; p++)
        {
            int offset = _layout.Offsets[p];
            if (_layout.Text(p))
            {
                Texts(arena, nodes[p], start, end, ref first, offset, p);
                continue;
            }

            switch (_layout.Shapes[p].PType)
            {
                case PType.I8:
                    Integers<sbyte>(arena, nodes[p], start, end, ref first, offset, p);
                    break;
                case PType.U8:
                    Integers<byte>(arena, nodes[p], start, end, ref first, offset, p);
                    break;
                case PType.I16:
                    Integers<short>(arena, nodes[p], start, end, ref first, offset, p);
                    break;
                case PType.U16:
                    Integers<ushort>(arena, nodes[p], start, end, ref first, offset, p);
                    break;
                case PType.I32:
                    Integers<int>(arena, nodes[p], start, end, ref first, offset, p);
                    break;
                case PType.U32:
                    Integers<uint>(arena, nodes[p], start, end, ref first, offset, p);
                    break;
                case PType.I64:
                    Integers<long>(arena, nodes[p], start, end, ref first, offset, p);
                    break;
                default:
                    Integers<ulong>(arena, nodes[p], start, end, ref first, offset, p);
                    break;
            }
        }

        return block;
    }

    /// <summary>
    /// A text column's words of rows <paramref name="start"/> to <paramref name="end"/> into the tuples at
    /// <paramref name="offset"/>: rows all short and none null at once, any others a row at a time.
    /// </summary>
    private void Texts(CanonicalArena arena, int node, int start, int end, ref byte first, int offset, int component)
    {
        if (arena.RecordRef(node).Kind == CanonicalKind.Dictionary)
        {
            DictionaryTexts(arena, node, start, end, ref first, offset, component);
            return;
        }

        BytesBlock values = BytesBlock.Canonical(arena, node, out ReadOnlySpan<ulong> validity);
        int rows = end - start;

        // Views this library cut are the words already: into the tuples from where they lie.
        if (validity.IsEmpty && values.TryWordsInPlace(start, rows, out ReadOnlySpan<TextWord> inPlace))
        {
            for (int i = 0; i < rows; i++)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref first, ((nint)i * TupleLayout.Bytes) + offset), inPlace[i]);
            }

            return;
        }

        Scratch.Grow(ref _words, rows);
        Span<TextWord> words = _words.AsSpan(0, rows);
        if (validity.IsEmpty && values.TryWords(start, words))
        {
            for (int i = 0; i < rows; i++)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref first, ((nint)i * TupleLayout.Bytes) + offset), words[i]);
            }

            return;
        }

        byte flag = (byte)(1 << component);
        for (int i = 0; i < rows; i++)
        {
            int row = start + i;
            ref byte tuple = ref Unsafe.Add(ref first, (nint)i * TupleLayout.Bytes);
            if (!StorageValues.IsValid(validity, row))
            {
                Unsafe.Add(ref tuple, TupleLayout.FlagsAt) |= flag;
                continue;
            }

            TextWord word = values.TryWord(row, out TextWord shortWord) ? shortWord : LongWord(values[row]);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref tuple, offset), word);
        }
    }

    /// <summary>
    /// <see cref="Texts(CanonicalArena, int, int, int, ref byte, int, int)"/> of a column kept in a dictionary: each entry's word made once, the first time a row names
    /// its code, for every block that views the dictionary (<see cref="EntryWords"/>), a long text numbered then and not
    /// again; the rows take their entry's word through their code, the dictionary never written out a row at a time.
    /// </summary>
    private void DictionaryTexts(CanonicalArena arena, int node, int start, int end, ref byte first, int offset, int component)
    {
        int entries = EncodedForms.Dictionary(arena, node, out ReadOnlySpan<uint> codes);
        BytesBlock dictionary = BytesBlock.Canonical(arena, entries, out ReadOnlySpan<ulong> validEntries);
        ReadOnlySpan<ulong> present = ArenaWords.Validity(arena, node);
        _entries ??= new EntryWords[_layout.Shapes.Length];
        _entries[component].Of(arena.OriginOf(entries), _assigned, dictionary.Length, out Span<TextWord> made, out Span<ulong> known);
        byte flag = (byte)(1 << component);
        for (int i = 0; i < end - start; i++)
        {
            int row = start + i;
            ref byte tuple = ref Unsafe.Add(ref first, (nint)i * TupleLayout.Bytes);
            int code = (int)codes[row];
            if (!StorageValues.IsValid(present, row) || !StorageValues.IsValid(validEntries, code))
            {
                Unsafe.Add(ref tuple, TupleLayout.FlagsAt) |= flag;
                continue;
            }

            if ((known[code >> 6] & (1UL << code)) == 0)
            {
                made[code] = dictionary.TryWord(code, out TextWord shortWord) ? shortWord : LongWord(dictionary[code]);
                known[code >> 6] |= 1UL << code;
            }

            Unsafe.WriteUnaligned(ref Unsafe.Add(ref tuple, offset), made[code]);
        }
    }

    /// <summary>An integer column's values of rows <paramref name="start"/> to <paramref name="end"/> into the tuples at <paramref name="offset"/>, its nulls flagged.</summary>
    private static void Integers<T>(CanonicalArena arena, int node, int start, int end, ref byte first, int offset, int component)
        where T : unmanaged
    {
        // A primitive column is read where it lies: no scratch.
        ScratchBlock<T> none = default;
        ReadOnlySpan<T> values = FixedReader.Values(arena, node, StorageKind.Primitive, ref none, out ReadOnlySpan<ulong> validity)[start..end];
        if (validity.IsEmpty)
        {
            for (int i = 0; i < values.Length; i++)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref first, ((nint)i * TupleLayout.Bytes) + offset), values[i]);
            }

            return;
        }

        byte flag = (byte)(1 << component);
        for (int i = 0; i < values.Length; i++)
        {
            ref byte tuple = ref Unsafe.Add(ref first, (nint)i * TupleLayout.Bytes);
            if (StorageValues.IsValid(validity, start + i))
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref tuple, offset), values[i]);
            }
            else
            {
                Unsafe.Add(ref tuple, TupleLayout.FlagsAt) |= flag;
            }
        }
    }

    /// <summary>The bytes of group <paramref name="group"/>'s tuple, where it lies: a tuple copied to be read took a third of q10's output.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ref byte TupleOf(int group) => ref Unsafe.As<KeyTuple, byte>(ref Unsafe.AsRef(in _tuples.KeyRef(group)));

    /// <summary>Whether column <paramref name="component"/> of a tuple is null.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsNull(ref byte tuple, int component) => ((Unsafe.Add(ref tuple, TupleLayout.FlagsAt) >> component) & 1) != 0;

    /// <summary>The value of a column of a tuple at byte <paramref name="offset"/>, as its bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T Read<T>(ref byte tuple, int offset)
        where T : unmanaged =>
        Unsafe.ReadUnaligned<T>(ref Unsafe.Add(ref tuple, offset));

    /// <summary>The bytes of text column <paramref name="component"/> of a tuple, through <paramref name="buffer"/> of 16 bytes.</summary>
    private ReadOnlySpan<byte> TextOf(ref byte tuple, int component, Span<byte> buffer) =>
        TextOf(Read<TextWord>(ref tuple, _layout.Offsets[component]), buffer);

    /// <summary>Column <paramref name="component"/> of two tuples, the right one of <paramref name="other"/>'s, by its type: a text by its bytes, an integer by its value, a null last.</summary>
    private int Compare(ref byte left, TupleKeys other, ref byte right, int component)
    {
        bool leftNull = IsNull(ref left, component);
        bool rightNull = IsNull(ref right, component);
        if (leftNull || rightNull)
        {
            return leftNull == rightNull ? 0 : leftNull ? 1 : -1;
        }

        int offset = _layout.Offsets[component];
        if (_layout.Text(component))
        {
            Span<byte> a = stackalloc byte[16];
            Span<byte> b = stackalloc byte[16];
            return TextOf(ref left, component, a).SequenceCompareTo(other.TextOf(ref right, component, b));
        }

        return _layout.Shapes[component].PType switch
        {
            PType.I8 => Read<sbyte>(ref left, offset).CompareTo(Read<sbyte>(ref right, offset)),
            PType.U8 => Read<byte>(ref left, offset).CompareTo(Read<byte>(ref right, offset)),
            PType.I16 => Read<short>(ref left, offset).CompareTo(Read<short>(ref right, offset)),
            PType.U16 => Read<ushort>(ref left, offset).CompareTo(Read<ushort>(ref right, offset)),
            PType.I32 => Read<int>(ref left, offset).CompareTo(Read<int>(ref right, offset)),
            PType.U32 => Read<uint>(ref left, offset).CompareTo(Read<uint>(ref right, offset)),
            PType.I64 => Read<long>(ref left, offset).CompareTo(Read<long>(ref right, offset)),
            _ => Read<ulong>(ref left, offset).CompareTo(Read<ulong>(ref right, offset)),
        };
    }

    internal override GroupKeys Fresh() => new TupleKeys(_layout, (FixedKeys<KeyTuple>)_tuples.Fresh(), account: null);

    internal override GroupKeys ForSpill(TableArrays? account) => new TupleKeys(_layout, (FixedKeys<KeyTuple>)_tuples.ForSpill(account), account);

    internal override long Footprint =>
        _tuples.Footprint + _longs.Footprint + ((long)_block.Length * TupleLayout.Bytes) + ((long)_words.Length * TupleLayout.WordBytes) + EntriesFootprint();

    private long EntriesFootprint()
    {
        long bytes = 0;
        foreach (EntryWords entries in _entries ?? [])
        {
            bytes += entries.Footprint;
        }

        return bytes;
    }

    internal override int NullNumber => _tuples.NullNumber;

    internal override bool Spills => true;

    internal override void Release()
    {
        _tuples.Release();
        _longs.Release();
        Count = 0;
        Scratch.Return(ref _block);
        Scratch.Return(ref _words);
        ForgetEntries();
    }

    /// <summary>Forgets the words of the dictionaries read, which hold the numbers of long texts.</summary>
    private void ForgetEntries()
    {
        foreach (ref EntryWords entries in _entries.AsSpan())
        {
            entries.Release();
        }

        _entries = null;
    }

    internal override void Keep(ReadOnlySpan<int> groups)
    {
        Forget(groups);
        _tuples.Keep(groups);
        Count = _tuples.Count;
        Renumbered();
    }

    internal override void Carry(ReadOnlySpan<int> groups)
    {
        Forget(groups);
        _tuples.Carry(groups);
        Count = _tuples.Count;
        Renumbered();
    }

    /// <summary>
    /// Forgets the long texts that none of <paramref name="groups"/>, about to be kept alone, holds, once they are most of
    /// them: the others are numbered again, and the tuples of the groups under those numbers, before their table finds them
    /// again by their words.
    /// </summary>
    private void Forget(ReadOnlySpan<int> groups)
    {
        int held = _longs.Count;
        if (held == 0 || (!groups.IsEmpty && held <= (2L * groups.Length * _layout.TextColumns.Length) + LeastForgotten))
        {
            return;
        }

        ForgetEntries();
        if (groups.IsEmpty)
        {
            _longs.Clear();
            return;
        }

        ScratchBlock<int> given = default;
        Scratch.Grow(ref given, 2 * held);
        Span<int> numbers = given.AsSpan(0, held);
        Span<int> kept = given.AsSpan(held, held);
        numbers.Clear();
        foreach (int group in groups)
        {
            ref byte tuple = ref TupleOf(group);
            foreach (int text in _layout.TextColumns)
            {
                TextWord word = Read<TextWord>(ref tuple, _layout.Offsets[text]);
                if (TupleLayout.IsLong(word))
                {
                    numbers[TupleLayout.LongId(word)] = 1;
                }
            }
        }

        int count = 0;
        for (int id = 0; id < held; id++)
        {
            if (numbers[id] != 0)
            {
                numbers[id] = count;
                kept[count++] = id;
            }
        }

        foreach (int group in groups)
        {
            ref byte tuple = ref TupleOf(group);
            foreach (int text in _layout.TextColumns)
            {
                ref byte at = ref Unsafe.Add(ref tuple, _layout.Offsets[text]);
                TextWord word = Unsafe.ReadUnaligned<TextWord>(ref at);
                if (TupleLayout.IsLong(word))
                {
                    Unsafe.WriteUnaligned(ref at, TupleLayout.LongWord(numbers[TupleLayout.LongId(word)], word.High));
                }
            }
        }

        _longs.Retain(kept[..count]);
        Scratch.Return(ref given);
    }

    internal override void MergeInto(GroupKeys target, ReadOnlySpan<int> groups, Span<int> map)
    {
        TupleKeys into = (TupleKeys)target;
        if (_longs.Count == 0)
        {
            _tuples.MergeInto(into._tuples, groups, map);
        }
        else
        {
            // The number each of the long texts has there, asked for once.
            ScratchBlock<int> given = default;
            Scratch.Grow(ref given, _longs.Count);
            try
            {
                Span<int> numbers = given.AsSpan(0, _longs.Count);
                numbers.Fill(-1);
                for (int i = 0; i < groups.Length; i++)
                {
                    KeyTuple tuple = _tuples.KeyRef(groups[i]);
                    foreach (int text in _layout.TextColumns)
                    {
                        ref byte at = ref Unsafe.Add(ref Unsafe.As<KeyTuple, byte>(ref tuple), _layout.Offsets[text]);
                        TextWord word = Unsafe.ReadUnaligned<TextWord>(ref at);
                        if (TupleLayout.IsLong(word))
                        {
                            ref int number = ref numbers[TupleLayout.LongId(word)];
                            if (number < 0)
                            {
                                number = into._longs.GetOrAdd(_longs.KeyOf(TupleLayout.LongId(word)), word.High, out _);
                            }

                            Unsafe.WriteUnaligned(ref at, TupleLayout.LongWord(number, word.High));
                        }
                    }

                    map[i] = into._tuples.Lookup(tuple);
                }
            }
            finally
            {
                Scratch.Return(ref given);
            }
        }

        into.Count = into._tuples.Count;
    }

    internal override void Hashes(ReadOnlySpan<int> groups, Span<ulong> hashes)
    {
        if (_longs.Count == 0)
        {
            _tuples.Hashes(groups, hashes);
            return;
        }

        for (int i = 0; i < groups.Length; i++)
        {
            // A long text by its hash alone: its number is this table's.
            KeyTuple tuple = _tuples.KeyRef(groups[i]);
            foreach (int text in _layout.TextColumns)
            {
                ref byte at = ref Unsafe.Add(ref Unsafe.As<KeyTuple, byte>(ref tuple), _layout.Offsets[text]);
                TextWord word = Unsafe.ReadUnaligned<TextWord>(ref at);
                if (TupleLayout.IsLong(word))
                {
                    Unsafe.WriteUnaligned(ref at, TupleLayout.Shared(word));
                }
            }

            hashes[i] = MergeHash.OfKey(tuple);
        }
    }

    /// <summary>Each tuple, then the long texts of each, in the order of the columns.</summary>
    internal override void WriteKeys(ReadOnlySpan<int> groups, SpillBuffer buffer)
    {
        Span<byte> tuples = buffer.Take(groups.Length * TupleLayout.Bytes);
        for (int i = 0; i < groups.Length; i++)
        {
            MemoryMarshal.Write(tuples[(i * TupleLayout.Bytes)..], in _tuples.KeyRef(groups[i]));
        }

        if (_longs.Count == 0)
        {
            return;
        }

        foreach (int group in groups)
        {
            foreach (int text in _layout.TextColumns)
            {
                TextWord word = Read<TextWord>(ref TupleOf(group), _layout.Offsets[text]);
                if (TupleLayout.IsLong(word))
                {
                    buffer.WriteBytes(_longs.KeyOf(TupleLayout.LongId(word)));
                }
            }
        }
    }

    internal override void ReadKeys(ref SpillReader reader, Span<int> groups)
    {
        ReadOnlySpan<byte> tuples = reader.Bytes(groups.Length * TupleLayout.Bytes);
        for (int i = 0; i < groups.Length; i++)
        {
            KeyTuple tuple = MemoryMarshal.Read<KeyTuple>(tuples[(i * TupleLayout.Bytes)..]);
            foreach (int text in _layout.TextColumns)
            {
                ref byte at = ref Unsafe.Add(ref Unsafe.As<KeyTuple, byte>(ref tuple), _layout.Offsets[text]);
                TextWord word = Unsafe.ReadUnaligned<TextWord>(ref at);
                if (TupleLayout.IsLong(word))
                {
                    Unsafe.WriteUnaligned(ref at, LongWord(reader.Bytes(), word.High));
                }
            }

            groups[i] = _tuples.Lookup(tuple);
        }

        Count = _tuples.Count;
    }

    internal override int EntryBytes => _tuples.EntryBytes;

    internal override bool Orders(int component) => true;

    internal override int CompareKeys(int a, int b, int component) => Compare(ref TupleOf(a), this, ref TupleOf(b), component);

    internal override bool IsNullKey(int group, int component) => IsNull(ref TupleOf(group), component);

    internal override bool Texts(int component) => _layout.Text(component);

    internal override ReadOnlySpan<byte> TextOf(int group, int component, Span<byte> buffer) => TextOf(ref TupleOf(group), component, buffer);

    /// <summary>An integer column's values, as <see cref="FixedKeys{TValue}"/> keys its own.</summary>
    internal override bool TryOrderKeys(ReadOnlySpan<int> groups, int component, Span<ulong> into, out bool nulls)
    {
        nulls = false;
        if (_layout.Text(component))
        {
            return false;
        }

        nulls = _layout.Shapes[component].PType switch
        {
            PType.I8 => OrderKeys<sbyte>(groups, component, into),
            PType.U8 => OrderKeys<byte>(groups, component, into),
            PType.I16 => OrderKeys<short>(groups, component, into),
            PType.U16 => OrderKeys<ushort>(groups, component, into),
            PType.I32 => OrderKeys<int>(groups, component, into),
            PType.U32 => OrderKeys<uint>(groups, component, into),
            PType.I64 => OrderKeys<long>(groups, component, into),
            _ => OrderKeys<ulong>(groups, component, into),
        };
        return true;
    }

    /// <summary>The keys of an integer column; whether one is a null that leaves it no key past the values'.</summary>
    private bool OrderKeys<TValue>(ReadOnlySpan<int> groups, int component, Span<ulong> into)
        where TValue : unmanaged, IEquatable<TValue>, IComparable<TValue>
    {
        int offset = _layout.Offsets[component];
        bool any = false;
        for (int i = 0; i < groups.Length; i++)
        {
            ref byte tuple = ref TupleOf(groups[i]);
            bool isNull = IsNull(ref tuple, component);
            any |= isNull;
            into[i] = isNull ? ulong.MaxValue : FixedKeys<TValue>.OrderKey(Read<TValue>(ref tuple, offset));
        }

        return any && Unsafe.SizeOf<TValue>() == sizeof(ulong);
    }

    internal override int CompareKeys(GroupKeys other, int a, int b, int component) => Compare(ref TupleOf(a), (TupleKeys)other, ref ((TupleKeys)other).TupleOf(b), component);

    internal override Func<int, T> Reader<T>(int component)
    {
        ColumnShape shape = _layout.Shapes[component];
        int offset = _layout.Offsets[component];
        if (_layout.Text(component))
        {
            byte[] buffer = new byte[16];
            return group =>
            {
                ref byte tuple = ref TupleOf(group);
                return IsNull(ref tuple, component) ? default! : StorageValues.BytesToClr<T>(TextOf(ref tuple, component, buffer), shape);
            };
        }

        return shape.PType switch
        {
            PType.I8 => IntegerReader<sbyte, T>(component, offset, shape),
            PType.U8 => IntegerReader<byte, T>(component, offset, shape),
            PType.I16 => IntegerReader<short, T>(component, offset, shape),
            PType.U16 => IntegerReader<ushort, T>(component, offset, shape),
            PType.I32 => IntegerReader<int, T>(component, offset, shape),
            PType.U32 => IntegerReader<uint, T>(component, offset, shape),
            PType.I64 => IntegerReader<long, T>(component, offset, shape),
            _ => IntegerReader<ulong, T>(component, offset, shape),
        };
    }

    private Func<int, T> IntegerReader<TValue, T>(int component, int offset, ColumnShape shape)
        where TValue : unmanaged =>
        group =>
        {
            ref byte tuple = ref TupleOf(group);
            return IsNull(ref tuple, component) ? default! : StorageValues.ToClr<TValue, T>(Read<TValue>(ref tuple, offset), shape);
        };

    internal override void Append(int component, ColumnStore store, ReadOnlySpan<int> groups)
    {
        int offset = _layout.Offsets[component];
        if (_layout.Text(component))
        {
            // The texts came from the column the reader checked as it decoded it, as a table of bytes appends
            // them: a short one its word, which is its view, a long one its bytes. The short ones written in
            // place up to the first null or long one, then one at a time from it.
            VarBinStore leaf = (VarBinStore)store.Leaf;
            int done = 0;
            Span<byte> views = leaf.InlineViews(groups.Length);
            ref byte view = ref MemoryMarshal.GetReference(views);
            for (; done < groups.Length; done++)
            {
                ref byte tuple = ref TupleOf(groups[done]);
                if (IsNull(ref tuple, component))
                {
                    break;
                }

                TextWord word = Read<TextWord>(ref tuple, offset);
                if (TupleLayout.IsLong(word))
                {
                    break;
                }

                ref byte at = ref Unsafe.Add(ref view, (nint)done * (2 * sizeof(ulong)));
                Unsafe.WriteUnaligned(ref at, word.Low);
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref at, sizeof(ulong)), word.High);
            }

            leaf.AdvanceViews(done);
            foreach (int group in groups[done..])
            {
                ref byte tuple = ref TupleOf(group);
                if (IsNull(ref tuple, component))
                {
                    KeyStores.AppendNull(store);
                    continue;
                }

                TextWord word = Read<TextWord>(ref tuple, offset);
                if (TupleLayout.IsLong(word))
                {
                    leaf.AppendValidated(_longs.KeyOf(TupleLayout.LongId(word)));
                }
                else
                {
                    leaf.AppendInline(word.Low, word.High);
                }
            }

            return;
        }

        switch (_layout.Shapes[component].PType)
        {
            case PType.I8:
                AppendIntegers<sbyte>(component, offset, store, groups);
                break;
            case PType.U8:
                AppendIntegers<byte>(component, offset, store, groups);
                break;
            case PType.I16:
                AppendIntegers<short>(component, offset, store, groups);
                break;
            case PType.U16:
                AppendIntegers<ushort>(component, offset, store, groups);
                break;
            case PType.I32:
                AppendIntegers<int>(component, offset, store, groups);
                break;
            case PType.U32:
                AppendIntegers<uint>(component, offset, store, groups);
                break;
            case PType.I64:
                AppendIntegers<long>(component, offset, store, groups);
                break;
            default:
                AppendIntegers<ulong>(component, offset, store, groups);
                break;
        }
    }

    /// <summary>An integer column's values, read in place in their tuples: into the column's values at once when they are as wide, as <see cref="FixedKeys{TValue}"/> appends its own.</summary>
    private void AppendIntegers<TValue>(int component, int offset, ColumnStore store, ReadOnlySpan<int> groups)
        where TValue : unmanaged
    {
        FixedStore? leaf = store.Leaf is FixedStore fixedStore && fixedStore.Width == Unsafe.SizeOf<TValue>() ? fixedStore : null;

        // Into the values at once up to the first null, then one at a time from it.
        int done = 0;
        if (leaf is not null)
        {
            Span<TValue> into = leaf.GetSpan<TValue>(groups.Length);
            for (; done < groups.Length; done++)
            {
                ref byte tuple = ref TupleOf(groups[done]);
                if (IsNull(ref tuple, component))
                {
                    break;
                }

                into[done] = Read<TValue>(ref tuple, offset);
            }

            leaf.Advance(done);
        }

        foreach (int group in groups[done..])
        {
            ref byte tuple = ref TupleOf(group);
            if (IsNull(ref tuple, component))
            {
                KeyStores.AppendNull(store);
            }
            else if (leaf is not null)
            {
                leaf.Append(Read<TValue>(ref tuple, offset));
            }
            else
            {
                KeyStores.AppendFixed(store, Read<TValue>(ref tuple, offset), StorageKind.Primitive);
            }
        }
    }

    /// <summary>
    /// The words of a dictionary's entries, and which of them are made: kept from a block to the next while they view the
    /// same dictionary, when the arena names it (<see cref="CanonicalArena.OriginOf"/>), and for one block otherwise.
    /// </summary>
    private struct EntryWords
    {
        private ScratchBlock<TextWord> _words;
        private ScratchBlock<ulong> _made;
        private CanonicalOrigin _origin;
        private long _block;

        internal readonly long Footprint => ((long)_words.Length * TupleLayout.WordBytes) + ((long)_made.Length * sizeof(ulong));

        /// <summary>The words of the <paramref name="count"/> entries of the dictionary <paramref name="origin"/> names, or of the one of <paramref name="block"/>.</summary>
        internal void Of(CanonicalOrigin origin, long block, int count, out Span<TextWord> words, out Span<ulong> made)
        {
            int marks = (count + 63) >> 6;
            if (origin.IsKnown ? origin != _origin : block != _block)
            {
                Scratch.Grow(ref _words, count);
                Scratch.Grow(ref _made, marks);
                _made.AsSpan(0, marks).Clear();
                _origin = origin;
            }

            _block = block;
            words = _words.AsSpan(0, count);
            made = _made.AsSpan(0, marks);
        }

        internal void Release()
        {
            Scratch.Return(ref _words);
            Scratch.Return(ref _made);
        }
    }
}
