using System;
using System.Collections.Generic;
using Vorticity.Aggregating;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Layouts;
using Vorticity.Arrays;
using Vorticity.Types;

namespace Vorticity.Scanning;

/// <summary>
/// A filter judged in two steps over a split: its conditions on light columns first, then those that read a heavy text, whose
/// column is decoded only where a row is left. Decompressing the text takes most of the time of such a filter: 327 ms of a count
/// whose condition on a number, alone, takes 29.
/// </summary>
/// <remarks>
/// What is read does not change, the segments of both steps being asked for together: over a store, the second step's would
/// cost a round trip more.
/// </remarks>
internal sealed class FilterSteps
{
    /// <summary>A text is heavy from this share of the bytes of the filter's columns, one in this many.</summary>
    private const int HeavyShare = 4;

    private FilterSteps(FilterEvaluator first, FieldMask firstColumns, FilterEvaluator rest, FieldMask restColumns)
    {
        First = first;
        FirstColumns = firstColumns;
        Rest = rest;
        RestColumns = restColumns;
    }

    /// <summary>The conditions that read light columns alone.</summary>
    internal FilterEvaluator First { get; }

    internal FieldMask FirstColumns { get; }

    /// <summary>The others, for the rows the first leave (<see cref="FilterEvaluator.And"/>).</summary>
    internal FilterEvaluator Rest { get; }

    internal FieldMask RestColumns { get; }

    /// <summary>The two steps of <paramref name="filter"/> over the file of <paramref name="tree"/>; null for a filter that is judged at once.</summary>
    internal static FilterSteps? For(VortexExpr? filter, LayoutTree tree)
    {
        DType root = tree.Root.DType;
        if (filter is not LogicalExpr { IsAnd: true } || tree.Root.Encoding != LayoutEncodingId.Struct || root.Kind != DTypeKind.Struct || root.IsNullable)
        {
            return null;
        }

        List<VortexExpr> conditions = [];
        GroupPredicates.Conjuncts(filter, conditions);
        SortedSet<int>[] reads = new SortedSet<int>[conditions.Count];
        Dictionary<int, long> bytes = [];
        long all = 0;
        for (int c = 0; c < reads.Length; c++)
        {
            Named named = new Named(root, reads[c] = []);
            if (!ScanBuilder.VisitFields(conditions[c], ref named))
            {
                return null;
            }

            foreach (int field in reads[c])
            {
                // A variant's keys are read apart, by what the whole filter asks of them.
                if (root.GetField(field).Kind == DTypeKind.Variant)
                {
                    return null;
                }

                if (!bytes.ContainsKey(field))
                {
                    long held = LayoutTree.BytesUnder(tree.Root.GetChild(field), tree.File.SegmentSpecs);
                    bytes.Add(field, held);
                    all += held;
                }
            }
        }

        List<VortexExpr> first = [];
        List<VortexExpr> rest = [];
        SortedSet<int> firstReads = [];
        SortedSet<int> restReads = [];
        for (int c = 0; c < reads.Length; c++)
        {
            bool isHeavy = false;
            foreach (int field in reads[c])
            {
                isHeavy |= root.GetField(field).Kind is DTypeKind.Utf8 or DTypeKind.Binary && bytes[field] * HeavyShare >= all;
            }

            (isHeavy ? rest : first).Add(conditions[c]);
            (isHeavy ? restReads : firstReads).UnionWith(reads[c]);
        }

        return firstReads.Count == 0 || rest.Count == 0 ? null
            : new FilterSteps(new FilterEvaluator(All(first)), MaskOf(firstReads), new FilterEvaluator(All(rest)), MaskOf(restReads));
    }

    private static FieldMask MaskOf(SortedSet<int> fields) => fields.Count == 1 ? FieldMask.Single(fields.Min) : FieldMasks.Of([.. fields]);

    private static VortexExpr All(List<VortexExpr> conditions)
    {
        VortexExpr all = conditions[0];
        for (int c = 1; c < conditions.Count; c++)
        {
            all &= conditions[c];
        }

        return all;
    }

    /// <summary>The top-level columns a condition names; false for one that names anything else.</summary>
    private readonly struct Named(DType root, SortedSet<int> into) : ScanBuilder.IFieldVisitor
    {
        public bool Visit(FieldExpr field)
        {
            byte[][] segments = field.SegmentsUtf8;
            int index = segments.Length == 1 ? root.IndexOfField(segments[0]) : -1;
            if (index < 0)
            {
                return false;
            }

            into.Add(index);
            return true;
        }
    }
}
