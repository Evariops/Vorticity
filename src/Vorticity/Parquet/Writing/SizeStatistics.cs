using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vorticity.Parquet.Thrift;

namespace Vorticity.Parquet.Writing;

/// <summary>
/// Gathers a column chunk's size statistics, as the standard's <c>SizeStatistics</c> holds them, page
/// by page: the bytes of a byte array column's values, their lengths left out, and the histograms of
/// the levels that say more than the null count, the repetition levels of a maximum above 0 and the
/// definition levels of one above 1, which the standard lets a writer leave out otherwise.
/// </summary>
[SkipLocalsInit]
internal sealed class SizeCollector
{
    private readonly List<long>? _bytes;
    private readonly List<long>? _repetition;
    private readonly List<long>? _definition;
    private readonly int _repetitionLevels;
    private readonly int _definitionLevels;

    internal SizeCollector(WriteColumn column)
    {
        if (column.Physical == Metadata.PhysicalType.ByteArray)
        {
            _bytes = [];
        }

        if (column.MaxRepetitionLevel > 0)
        {
            _repetition = [];
            _repetitionLevels = column.MaxRepetitionLevel + 1;
        }

        if (column.MaxDefinitionLevel > 1)
        {
            _definition = [];
            _definitionLevels = column.MaxDefinitionLevel + 1;
        }
    }

    /// <summary>
    /// Adds a page: the <paramref name="plain"/> bytes its <paramref name="values"/> values take in
    /// their PLAIN form, a byte array's behind its length, and its levels, a byte an entry.
    /// </summary>
    internal void AddPage(long plain, int values, ReadOnlySpan<byte> repetition, ReadOnlySpan<byte> definition)
    {
        _bytes?.Add(plain - ((long)sizeof(int) * values));
        if (_repetition is not null)
        {
            Histogram(repetition, _repetitionLevels, _repetition);
        }

        if (_definition is not null)
        {
            Histogram(definition, _definitionLevels, _definition);
        }
    }

    /// <summary>The chunk's statistics, or null for a column that has none; the gathering starts over.</summary>
    internal ChunkSizes? Close()
    {
        if (_bytes is null && _repetition is null && _definition is null)
        {
            return null;
        }

        ChunkSizes sizes = new ChunkSizes(_bytes?.ToArray(), _repetition?.ToArray(), _repetitionLevels, _definition?.ToArray(), _definitionLevels);
        _bytes?.Clear();
        _repetition?.Clear();
        _definition?.Clear();
        return sizes;
    }

    /// <summary>
    /// A count per level of <paramref name="levels"/>, appended to <paramref name="into"/>. A level's count incremented
    /// right after the last waits on it, through memory, as a page's levels repeat: a few levels are each counted by a
    /// vector compare over the page, and more by four counts that alternate.
    /// </summary>
    internal static void Histogram(ReadOnlySpan<byte> levels, int count, List<long> into)
    {
        if (count <= 8 && Vector128.IsHardwareAccelerated && levels.Length >= Vector128<byte>.Count)
        {
            for (int level = 0; level < count; level++)
            {
                into.Add(CountOf(levels, (byte)level));
            }

            return;
        }

        Span<long> counts = stackalloc long[4 * count];
        counts.Clear();
        int i = 0;
        for (; i <= levels.Length - 4; i += 4)
        {
            counts[levels[i]]++;
            counts[count + levels[i + 1]]++;
            counts[(2 * count) + levels[i + 2]]++;
            counts[(3 * count) + levels[i + 3]]++;
        }

        for (; i < levels.Length; i++)
        {
            counts[levels[i]]++;
        }

        for (int level = 0; level < count; level++)
        {
            into.Add(counts[level] + counts[count + level] + counts[(2 * count) + level] + counts[(3 * count) + level]);
        }
    }

    /// <summary>How many of <paramref name="levels"/> are <paramref name="level"/>: a vector's lanes compared at a time.</summary>
    private static long CountOf(ReadOnlySpan<byte> levels, byte level)
    {
        ref byte at = ref MemoryMarshal.GetReference(levels);
        long found = 0;
        int i = 0;
        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<byte> wanted = Vector256.Create(level);
            for (; i <= levels.Length - Vector256<byte>.Count; i += Vector256<byte>.Count)
            {
                found += BitOperations.PopCount(Vector256.Equals(Vector256.LoadUnsafe(ref at, (nuint)i), wanted).ExtractMostSignificantBits());
            }
        }

        Vector128<byte> narrow = Vector128.Create(level);
        for (; i <= levels.Length - Vector128<byte>.Count; i += Vector128<byte>.Count)
        {
            found += BitOperations.PopCount(Vector128.Equals(Vector128.LoadUnsafe(ref at, (nuint)i), narrow).ExtractMostSignificantBits());
        }

        for (; i < levels.Length; i++)
        {
            found += Unsafe.Add(ref at, i) == level ? 1 : 0;
        }

        return found;
    }
}

/// <summary>A closed chunk's size statistics, its pages' one after another.</summary>
/// <param name="Bytes">Per page, its byte arrays' bytes; null but for a byte array column.</param>
/// <param name="Repetition">Per page, a count per repetition level; null where the histogram says nothing.</param>
/// <param name="RepetitionLevels">The repetition levels a page counts.</param>
/// <param name="Definition">Per page, a count per definition level; null where the histogram says nothing.</param>
/// <param name="DefinitionLevels">The definition levels a page counts.</param>
[SkipLocalsInit]
internal sealed record ChunkSizes(long[]? Bytes, long[]? Repetition, int RepetitionLevels, long[]? Definition, int DefinitionLevels)
{
    /// <summary>The chunk's <c>SizeStatistics</c>, field 16 of its metadata.</summary>
    internal void WriteChunk(ref ThriftCompactWriter writer)
    {
        short saved = writer.BeginStructField(16);
        if (Bytes is not null)
        {
            long total = 0;
            foreach (long bytes in Bytes)
            {
                total += bytes;
            }

            writer.WriteI64Field(1, total);
        }

        WriteTotals(ref writer, 2, Repetition, RepetitionLevels);
        WriteTotals(ref writer, 3, Definition, DefinitionLevels);
        writer.EndStruct(saved);
    }

    /// <summary>The pages' histograms, fields 6 and 7 of the column index, where the column has them.</summary>
    internal void WriteColumnIndex(ref ThriftCompactWriter writer)
    {
        WriteAll(ref writer, 6, Repetition);
        WriteAll(ref writer, 7, Definition);
    }

    /// <summary>The pages' byte array bytes, field 2 of the offset index, where the column has them.</summary>
    internal void WriteOffsetIndex(ref ThriftCompactWriter writer) => WriteAll(ref writer, 2, Bytes);

    private static void WriteTotals(ref ThriftCompactWriter writer, short id, long[]? pages, int levels)
    {
        if (pages is null)
        {
            return;
        }

        Span<long> totals = stackalloc long[levels];
        totals.Clear();
        for (int i = 0; i < pages.Length; i++)
        {
            totals[i % levels] += pages[i];
        }

        writer.WriteListField(id, ThriftType.I64, levels);
        foreach (long total in totals)
        {
            writer.WriteI64Element(total);
        }
    }

    private static void WriteAll(ref ThriftCompactWriter writer, short id, long[]? values)
    {
        if (values is null)
        {
            return;
        }

        writer.WriteListField(id, ThriftType.I64, values.Length);
        foreach (long value in values)
        {
            writer.WriteI64Element(value);
        }
    }
}
