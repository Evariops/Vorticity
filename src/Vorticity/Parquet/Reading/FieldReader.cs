using Vorticity.Arrays;
using Vorticity.Parquet.Codecs;

namespace Vorticity.Parquet.Reading;

/// <summary>
/// A field a scan reads: the reader of its column when it is flat, else the assembler of the columns under it, whose readers
/// step, hold and give back their pages together.
/// </summary>
internal sealed class FieldReader
{
    private readonly NestedFieldReader? _nested;

    /// <summary>A flat field, read by <paramref name="column"/>.</summary>
    internal FieldReader(ColumnChunkReader column) => Columns = [column];

    /// <summary>A field of lists, maps, structs or variants, assembled by <paramref name="nested"/>.</summary>
    internal FieldReader(NestedFieldReader nested)
    {
        _nested = nested;
        Columns = nested.Readers;
    }

    /// <summary>The readers of the field's columns, in the columns' order.</summary>
    internal ColumnChunkReader[] Columns { get; }

    /// <summary>Whether the field is assembled from the levels of the columns under it.</summary>
    internal bool IsNested => _nested is not null;

    /// <summary>The field's next <paramref name="rows"/> rows, as a node of <paramref name="context"/>'s arena.</summary>
    internal int Read(ScanContext context, int rows) =>
        _nested is { } nested ? nested.Read(context, rows) : Columns[0].Read(context, rows);

    /// <summary>Steps over the field's next <paramref name="rows"/> rows: a page they cover whole by its header alone.</summary>
    internal void Skip(ScanContext context, int rows)
    {
        if (_nested is { } nested)
        {
            nested.Skip(context, rows);
        }
        else
        {
            Columns[0].Skip(context, rows);
        }
    }

    /// <summary>
    /// A page decompressing ahead, not yet decompressed, that a column of the field takes first in a read of
    /// <paramref name="rows"/> rows (<see cref="ColumnChunkReader.Unready"/>); null for none.
    /// </summary>
    internal LaneWork? Unready(int rows)
    {
        foreach (ColumnChunkReader column in Columns)
        {
            if (column.Unready(rows) is { } page)
            {
                return page;
            }
        }

        return null;
    }

    /// <summary>Whether the field's columns decompress their next pages on the scan's lanes while the pages before are read.</summary>
    internal void ReadAhead(bool ahead)
    {
        foreach (ColumnChunkReader column in Columns)
        {
            column.ReadsAhead = ahead;
        }
    }

    /// <summary>Starts holding the pages each batch retires until the scan releases it, its batches being decoded ahead of the scan's read.</summary>
    internal void StartHolding()
    {
        foreach (ColumnChunkReader column in Columns)
        {
            column.StartHolding();
        }
    }

    /// <summary>
    /// Readies the field's columns for a decode of batch <paramref name="batch"/> (<see cref="ColumnChunkReader.BeginBatch"/>), the
    /// scan having released those up to <paramref name="released"/>.
    /// </summary>
    internal void BeginBatch(long batch, long released)
    {
        foreach (ColumnChunkReader column in Columns)
        {
            column.BeginBatch(batch, released);
        }
    }

    /// <summary>Gives back every page held, the scan having released every batch.</summary>
    internal void StopHolding()
    {
        foreach (ColumnChunkReader column in Columns)
        {
            column.StopHolding();
        }
    }
}
