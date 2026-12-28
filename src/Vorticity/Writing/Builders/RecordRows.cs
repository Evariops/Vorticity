using System;
using System.Runtime.CompilerServices;

namespace Vorticity.Writing;

/// <summary>Records turned into a builder's columns.</summary>
internal static class RecordRows
{
    /// <summary>
    /// The bytes of the records appended at once: a record's method reads them once a column, from a core's own cache
    /// when they fit in it.
    /// </summary>
    private const int SliceBytes = 256 << 10;

    /// <summary>The fewest records of a slice, whatever a record weighs.</summary>
    private const int LeastSlice = 256;

    /// <summary>The most records of a slice: a record that is an object weighs a reference here, and its members elsewhere.</summary>
    private const int MostSlice = 8_192;

    /// <summary>Appends <paramref name="rows"/> to <paramref name="builder"/>, whose rows are as they were when it throws.</summary>
    internal static void Append<TRecord>(ColumnsBuilder<TRecord> builder, ReadOnlySpan<TRecord> rows)
        where TRecord : IVortexRecord<TRecord>
    {
        int before = builder.Store.Rows;
        try
        {
            // A few rows leave the buffers to grow as they come, by doubling: asked of each column, their room costs a row
            // written alone a tenth of its write.
            TRecord.WriteRows(builder, rows.Length > LeastSlice ? AppendSlices(builder, rows) : rows);
        }
        catch
        {
            builder.Store.Truncate(before);
            throw;
        }
    }

    /// <summary>Makes room for <paramref name="rows"/> and appends all but their last slice, which it gives back.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ReadOnlySpan<TRecord> AppendSlices<TRecord>(ColumnsBuilder<TRecord> builder, ReadOnlySpan<TRecord> rows)
        where TRecord : IVortexRecord<TRecord>
    {
        builder.Store.EnsureRoom(rows.Length);
        int slice = Math.Clamp(SliceBytes / Unsafe.SizeOf<TRecord>(), LeastSlice, MostSlice) & ~63;
        while (rows.Length > slice)
        {
            TRecord.WriteRows(builder, rows[..slice]);
            rows = rows[slice..];
        }

        return rows;
    }
}
