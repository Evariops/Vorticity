using System;
using System.Collections.Immutable;

namespace Vorticity;

/// <summary>What a group by will do, worked out before a row is read (docs/design/16-queries.md §10).</summary>
/// <param name="Keys">The key's components, in order.</param>
/// <param name="Streaming">The component the groups stream on, closed as its value changes; null when they wait for the end of the pass.</param>
/// <param name="NotStreaming">Why no component streams, when none does.</param>
/// <param name="Aggregates">The aggregates the pass computes, once the selection's duplicates are merged.</param>
/// <param name="RowFilter">The conditions on the key that filter the rows before they are grouped; null when there is none.</param>
/// <param name="Order">How the groups are ordered before they are delivered.</param>
/// <param name="Kept">The groups a top keeps, when <paramref name="Order"/> is <see cref="GroupOrdering.Top"/>.</param>
/// <param name="ChosenRows">The columns of chosen rows, a group's first or last row, the result reads.</param>
/// <param name="Degree">The lanes the pass may run on at most: ranges of rows aggregated side by side.</param>
/// <param name="MostGroups">The most groups the statistics allow, when they bound every component of the key.</param>
public sealed record GroupPlan(
    ImmutableArray<GroupKeyPlan> Keys,
    int? Streaming,
    string? NotStreaming,
    int Aggregates,
    string? RowFilter,
    GroupOrdering Order,
    long? Kept,
    int ChosenRows,
    int Degree,
    long? MostGroups);

/// <summary>A component of a group by's key, as the statistics describe it.</summary>
/// <param name="Column">The column it reads.</param>
/// <param name="Sorted">Whether the statistics say the column is sorted, so that its rows come in runs of one value.</param>
/// <param name="ValueRange">The values between its smallest and its largest, when the statistics hold them for an integer column: what a table of its groups indexes directly.</param>
public sealed record GroupKeyPlan(string Column, bool Sorted, long? ValueRange);

/// <summary>How the groups of a group by are ordered before they are delivered.</summary>
public enum GroupOrdering
{
    /// <summary>No order is asked for: the engine's own, which no code should rely on.</summary>
    None,

    /// <summary>The groups come in the order of the key they stream on, as they close.</summary>
    Streamed,

    /// <summary>A heap keeps the groups a window takes, the best of them only.</summary>
    Top,

    /// <summary>Every group is sorted once the pass is done.</summary>
    Sort,
}

/// <summary>What a group by did, counted as it ran (docs/design/16-queries.md §10).</summary>
/// <param name="Groups">The groups the pass found, before any filter, order or window on them.</param>
/// <param name="PeakGroups">The most groups held at once: every group of a pass that waits for its end, the open ones and a batch's closed ones of one that streams, a packet's of one merged packet by packet.</param>
/// <param name="PeakBytes">The most bytes the query held of its memory budget at once.</param>
/// <param name="Lanes">The lanes the pass ran on.</param>
/// <param name="MergeParts">The packets the lanes' groups were merged in, side by side, each a share of the keys; none when they merged into one table.</param>
/// <param name="SpilledBytes">The bytes of pages written to local scratch, those the memory budget had no room for.</param>
/// <param name="KeyBlocksByRange">Key blocks grouped by their runs: constant or run-end, one lookup a run.</param>
/// <param name="KeyBlocksByCode">Key blocks grouped by the codes of their dictionary, one lookup a distinct value.</param>
/// <param name="KeyBlocksHashed">Key blocks grouped row by row, each value hashed.</param>
/// <param name="TimeToFirstBatch">From the first move of the result to its first batch.</param>
public sealed record GroupMetrics(
    long Groups,
    long PeakGroups,
    long PeakBytes,
    int Lanes,
    int MergeParts,
    long SpilledBytes,
    long KeyBlocksByRange,
    long KeyBlocksByCode,
    long KeyBlocksHashed,
    TimeSpan TimeToFirstBatch);
