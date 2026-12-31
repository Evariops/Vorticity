using System;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Paging;
using Vorticity.Scanning;

namespace Vorticity.Aggregating;

/// <summary>The scan an aggregation runs on, whatever its record type.</summary>
internal abstract class AggregationHost
{
    internal abstract ScanSource Source { get; }

    internal abstract ScanCounters Counters { get; }

    internal abstract ScanSpec Spec();

    /// <summary>Claims the scan for its one sink.</summary>
    internal abstract void Begin();

    internal abstract void End();

    /// <summary>The answer of an aggregation without a key, over the rows <paramref name="rows"/> keeps with the scan's filter.</summary>
    internal async ValueTask<AggregationAnswer> RunAsync(AggregationPlan plan, CancellationToken cancellationToken, VortexExpr? rows = null)
    {
        Begin();
        try
        {
            return await HeldLane.StepAsync(Source.Session.Lanes, () => AnswerAsync(plan, rows, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            End();
        }
    }

    private async ValueTask<AggregationAnswer> AnswerAsync(AggregationPlan plan, VortexExpr? rows, CancellationToken cancellationToken)
    {
        ScanSpec spec = await AlignedSpecAsync(plan, rows, cancellationToken).ConfigureAwait(false);
        Work work = QueryMemoryBudget.Start(Source.Session);
        AggregationPass? pass = null;
        AggregationAnswer? answer = null;
        try
        {
            if (AsGroups(plan, spec) is { } groups)
            {
                pass = await AggregationEngine.FoldAsync(Source, spec, Counters, groups, work, top: null, exports: false, cancellationToken).ConfigureAwait(false);
                AggregateSlot[] count = [new SettledSlot<long>(await pass.CountGroupsAsync(cancellationToken).ConfigureAwait(false))];
                plan.LastRun = groups.LastRun;
                return new AggregationAnswer(new AggregationOutcome(plan, count, null, Blocks.Allocate<int>(1)), table: null, work);
            }

            pass = await AggregationEngine.FoldAsync(Source, spec, Counters, plan, work, top: null, exports: false, cancellationToken).ConfigureAwait(false);
            AggregationPartition? table = null;
            if (pass.Answer is not { } outcome)
            {
                table = await pass.OneAsync(cancellationToken).ConfigureAwait(false);
                outcome = table.Outcome(work.OpenRoom());
            }

            answer = new AggregationAnswer(outcome, table, work);
            BlockSlice<int> one = new BlockSlice<int>(outcome.Order, 0, 1);
            if (plan.Ordered)
            {
                await GrowthReads.SettleAsync(outcome, Source, spec, Counters, one, cancellationToken).ConfigureAwait(false);
            }

            if (plan.Chosen.Length > 0)
            {
                // The columns of the chosen rows, read once every row is known.
                _ = await outcome.Room!.DoAsync(
                    async token =>
                    {
                        outcome.LetChosen();
                        await ChosenFetch.FetchAsync(outcome, Source, spec, Counters, one, token).ConfigureAwait(false);
                        return true;
                    },
                    cancellationToken).ConfigureAwait(false);
            }

            AggregationAnswer given = answer;
            answer = null;
            return given;
        }
        catch
        {
            answer?.Dispose();
            work.Dispose();
            throw;
        }
        finally
        {
            pass?.Dispose();
        }
    }

    /// <summary>
    /// The groups that <paramref name="plan"/>'s one answer is the number of: a count of the distinct texts of a column is that of
    /// the groups by it, which go to their packets as they come and are each met in one. Null for any other question, and where
    /// the statistics, or states the source keeps, tell the count.
    /// </summary>
    /// <remarks>
    /// A set of the values on each lane, merged after, looked every text up twice, in tables that no cache holds. Integers stay
    /// so: close together, they are a bit each.
    /// </remarks>
    private AggregationPlan? AsGroups(AggregationPlan plan, ScanSpec spec) =>
        plan is { Grouped: false, Aggregates: [{ Kind: AggregateKind.CountDistinct, Filter: null, Input: { Kind: StorageKind.Bytes } input } counts] }
            && (Source.States is null || !spec.Options.UseSynopses)
            && (StatisticsView.For(Source, spec) is not { } known || counts.Settle(known) is null)
            ? new AggregationPlan([], [input])
            : null;

    /// <summary>
    /// Runs a query that does not stream: its pass, then the rows of its groups as <paramref name="builder"/> builds them, a
    /// batch at a time, all in the memory of <paramref name="work"/>.
    /// </summary>
    /// <remarks>
    /// The operators on the groups apply to one table that holds them all, when it is small enough to be ordered beside; or
    /// to each packet of them, those that fall on every group then applied to the rows (<see cref="PartRows"/>).
    /// </remarks>
    internal async ValueTask<ResultParts> RunAsync(AggregationQuery query, PartBuilder builder, Work work, CancellationToken cancellationToken)
    {
        Begin();
        try
        {
            query.Plan.HoldsNoGroup();
            ScanSpec spec = await AlignedSpecAsync(query.Plan, query.RowFilter, cancellationToken, query.Operators).ConfigureAwait(false);

            // The first groups of an order on the key, or of any order where the key is sorted: each lane keeps the best
            // it has met alone; with no order, one lane keeps the first it met.
            KeyTop? top = KeyTop.Of(query) ?? KeyTop.ClosedOf(query, Source) ?? KeyTop.FirstOf(query);
            AggregationPass pass;
            try
            {
                pass = await AggregationEngine.FoldAsync(Source, spec, Counters, query.Plan, work, top, query.Exports, cancellationToken).ConfigureAwait(false);
            }
            catch (VortexMemoryException) when (top is not null)
            {
                // The memory does not hold the first groups of the order, which stay in it: every group is kept instead, and
                // may leave it.
                top = null;
                pass = await AggregationEngine.FoldAsync(Source, spec, Counters, query.Plan, work, top, query.Exports, cancellationToken).ConfigureAwait(false);
            }

            using (pass)
            {
                query.Plan.Held(top?.Peak ?? 0);
                return await pass.PartsAsync(query, builder, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            End();
        }
    }

    /// <summary>
    /// The plan of the pass the aggregation would run, before the statistics settle any of it, with the window it applies and
    /// the question it answers, <paramref name="operators"/> on its groups.
    /// </summary>
    internal async ValueTask<ScanPlan> ExplainAsync(AggregationPlan plan, bool analyze, CancellationToken cancellationToken, VortexExpr? rows = null, GroupOperator[]? operators = null)
    {
        AggregateSlot?[] settled = new AggregateSlot?[plan.Aggregates.Length];
        (ColumnShape[] columns, _) = AggregationEngine.Columns(plan, settled);
        (ScanSpec spec, VortexExpr? window) = await AlignAsync(plan, rows, operators, cancellationToken).ConfigureAwait(false);
        ScanSpec pass = AggregationEngine.PassSpec(spec, columns, plan, Source.Schema);

        // The states the pass would ask for, and the blocks a dataset would settle, as the run asks them, so that a source that
        // keeps them says per object what it reads.
        AggregationPlan? settles = Source.Rows.SettlesBlocks && ZoneSettling.Applies(pass, plan) ? plan : null;
        if (pass.Options.UseSynopses && Source.States is not null && StateRequest.Of(plan, settled, top: null) is { } states)
        {
            pass = pass with { Answering = new StatesAsked(states, Settles: settles) };
        }
        else if (settles is not null)
        {
            pass = pass with { Answering = new StatesAsked(Settles: settles) };
        }

        ScanPlan explained = await Source.PlanAsync(pass, analyze, cancellationToken).ConfigureAwait(false);
        return window is null ? explained : explained with { Window = window };
    }

    /// <summary>The scan's spec, its filter joined with <paramref name="rows"/>: the conjuncts on a group's key, which filter rows.</summary>
    internal ScanSpec Spec(VortexExpr? rows)
    {
        ScanSpec spec = Spec();

        // A conjunct on a key through a table, as one on its column (spec G, 5).
        rows = TableFunctions.Preimages(rows);
        return rows is null ? spec : spec with { Filter = spec.Filter is { } filter ? Expr.Logical(true, filter, rows) : rows };
    }

    /// <summary>
    /// <see cref="Spec(VortexExpr?)"/> for an aggregation of <paramref name="plan"/>, <paramref name="operators"/> on its
    /// groups, its filter the one the source applies under <see cref="ScanOptions.AlignWindow"/>
    /// (<see cref="IStatesCapability.AlignAsync"/>), whose range the metrics then give: every read of the aggregation, the
    /// statistics', the states' and the rows', answers that one.
    /// </summary>
    internal async ValueTask<ScanSpec> AlignedSpecAsync(AggregationPlan plan, VortexExpr? rows, CancellationToken cancellationToken, GroupOperator[]? operators = null)
    {
        (ScanSpec spec, VortexExpr? window) = await AlignAsync(plan, rows, operators, cancellationToken).ConfigureAwait(false);
        Counters.Window = window;
        return spec;
    }

    /// <summary>
    /// The spec <see cref="AlignedSpecAsync"/> gives, the question an aggregate of the scan's, and the range its filter
    /// applies when the source grew it; null when it grew none.
    /// </summary>
    private async ValueTask<(ScanSpec Spec, VortexExpr? Window)> AlignAsync(AggregationPlan plan, VortexExpr? rows, GroupOperator[]? operators, CancellationToken cancellationToken)
    {
        ScanSpec spec = Spec(rows);
        spec = spec with { Query = spec.Query?.Aggregating(plan, operators) };
        if (!spec.Options.AlignWindow || !spec.Options.UseSynopses || Source.States is not { } kept || spec.MatchesNothing || spec.Filter is null
            || StateRequest.Of(plan, new AggregateSlot?[plan.Aggregates.Length], top: null) is not { } states
            || await kept.AlignAsync(spec, states, cancellationToken).ConfigureAwait(false) is not { } aligned)
        {
            return (spec, null);
        }

        return (spec with { Filter = aligned.Filter }, aligned.Window);
    }
}
