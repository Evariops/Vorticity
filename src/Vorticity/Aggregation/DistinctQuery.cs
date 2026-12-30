using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Scanning;
using Vorticity.Types;

namespace Vorticity.Aggregating;

/// <summary>
/// The distinct values of a projection: the groups of its elements, with no aggregate over them, in the order they are first
/// met or, on a column the statistics say is sorted, in its order. A window ends the read as soon as it has the values it
/// takes.
/// </summary>
internal sealed class DistinctQuery : ResultQuery
{
    private readonly ProjectionQuery _projection;
    private readonly AggregationQuery _groups;

    /// <summary>The distinct values of <paramref name="projection"/>.</summary>
    internal DistinctQuery(ProjectionQuery projection)
        : this(projection, GroupsOf(projection))
    {
    }

    private DistinctQuery(ProjectionQuery projection, AggregationQuery groups)
    {
        _projection = projection;
        _groups = groups;
    }

    internal AggregationPlan Plan => _groups.Plan;

    internal override VortexSchema Schema => _groups.Schema;

    internal override VortexSession Session => _projection.Session;

    internal override ScanCounters Counters => _projection.Counters;

    internal override IAsyncEnumerator<RecordBatch> BatchesAsync(CancellationToken cancellationToken) => _groups.GroupsAsync(cancellationToken);

    /// <summary>The plan of the projection's scan, its question that of the distinct values.</summary>
    internal override async ValueTask<ScanPlan> ExplainAsync(bool analyze, CancellationToken cancellationToken)
    {
        ScanPlan plan = await _projection.ExplainAsync(analyze, cancellationToken).ConfigureAwait(false);
        ScanSpec spec = _projection.SourceSpec(keepEncodings: true, out _);
        return spec.Query is { } query ? plan with { Logical = query.Aggregating(Plan, null).Text } : plan;
    }

    internal override ResultQuery As(VortexSchema record, Type type)
    {
        if (record.Count != _groups.Nodes.Length)
        {
            throw new VortexSchemaException(
                $"{type.Name} has {record.Count} members and the projection {_groups.Nodes.Length} elements: a record takes the elements in order, one member each.");
        }

        return new DistinctQuery(_projection, _groups.Typed(record, type));
    }

    internal override ResultQuery Limit(long skip, long take) => new DistinctQuery(_projection, (AggregationQuery)_groups.Limit(skip, take));

    private static AggregationQuery GroupsOf(ProjectionQuery projection)
    {
        ColumnShape[] keys = new ColumnShape[projection.Elements.Length];
        IResultNode[] nodes = new IResultNode[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = new ColumnShape(projection.Elements[i].Source);
            nodes[i] = projection.Elements[i].Key(i);
        }

        return new AggregationQuery(new Host(projection), new AggregationPlan([], keys), nodes, keys);
    }

    /// <summary>The scan of the projection, asked for the rows alone: no state kept of them tells their values.</summary>
    private sealed class Host(ProjectionQuery projection) : AggregationHost
    {
        internal override ScanSource Source => projection.Host.Source;

        internal override ScanCounters Counters => projection.Host.Counters;

        internal override ScanSpec Spec()
        {
            ScanSpec spec = projection.SourceSpec(keepEncodings: true, out _);
            return spec with { Options = projection.Host.Spec().Options with { AlignWindow = false, UseSynopses = false } };
        }

        internal override void Begin() => projection.Host.Begin();

        internal override void End() => projection.Host.End();
    }
}
