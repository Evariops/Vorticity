using System;
using System.Collections.Generic;
using System.IO.Hashing;
using System.Threading;
using Vorticity.Buffers;
using Vorticity.Parquet.Schema;

namespace Vorticity.Parquet.Metadata;

/// <summary>
/// The footers of the Parquet files opened again and again, parsed, with their schema compiled: a program that opens a file for
/// each question parsed them each time, 2.2 ms before the first row of a file of 245 row groups and 28 columns, whose question
/// then took 0.2.
/// </summary>
/// <remarks>
/// A footer is known by its bytes, which every open reads and which are compared whole, never by its file's name: a file written
/// anew is read as what it became, and what a footer says depends on nothing else. It is kept from the second time it is met, in
/// a copy of its bytes, so that a file opened once costs a hash. One that decrypts, or is signed, holds its file's keys and is
/// never kept. Those no open took since the registry last asked go, and all of them when the work needs the room.
/// </remarks>
internal sealed class KeptFooters : IHeldMemory
{
    // The bytes kept at most, a footer taking a quarter of them at most.
    private readonly long _mostBytes;

    /// <summary>The hashes of the footers met of late, a place each by its low bits.</summary>
    private const int MetPlaces = 1 << 10;

    /// <summary>The process's.</summary>
    internal static readonly KeptFooters Process = new KeptFooters();

    private readonly Lock _gate = new Lock();
    private readonly Dictionary<ulong, Entry> _kept = [];
    private readonly ulong[] _met = new ulong[MetPlaces];
    private long _clock;
    private long _bytes;

    /// <summary>None yet, of <paramref name="mostBytes"/> at most.</summary>
    internal KeptFooters(long mostBytes = 64L << 20)
    {
        _mostBytes = mostBytes;
        HeldMemory.Register(this);
    }

    /// <inheritdoc/>
    public string Holder => "parquet footers";

    /// <inheritdoc/>
    public long HeldBytes
    {
        get
        {
            lock (_gate)
            {
                return _bytes;
            }
        }
    }

    /// <summary>The footers kept now.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
            {
                return _kept.Count;
            }
        }
    }

    /// <summary>
    /// The footer whose bytes are <paramref name="bytes"/> and its schema, when they are kept; <paramref name="again"/> says
    /// otherwise whether they were met before, and are to be kept (<see cref="Keep"/>) under <paramref name="hash"/>.
    /// </summary>
    internal (ParquetFooter Footer, ParquetSchema Schema)? Find(ReadOnlySpan<byte> bytes, out ulong hash, out bool again)
    {
        hash = XxHash3.HashToUInt64(bytes);
        Entry? found;
        lock (_gate)
        {
            if (_kept.TryGetValue(hash, out found))
            {
                found.Taken = ++_clock;
                found.IsUnused = false;
            }

            ref ulong met = ref _met[(int)(hash % MetPlaces)];
            again = met == hash && bytes.Length <= _mostBytes / 4;
            met = hash;
        }

        return found is not null && found.Footer.Bytes.SequenceEqual(bytes) ? (found.Footer, found.Schema) : null;
    }

    /// <summary>Keeps <paramref name="footer"/>, over a copy of its bytes that nothing gives back, and its schema, for the next opens.</summary>
    internal void Keep(ulong hash, ParquetFooter footer, ParquetSchema schema)
    {
        Entry entry = new Entry(footer, schema, footer.HeldBytes);
        if (entry.Bytes > _mostBytes / 4)
        {
            return;
        }

        lock (_gate)
        {
            Remove(hash);
            while (_kept.Count > 0 && _bytes + entry.Bytes > _mostBytes)
            {
                RemoveOldest();
            }

            entry.Taken = ++_clock;
            _kept.Add(hash, entry);
            _bytes += entry.Bytes;
        }
    }

    /// <summary>Lets go of them all when the work needs the room: they rebuild without a request, an open reading their bytes anyway.</summary>
    public long GiveBack(KeptKind kind, long bytes)
    {
        if (kind == KeptKind.Blocks)
        {
            Clear();
        }

        // Objects of the heap, which the next collection takes: told as nothing, as KeptObjects tells its own.
        return 0;
    }

    /// <summary>Lets go of those no open took since the registry last asked.</summary>
    public long LetGoUnused(bool collection)
    {
        lock (_gate)
        {
            // Removing from a dictionary leaves its walk going.
            foreach ((ulong hash, Entry entry) in _kept)
            {
                if (entry.IsUnused)
                {
                    Remove(hash);
                }

                entry.IsUnused = true;
            }
        }

        return 0;
    }

    /// <summary>Forgets the footers kept, and those met: the next open is a first one.</summary>
    internal void Forget()
    {
        Clear();
        lock (_gate)
        {
            Array.Clear(_met);
        }
    }

    private void Clear()
    {
        lock (_gate)
        {
            _kept.Clear();
            _bytes = 0;
        }
    }

    private void RemoveOldest()
    {
        ulong oldest = 0;
        long taken = long.MaxValue;
        foreach ((ulong hash, Entry entry) in _kept)
        {
            if (entry.Taken < taken)
            {
                (oldest, taken) = (hash, entry.Taken);
            }
        }

        Remove(oldest);
    }

    private void Remove(ulong hash)
    {
        if (_kept.Remove(hash, out Entry? gone))
        {
            _bytes -= gone.Bytes;
        }
    }

    private sealed class Entry(ParquetFooter footer, ParquetSchema schema, long bytes)
    {
        internal ParquetFooter Footer { get; } = footer;

        internal ParquetSchema Schema { get; } = schema;

        internal long Bytes { get; } = bytes;

        /// <summary>The open that took it last, by its order.</summary>
        internal long Taken { get; set; }

        /// <summary>Whether no open took it since the registry last asked.</summary>
        internal bool IsUnused { get; set; }
    }
}
