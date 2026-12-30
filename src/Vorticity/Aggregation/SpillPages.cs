using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Vorticity.Buffers;

namespace Vorticity.Aggregating;

/// <summary>
/// Where the keys and the states of a few groups are written, a chunk: in the page they go to, from where the last chunk
/// ended. A chunk the page has no room for goes on in a block aside, whole, and is copied to the next page, or cut over
/// several when none holds it (<see cref="PacketWriter"/>).
/// </summary>
internal sealed class SpillBuffer
{
    // What the chunk is written in, from where it begins to where it ends: the page, or the block aside.
    private byte[] _bytes = [];
    private int _from;
    private int _past;
    private byte[]? _aside;

    /// <summary>The bytes of the chunk so far; a place in it for <see cref="Patch"/>.</summary>
    internal int Length => _past - _from;

    /// <summary>Whether the page had no room for the chunk, which lies aside.</summary>
    internal bool IsAside => _aside is not null && ReferenceEquals(_bytes, _aside);

    /// <summary>The chunk.</summary>
    internal ReadOnlySpan<byte> Chunk => _bytes.AsSpan(_from, Length);

    /// <summary>A chunk begins at byte <paramref name="from"/> of <paramref name="page"/>.</summary>
    internal void Begin(byte[] page, int from)
    {
        _bytes = page;
        _from = from;
        _past = from;
    }

    /// <summary>The next <paramref name="bytes"/> bytes of the chunk, to write.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> Take(int bytes)
    {
        int at = _past;
        if (at + (long)bytes > _bytes.Length)
        {
            return Beside(bytes);
        }

        _past = at + bytes;
        return _bytes.AsSpan(at, bytes);
    }

    /// <summary>Writes a value.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Write<T>(T value)
        where T : unmanaged => MemoryMarshal.Write(Take(Unsafe.SizeOf<T>()), in value);

    /// <summary>Writes the length of <paramref name="value"/>, then its bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void WriteBytes(ReadOnlySpan<byte> value)
    {
        Span<byte> taken = Take(sizeof(int) + value.Length);
        MemoryMarshal.Write(taken, value.Length);
        value.CopyTo(taken[sizeof(int)..]);
    }

    /// <summary>Writes over what was written at <paramref name="at"/>, a <see cref="Length"/> of before.</summary>
    internal void Patch<T>(int at, T value)
        where T : unmanaged => MemoryMarshal.Write(_bytes.AsSpan(_from + at), in value);

    /// <summary>Gives the block aside back to the pool.</summary>
    internal void Release()
    {
        Blocks.ReturnBytes(_aside);
        _aside = null;
        _bytes = [];
        _from = 0;
        _past = 0;
    }

    /// <summary>The chunk moves aside, or to a larger block there, with room for <paramref name="bytes"/> more.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private Span<byte> Beside(int bytes)
    {
        int length = Length;
        int needed = checked(length + bytes);
        if (_aside is null || _aside.Length < needed)
        {
            byte[] larger = Blocks.Rent<byte>(Scratch.Capacity(needed, _aside?.Length ?? 0)).Bytes!;
            Chunk.CopyTo(larger);
            Blocks.ReturnBytes(_aside);
            _aside = larger;
        }
        else if (!ReferenceEquals(_bytes, _aside))
        {
            Chunk.CopyTo(_aside);
        }

        _bytes = _aside;
        _from = 0;
        _past = needed;
        return _bytes.AsSpan(length, bytes);
    }
}

/// <summary>What a <see cref="SpillBuffer"/> wrote, read back in the same order.</summary>
internal ref struct SpillReader(ReadOnlySpan<byte> bytes) : IWordSource
{
    private readonly ReadOnlySpan<byte> _bytes = bytes;
    private int _at;

    /// <summary>The next word.</summary>
    public long NextWord() => Read<long>();

    /// <summary>The next value.</summary>
    internal T Read<T>()
        where T : unmanaged
    {
        T value = MemoryMarshal.Read<T>(_bytes[_at..]);
        _at += Unsafe.SizeOf<T>();
        return value;
    }

    /// <summary>The next <paramref name="length"/> bytes.</summary>
    internal ReadOnlySpan<byte> Bytes(int length)
    {
        ReadOnlySpan<byte> bytes = _bytes.Slice(_at, length);
        _at += length;
        return bytes;
    }

    /// <summary>The next bytes written with their length (<see cref="SpillBuffer.WriteBytes"/>).</summary>
    internal ReadOnlySpan<byte> Bytes() => Bytes(Read<int>());

    /// <summary>Fills <paramref name="into"/> with the next values.</summary>
    internal void Read<T>(Span<T> into)
        where T : unmanaged => Bytes(into.Length * Unsafe.SizeOf<T>()).CopyTo(MemoryMarshal.AsBytes(into));
}
