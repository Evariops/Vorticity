using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Types.Variants;

namespace Vorticity.Dataset;

/// <summary>
/// The sheets of a walk's next objects, read ahead side by side with no open of the objects and judged in the walk's order: an
/// object the scan reads the sheets of has those of the columns its filter asks read, or, when it keeps where each value of
/// every one of them lies, those indexes, or the index of its partition for the values asked (<see cref="PartitionLocates"/>),
/// and those of the shredded keys it asks. The granules a selected row may lie in, a bit a granule, are told when some are
/// left out.
/// </summary>
/// <remarks>
/// A read begins as soon as one is taken. By sixteen objects at a time, each sixteen waited for the slowest read of the sixteen
/// before. A walk whose caller may stop early (not <c>whole</c>) starts with <see cref="SmallReads.First"/> and reads one more
/// ahead for each object it takes, so that a scan that ends at its first rows asks few sheets for nothing.
/// </remarks>
internal sealed class SheetWindow : IAsyncDisposable
{
    private readonly VortexDataset _dataset;
    private readonly DatasetSchema _schema;
    private readonly VortexExpr _filter;
    private readonly List<int> _columns;
    private readonly DatasetScanCounters? _metrics;
    private readonly Action<PositionedObject, ulong[]>? _narrowed;
    private readonly PartitionLocates? _partitions;
    private readonly List<(int Field, string Key, PathClass Class)>? _paths;
    private readonly Ahead<PositionedObject, Found> _ahead;

    internal SheetWindow(
        VortexDataset dataset, DatasetSchema schema, VortexExpr filter, List<int> columns, DatasetScanCounters? metrics,
        Action<PositionedObject, ulong[]>? narrowed, PartitionLocates? partitions, List<(int Field, string Key, PathClass Class)>? paths,
        bool whole, CancellationToken cancellationToken)
    {
        _dataset = dataset;
        _schema = schema;
        _filter = filter;
        _columns = columns;
        _metrics = metrics;
        _narrowed = narrowed;
        _partitions = partitions;
        _paths = paths;
        int most = SmallReads.Of(dataset);
        _ahead = new Ahead<PositionedObject, Found>(whole ? most : SmallReads.First, most, "dataset.read_ahead", cancellationToken);
    }

    /// <summary>The objects begun and not taken yet.</summary>
    internal int Count => _ahead.Count;

    /// <summary>Whether another object may be begun before the oldest is taken.</summary>
    internal bool HasRoom => _ahead.HasRoom;

    /// <summary>Begins the reads of <paramref name="held"/>, none when the scan does not consult it (<paramref name="consulted"/>), behind those begun before.</summary>
    internal void Begin(in PositionedObject held, bool consulted) => _ahead.Begin(held, consulted ? ReadAsync(held, _ahead.Token) : default);

    /// <summary>The oldest object begun, and whether a row the filter selects may lie in it.</summary>
    internal async ValueTask<(PositionedObject Held, bool MayMatch)> NextAsync()
    {
        (PositionedObject held, Found found) = await _ahead.NextAsync().ConfigureAwait(false);
        return (held, Judge(held, found));
    }

    /// <summary>Calls off the reads nobody took, and awaits them.</summary>
    public ValueTask DisposeAsync() => _ahead.DisposeAsync();

    /// <summary>What the reads of an object found: the sheets of the columns asked, or where their values lie, and where those of the keys do.</summary>
    private readonly record struct Found(ColumnSheet?[]? Sheets, IValueGranules?[]? Locates, ColumnLocate?[]? Paths);

    private async ValueTask<Found> ReadAsync(PositionedObject held, CancellationToken cancellationToken)
    {
        // The keys' indexes are read beside the columns', and awaited whatever those found.
        Task<ColumnLocate?[]>? keys = _paths is { Count: > 0 } && SheetPruning.LocatesPaths(held.Entry, _paths)
            ? _dataset.ReadPathLocatesAsync(held.Entry, _paths, cancellationToken).AsTask()
            : null;
        ColumnSheet?[]? sheets = null;
        IValueGranules?[]? locates = null;
        try
        {
            if (SheetPruning.Locates(held.Entry, _columns))
            {
                locates = await LocatesAsync(held, cancellationToken).ConfigureAwait(false);
            }
            else if (_columns.Count > 0)
            {
                sheets = await _dataset.ReadSheetsAsync(held.Entry, _columns, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            if (keys is not null)
            {
                // The failure thrown is the columns'; the keys' read adds nothing to it.
                await ((Task)keys).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                VortexTelemetry.Ended(keys, "dataset.read_ahead");
            }

            throw;
        }

        return new Found(sheets, locates, keys is null ? null : await keys.ConfigureAwait(false));
    }

    /// <summary>
    /// Where the values of the columns lie in the object <paramref name="held"/>: by the index of its partition for the values
    /// asked when it covers the object for each, else by the object's own indexes.
    /// </summary>
    private async ValueTask<IValueGranules?[]> LocatesAsync(PositionedObject held, CancellationToken cancellationToken) =>
        _partitions is not null && await _partitions.LocatesAsync(held, cancellationToken).ConfigureAwait(false) is { } found
            ? found
            : await _dataset.ReadLocatesAsync(held.Entry, _columns, cancellationToken).ConfigureAwait(false);

    /// <summary>Whether a row the filter selects may lie in <paramref name="held"/> by what its reads found.</summary>
    private bool Judge(in PositionedObject held, Found found)
    {
        if (found.Sheets is { } sheets
            && !SheetPruning.MayMatch(_filter, _schema.DType, field => _columns.IndexOf(field) is int at and >= 0 ? sheets[at] : null))
        {
            return Refuted();
        }

        if (found.Locates is null && found.Paths is null)
        {
            return true;
        }

        IValueGranules?[] locates = found.Locates ?? [];
        ColumnLocate?[] paths = found.Paths ?? [];
        int granules = GranulesOf(locates, paths);
        ulong[]? may = granules == 0 ? null : GranuleAlgebra.May(
            _filter, _schema.DType, field => _columns.IndexOf(field) is int at and >= 0 && at < locates.Length ? locates[at] : null, granules,
            path => _paths!.IndexOf(path) is int at and >= 0 && at < paths.Length ? paths[at] : null);
        if (may is not null && GranuleAlgebra.None(may))
        {
            return Refuted();
        }

        if (may is not null && GranuleAlgebra.Count(may) < granules)
        {
            _narrowed?.Invoke(held, may);
        }

        return true;
    }

    private bool Refuted()
    {
        if (_metrics is { } metrics)
        {
            lock (metrics)
            {
                metrics.ObjectsRefutedBySheets++;
            }
        }

        return false;
    }

    /// <summary>The granules of the object the first index of <paramref name="locates"/> or <paramref name="paths"/> describes; 0 for none.</summary>
    private static int GranulesOf(IValueGranules?[] locates, ColumnLocate?[] paths)
    {
        foreach (IValueGranules? locate in locates)
        {
            if (locate is not null)
            {
                return locate.Granules;
            }
        }

        foreach (ColumnLocate? path in paths)
        {
            if (path is not null)
            {
                return path.Granules;
            }
        }

        return 0;
    }
}
