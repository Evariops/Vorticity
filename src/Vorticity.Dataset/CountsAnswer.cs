using System;
using System.Collections.Generic;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Keys;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Writing;

namespace Vorticity.Dataset;

/// <summary>
/// How the objects' counts (<see cref="ColumnCounts"/>) answer an aggregation that asks for states
/// (<see cref="StateRequest"/>) in place of its rows: a question on one column and the measures. Its keys read the column,
/// functions of it, and other columns or functions of them that an object holds constant; its aggregates count rows, sum,
/// take the extremes or the mean of a measure the counts carry, take a quantile or a distribution of one they sketch, or
/// count the column's distinct values; its filter asks the column for values by equality or a set. Worked out once a
/// question, with the columns of its batches of states; object by object, it names the column whose counts answer
/// (<see cref="FieldOf(in PositionedObject)"/>): an object whose summaries prove the filter's other conjuncts true over its every row and the
/// other keys constant, with no row a delete marked, which its counts still hold, or with the marked rows counted by the
/// delete under a question that subtracts them (<see cref="Subtracts"/>). Any other object is read as rows. The
/// summaries bound the key's first column by the object's keys where its file does not, a text's; and values of that
/// column, under a question keyed by another, are proven so rather than counted, each object holding the values asked
/// alone when the application clusters by them.
/// </summary>
/// <remarks>
/// Nothing here knows a time: a window on an instant is a conjunct like any, which an object's summaries prove true over
/// its rows or not, and a truncation of an instant a function like any, constant over an object or not. The objects the
/// application partitions (<see cref="DatasetLayout.Partition"/>) answer whole the questions that keep to their partitions.
/// </remarks>
internal sealed class CountsAnswer
{
    // The batches' columns, the same for every object: each key's column once, the rows, each measure's states, then the
    // sketches a quantile asks, in a type arena of the answer's own.
    private readonly DTypeArena _types = new DTypeArena();

    private readonly StateRequest _request;

    // The version's columns, which an object's counts answer for when it holds them in their places.
    private readonly DatasetSchema _schema;

    // The conjuncts of the filter the counts do not answer, which an object's summaries prove true over its rows or the
    // object is read as rows; null for none.
    private readonly SummaryPruner? _rest;

    // The keys of another column than the counted one, each its column and the key itself, a function of it or the column,
    // which an object's summaries prove constant or the object is read as rows.
    private readonly (int Field, string Path, FieldExpr Key)[] _constants;

    private CountsAnswer(
        StateRequest request, DatasetSchema version, int? column, bool keyed, byte[][]? values, VortexExpr? rest,
        (int Field, string Path, FieldExpr Key)[] constants, bool readsPaths)
    {
        VortexSchema columns = version.Columns;
        DType schema = version.DType;
        _request = request;
        _schema = version;
        Column = column;
        Keyed = keyed;
        ReadsPaths = readsPaths;
        Values = values;
        _rest = rest is null ? null : new SummaryPruner(rest);
        _constants = constants;
        (KeyFields, Measures, Type) = Layout(request, columns, schema, _types);
        Bool = _types.Bool(Nullability.NonNullable);
        int sketches = 0;
        foreach ((_, _, _, bool sketch) in Measures)
        {
            sketches += sketch ? 1 : 0;
        }

        AsksSketches = sketches > 0;

        // A count, a sum, a mean or an exact distinct count reads what the counts of the rows deletes took subtract;
        // extremes, sketches and the registers of approximate distinct counts are of every row.
        Subtracts = !AsksSketches;
        foreach (AggregateKind kind in request.Kinds)
        {
            Subtracts &= kind is AggregateKind.Count or AggregateKind.Sum or AggregateKind.Average or AggregateKind.CountDistinct;
        }

        for (int key = request.Grouped; key < request.Keys.Count; key++)
        {
            Subtracts &= request.DistinctColumn(key) is null;
        }

        // A key's column a node, its validity's and its extension's at most; a word a node; a sketch's two; the struct.
        Nodes = (3 * KeyFields.Length) + (Type.FieldCount - KeyFields.Length - sketches) + (2 * sketches) + 1;
    }

    /// <summary>The column a key or the filter reads, whose counts answer; null for a question of no column, which any column's counts answer.</summary>
    internal int? Column { get; }

    /// <summary>
    /// Whether a key or a measure reads a path of a variant, whose values no object's counts hold: no object nor rollup is
    /// answered by them, and the batches' layout serves the statistics of the path's granules alone (<see cref="GranuleAnswer"/>).
    /// </summary>
    internal bool ReadsPaths { get; }

    /// <summary>Whether a key or a distinct count reads the column's values, which the entries of the values a budget left out do not give.</summary>
    internal bool Keyed { get; }

    /// <summary>The values an equality or a set asks of the column, each by its bytes as the column stores them, each once; null for every value.</summary>
    internal byte[][]? Values { get; }

    /// <summary>Whether the request asks a quantile or a distribution, which the counts' sketches answer: they are read beside them.</summary>
    internal bool AsksSketches { get; }

    /// <summary>
    /// Whether the counts of an object a delete marked answer, less those of its deleted rows (<see cref="DeletedCounts"/>):
    /// the request reads counts, sums, means and exact distinct counts alone.
    /// </summary>
    internal bool Subtracts { get; }

    /// <summary>The top-level column of each key's column of the batches, each once, in their order.</summary>
    internal int[] KeyFields { get; }

    /// <summary>Each measure the request reads, once, in its order: its name, its column, whether a float, and whether a quantile asks its sketch.</summary>
    internal (string Name, int Field, bool Floats, bool Sketch)[] Measures { get; }

    /// <summary>The type of the batches of states: a struct of their columns.</summary>
    internal DType Type { get; }

    /// <summary>The type of a validity's bits, in the answer's arena.</summary>
    internal DType Bool { get; }

    /// <summary>The nodes a batch of states adds to its arena at most.</summary>
    internal int Nodes { get; }

    /// <summary>
    /// How the objects' counts answer <paramref name="request"/> under <paramref name="filter"/> over the columns of
    /// <paramref name="version"/>; null when they answer no object of it, nor lay out batches for its granules: a key of
    /// no top-level column, or a measure that is neither such a column nor a path. Every object is then read as rows. A
    /// key or a measure on a path answers no object either, but lays the batches out (<see cref="ReadsPaths"/>).
    /// </summary>
    internal static CountsAnswer? Of(StateRequest request, VortexExpr? filter, DatasetSnapshot version) => Of(request, filter, version, out _);

    /// <summary><see cref="Of(StateRequest, VortexExpr?, DatasetSnapshot)"/>, and why it declines, for an explanation; null when it does not.</summary>
    internal static CountsAnswer? Of(StateRequest request, VortexExpr? filter, DatasetSnapshot version, out string? declined)
    {
        DType schema = version.Schema.DType;
        if (schema.IsDefault)
        {
            declined = "the version has no columns";
            return null;
        }

        // The filter: values of one column by equality or a set, which its counts answer; every other conjunct, which an
        // object's summaries prove true over its rows. Values of the key's first column, under a question keyed by another
        // column, are proven so too: the sort key holds a value's rows together, so that each object holds the values
        // asked alone, and the other column's counts answer it whatever that column holds.
        int? column = null;
        List<byte[]>? values = null;
        List<VortexExpr> rest = [];
        ExcludedValue? exclusion = null;
        if (filter is not null)
        {
            int? leading = version.Schema.ObjectOrder is { Paths: [{ } first, ..] } ? Top(Expr.Field(first), schema) : null;
            bool keyedElsewhere = false;
            foreach (FieldExpr key in request.Keys)
            {
                keyedElsewhere |= key is ColumnFieldExpr && Top(key, schema) is int keyField && keyField != leading;
            }

            List<VortexExpr> conjuncts = [];
            GroupPredicates.Conjuncts(filter, conjuncts);
            foreach (VortexExpr conjunct in conjuncts)
            {
                (FieldExpr? asked, FilterLiteral[]? literals) = Asked(conjunct);
                if (asked is not null && Top(asked, schema) is int field && (column is null || column == field)
                    && !(keyedElsewhere && field == leading)
                    && ValuesOf(literals!, schema.GetField(field)) is { } wanted)
                {
                    column = field;
                    values = values is null ? wanted : values.FindAll(new HashSet<byte[]>(wanted, ByteKeys.Instance).Contains);
                    continue;
                }

                // One value of a declared identifier left out, whose rows the identifier's postings find in each object.
                if (exclusion is null && conjunct is ComparisonExpr { Op: ComparisonOp.NotEqual, Field: ColumnFieldExpr excluded } other
                    && other.Value.Kind != FilterLiteralKind.Null && Top(excluded, schema) is int identifier
                    && Identifies(version.Schema, identifier))
                {
                    exclusion = new ExcludedValue(identifier, excluded.Path, new ComparisonExpr(excluded, ComparisonOp.Equal, other.Value));
                    continue;
                }

                rest.Add(conjunct);
            }
        }

        // The keys: a column itself is the one counted, the first met when the filter asks none; another column, or a
        // function of one, each object holds constant; a function of the counted column, its counts give.
        List<(int Field, string Path, FieldExpr Key)> constants = [];
        bool paths = false;
        foreach (FieldExpr key in request.Keys)
        {
            // A path's values are no column's: no object's counts hold them, its granules' statistics may.
            if (key is VariantFieldExpr)
            {
                paths = true;
                continue;
            }

            if (key is not ColumnFieldExpr)
            {
                continue;
            }

            if (Top(key, schema) is not int field)
            {
                declined = "a key reads no top-level column";
                return null;
            }

            if (column is null || column == field)
            {
                column = field;
                continue;
            }

            constants.Add((field, key.Path, key));
        }

        foreach (FieldExpr key in request.Keys)
        {
            FieldExpr inner = key;
            while (inner is FunctionFieldExpr function)
            {
                inner = function.Column;
            }

            if (ReferenceEquals(inner, key))
            {
                continue;
            }

            if (Top(inner, schema) is not int field)
            {
                declined = "a key is a function of no top-level column";
                return null;
            }

            if (field != column)
            {
                constants.Add((field, inner.Path, key));
            }
        }

        // The measures: top-level columns, which the counts carry as numbers; or paths, which their granules' statistics may.
        foreach (FieldExpr? input in request.InputFields)
        {
            paths |= input is VariantFieldExpr;
            if (input is not (null or VariantFieldExpr) && Top(input, schema) is null)
            {
                declined = "a measure reads no top-level column";
                return null;
            }
        }

        bool keyed = false;
        foreach (FieldExpr key in request.Keys)
        {
            keyed |= Top(Inner(key), schema) is int field && field == column;
        }

        declined = null;
        return new CountsAnswer(
            request, version.Schema, column, keyed, values?.ToArray(), GroupPredicates.And(null, rest), [.. constants], paths)
        {
            Exclusion = exclusion,
        };
    }

    /// <summary>Whether a column of <paramref name="dtype"/> named <paramref name="path"/> holds no null: its type says so, or the summaries.</summary>
    internal static bool NoNull(ObjectSummaries summaries, string path, DType dtype) =>
        !dtype.IsNullable || (summaries.TryGet(path, out ColumnSummary column) && column.HasNullCount && column.NullCount == 0);

    /// <summary>Whether column <paramref name="field"/> of <paramref name="version"/> is a declared identifier, which every job indexes.</summary>
    private static bool Identifies(DatasetSchema version, int field)
    {
        string name = version.Columns[field].Name;
        foreach (string identifier in version.Identifiers)
        {
            if (string.Equals(identifier, name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// The value of a declared identifier the filter leaves out, <c>id != v</c>, a conjunct of it: the identifier's column,
    /// its name, and <c>id == v</c>, which the identifier's postings find the rows of in each object
    /// (<see cref="VortexDataset.LookupAsync"/>), whose counts a question that subtracts takes from the object's
    /// (<see cref="DeletedCounts.Less"/>). A row whose identifier is null is left out too, which a count cannot tell: an
    /// object whose summaries do not prove the column holds none is read as rows. Null for none; a second is a conjunct
    /// like any, which summaries prove or not.
    /// </summary>
    internal ExcludedValue? Exclusion { get; private init; }

    /// <summary>
    /// The summaries an object <paramref name="held"/> is judged by: its entry's, the key's first column bounded by its keys
    /// where they do not bound it, the partition's column held to its value (<see cref="PositionedObject.Summaries(DatasetSchema)"/>).
    /// </summary>
    internal ObjectSummaries SummariesOf(in PositionedObject held) => held.Summaries(_schema);

    /// <summary>
    /// The column whose counts answer for the object <paramref name="held"/>: the column asked, or for a question of no
    /// column the one whose counts' region is least; null when its rows are read: rows a delete marked, which its counts
    /// still hold, unless the delete counted them and the question subtracts them; a conjunct or a key its summaries do
    /// not prove true over every row or constant; no counts of the column that answer (<see cref="Carries"/>); or columns of
    /// an earlier schema, which its counts name by their places.
    /// </summary>
    internal int? FieldOf(in PositionedObject held) => FieldOf(held, out _);

    /// <summary><see cref="FieldOf(in PositionedObject)"/>, and why no column answers, for an explanation; null when one does.</summary>
    internal int? FieldOf(in PositionedObject held, out string? declined)
    {
        ObjectEntry entry = held.Entry;
        if (ReadsPaths)
        {
            declined = "a key or a measure reads a path, whose values no object's counts hold";
            return null;
        }

        if (entry.HasDeletions && !(entry.HasNegatives && Subtracts))
        {
            declined = "a delete marked rows its counts still hold";
            return null;
        }

        if (entry.Contents is not { Counts.Count: > 0 } contents || !_schema.Holds(entry))
        {
            declined = entry.Contents is { Counts.Count: > 0 } ? "its columns are an earlier schema's" : "it keeps no counts";
            return null;
        }

        ObjectSummaries summaries = SummariesOf(held);
        if (_rest is { } rest && !rest.MustMatch(summaries.Columns, entry.PhysicalRows))
        {
            declined = "its summaries do not prove the filter's conjuncts on other columns true over its rows";
            return null;
        }

        // A value left out: its rows found by the identifier's postings, the object's counts less theirs, for an object no
        // delete marked whose identifier holds no null.
        if (Exclusion is (int excluded, string excludedPath, _)
            && (!Subtracts || entry.HasDeletions || contents.DirectoryRegion is null || !NoNull(summaries, excludedPath, _schema.DType.GetField(excluded))))
        {
            declined = !Subtracts ? "a value is left out of a question its counts cannot subtract from" : "a value is left out where its postings or its column's nulls are unknown";
            return null;
        }

        foreach ((_, string path, FieldExpr key) in _constants)
        {
            if (ConstantOf(summaries, path, key) is null)
            {
                declined = "a key's column is not constant in it, nor the counted one";
                return null;
            }
        }

        int? answered = Column is { } asked
            ? contents.CountsOf(asked) is not null && Carries(contents, asked) ? asked : null
            : Least(contents);
        declined = answered is null ? "its counts of the column do not carry what the question reads" : null;
        return answered;
    }

    /// <summary>
    /// Whether the counts of column <paramref name="field"/> of an object of <paramref name="contents"/> answer the request:
    /// sketched under a quantile, and, as its contents say, carrying every measure it reads, and every value where a key or
    /// the values asked read them, a budget having left none out; taken to where the contents do not say.
    /// </summary>
    private bool Carries(ObjectContents contents, int field)
    {
        if (AsksSketches && contents.SketchesOf(field) is null)
        {
            return false;
        }

        if (contents.CarriedOf(field) is not { } carried)
        {
            return true;
        }

        foreach ((_, int measure, _, _) in Measures)
        {
            if (Array.IndexOf(carried.Measures, measure) < 0)
            {
                return false;
            }
        }

        return !carried.LeavesOut || (!Keyed && Values is null);
    }

    /// <summary>
    /// The column whose totals answer for the rollup <paramref name="rollup"/> (<see cref="RollupEntry"/>), as an object's
    /// counts answer for it: the union of its objects' summaries proves every conjunct the counts do not hold true over
    /// their rows and every other key constant, and it keeps the column's totals; the column asked, or for a question of
    /// no column the one whose totals' region is least. Null when its objects are taken one by one.
    /// </summary>
    internal int? FieldOf(RollupEntry rollup)
    {
        if ((_rest is { } rest && !rest.MustMatch(rollup.Summaries.Columns, rollup.Rows)) || rollup.Columns.Count == 0 || Exclusion is not null || ReadsPaths)
        {
            return null;
        }

        if (!Constant(rollup.Summaries))
        {
            return null;
        }

        // The column asked, or the least whose totals answer; its totals carry every measure the request reads, sketched
        // when a quantile asks, and keep every value when a key or the values asked read them.
        RollupColumn? counted = null;
        foreach (RollupColumn column in rollup.Columns)
        {
            if ((Column is null || column.Field == Column) && Answers(column, buckets: false) && (counted is not { } least || column.Counts.Length < least.Counts.Length))
            {
                counted = column;
            }
        }

        return counted?.Field;
    }

    /// <summary>
    /// The column whose counts by bucket answer for the rollup <paramref name="rollup"/> bucket by bucket, where its totals
    /// do not (<see cref="FieldOf(RollupEntry)"/>), and the summaries of each bucket: the rollup's, the key's first column
    /// bounded by the bucket's (<see cref="DatasetKey.Within"/>), which prove every conjunct the counts do not hold true
    /// over the bucket's rows and every other key constant; null for a bucket they refute the filter over
    /// (<paramref name="pruner"/>), which gives no row. Null when a bucket does neither, or the rollup keeps no buckets.
    /// </summary>
    internal (int Field, ObjectSummaries?[] Buckets)? BucketsOf(RollupEntry rollup, DatasetKey key, SummaryPruner? pruner)
    {
        if (rollup.Buckets.Count < 2 || Exclusion is not null || ReadsPaths)
        {
            return null;
        }

        ObjectSummaries?[] buckets = new ObjectSummaries?[rollup.Buckets.Count];
        for (int b = 0; b < buckets.Length; b++)
        {
            RollupBucket bucket = rollup.Buckets[b];
            ObjectSummaries summaries = key.Within(rollup.Summaries, bucket.Low, bucket.High);
            if (pruner is not null && !pruner.MayMatch(summaries.Columns, bucket.Rows))
            {
                continue;
            }

            if ((_rest is { } rest && !rest.MustMatch(summaries.Columns, bucket.Rows)) || !Constant(summaries))
            {
                return null;
            }

            buckets[b] = summaries;
        }

        RollupColumn? counted = null;
        foreach (RollupColumn column in rollup.Columns)
        {
            if (column.BucketCounts is { } region && (Column is null || column.Field == Column) && Answers(column, buckets: true)
                && (counted is not { } least || region.Length < least.BucketCounts!.Value.Length))
            {
                counted = column;
            }
        }

        return counted is { } chosen ? (chosen.Field, buckets) : null;
    }

    /// <summary>
    /// Whether the totals of <paramref name="column"/>, or its counts by bucket under <paramref name="buckets"/>, carry
    /// every measure the request reads, sketched when a quantile asks, and keep every value when a key or the values asked
    /// read them.
    /// </summary>
    private bool Answers(RollupColumn column, bool buckets)
    {
        foreach ((_, int field, _, bool sketch) in Measures)
        {
            if (Array.IndexOf(column.MeasureFields, field) < 0
                || (sketch && (!column.Sketched || (buckets && column.BucketSketches is null) || _request.SketchBits > ColumnCountsBuilder.SketchBits)))
            {
                return false;
            }
        }

        return !column.LeavesOut || (!Keyed && Values is null);
    }

    /// <summary>Whether <paramref name="summaries"/> prove every key of another column, or of a function of one, constant.</summary>
    private bool Constant(ObjectSummaries summaries)
    {
        foreach ((_, string path, FieldExpr key) in _constants)
        {
            if (ConstantOf(summaries, path, key) is null)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The value an object's column <paramref name="path"/> holds that makes <paramref name="key"/> constant over its rows,
    /// as its summaries prove it: the least, when the key's image of it is its greatest's and the column holds no null;
    /// null when they prove no such thing. Bounds that are not exact lie outwards, which keeps the proof: a non-decreasing
    /// function sends every value between them between their images.
    /// </summary>
    internal static FilterLiteral? ConstantOf(ObjectSummaries summaries, string path, FieldExpr key)
    {
        if (!summaries.TryGet(path, out ColumnSummary column) || !column.HasMin || !column.HasMax || !column.HasNullCount || column.NullCount != 0
            || Image(key, column.Min) is not { } low || Image(key, column.Max) is not { } high || KeyCursor.Compare(low, high) != 0)
        {
            return null;
        }

        return column.Min;
    }

    /// <summary>The image of <paramref name="value"/> through the functions of <paramref name="key"/>, the innermost first; null when one does not read it.</summary>
    internal static FilterLiteral? Image(FieldExpr key, FilterLiteral value)
    {
        if (key is not FunctionFieldExpr function)
        {
            return value;
        }

        return Image(function.Column, value) is { } inner && function.Function.TryMap(inner, out FilterLiteral image) ? image : null;
    }

    /// <summary>The column <paramref name="key"/> reads, under its functions.</summary>
    internal static FieldExpr Inner(FieldExpr key)
    {
        while (key is FunctionFieldExpr function)
        {
            key = function.Column;
        }

        return key;
    }

    /// <summary>
    /// The states the counts <paramref name="counts"/> of the object whose summaries are <paramref name="summaries"/> give,
    /// with <paramref name="sketches"/> their sketches when the request asks them: an entry a row of states, those of the
    /// values asked; null when the counts lack a measure the request reads, the sketches a quantile asks, or a value a key
    /// asks the budget left out.
    /// </summary>
    internal StateRows? Rows(ColumnCounts counts, ColumnSketches? sketches, ObjectSummaries summaries)
    {
        StateRows rows = new StateRows(this);
        return Fill(rows, counts, sketches, summaries) ? rows : null;
    }

    /// <summary>
    /// Makes <paramref name="rows"/>, a stream's, hold the states <see cref="Rows"/> gives, in place of those it held: its
    /// arrays kept from one object to the next. False, and what it holds left to no read, where <see cref="Rows"/> gives
    /// none.
    /// </summary>
    internal bool Fill(StateRows rows, ColumnCounts counts, ColumnSketches? sketches, ObjectSummaries summaries)
    {
        // Each measure's place among those the counts carry.
        Span<int> places = rows.Places;
        for (int i = 0; i < Measures.Length; i++)
        {
            int place = Array.IndexOf(counts.MeasureFields, Measures[i].Field);
            if (place < 0 || (counts.Kinds[place] == MeasureKind.Float) != Measures[i].Floats)
            {
                return false;
            }

            if (Measures[i].Sketch && (!counts.Sketched || sketches is not { } held || held.Entries != counts.Entries
                || held.Measures != counts.MeasureFields.Length || _request.SketchBits > ColumnCountsBuilder.SketchBits))
            {
                return false;
            }

            places[i] = place;
        }

        // The values a budget left out give no value of their own, which a key or the values asked read.
        foreach (CountGroup group in counts.Groups)
        {
            if (group.Kind == CountedValue.Others && (Keyed || Values is not null))
            {
                return false;
            }
        }

        // The value each constant key's column holds over the object, as the column stores it.
        Span<byte[]?> constants = rows.Constants;
        constants.Clear();
        foreach ((int field, string path, FieldExpr key) in _constants)
        {
            int at = Array.IndexOf(KeyFields, field);
            if (ConstantOf(summaries, path, key) is not { } value || ValuesOf([value], _schema.DType.GetField(field)) is not [{ } bytes, ..])
            {
                return false;
            }

            constants[at] = bytes;
        }

        // The entries: those of the values asked, or every one.
        Span<int> entries = rows.Entries(counts.Entries);
        int taken = 0;
        if (Values is { } asked)
        {
            foreach (byte[] value in asked)
            {
                if (GroupOf(counts.Groups, value) is { } group)
                {
                    Take(group, entries, ref taken);
                }
            }
        }
        else
        {
            foreach (CountGroup group in counts.Groups)
            {
                Take(group, entries, ref taken);
            }
        }

        rows.Hold(counts, sketches, taken);
        return true;
    }

    /// <summary>Takes into <paramref name="entries"/> those of <paramref name="group"/>.</summary>
    private static void Take(CountGroup group, Span<int> entries, ref int taken)
    {
        for (int entry = group.FirstEntry; entry < group.FirstEntry + group.Entries; entry++)
        {
            entries[taken++] = entry;
        }
    }

    /// <summary>The group of <paramref name="value"/>, searched among the values, which follow the nulls and those left out in the order of their bytes; null for none.</summary>
    private static CountGroup? GroupOf(CountGroup[] groups, byte[] value)
    {
        int low = 0;
        while (low < groups.Length && groups[low].Kind != CountedValue.Value)
        {
            low++;
        }

        int high = groups.Length - 1;
        while (low <= high)
        {
            int middle = (low + high) >>> 1;
            int order = groups[middle].Value.AsSpan().SequenceCompareTo(value);
            if (order == 0)
            {
                return groups[middle];
            }

            (low, high) = order < 0 ? (middle + 1, high) : (low, middle - 1);
        }

        return null;
    }

    /// <summary>
    /// The batches' columns of <paramref name="request"/> over <paramref name="columns"/>: each key's column once, under the
    /// name a batch of states gives it, the rows, each measure's states, then the sketches a quantile asks, typed in
    /// <paramref name="types"/>. A path a key or a measure reads is numbered past the columns, in the order the keys, then
    /// the measures, first read it; a key's carries its values under its text, of the type its read gives them.
    /// </summary>
    internal static (int[] KeyFields, (string Name, int Field, bool Floats, bool Sketch)[] Measures, DType Type) Layout(
        StateRequest request, VortexSchema columns, DType schema, DTypeArena types)
    {
        List<int> keyFields = [];
        List<VortexField> fields = [];
        List<string>? paths = null;
        foreach (FieldExpr key in request.Keys)
        {
            if (key is VariantFieldExpr path)
            {
                int numbered = columns.Count + PathNumber(paths ??= [], path.Text);
                if (!keyFields.Contains(numbered))
                {
                    keyFields.Add(numbered);
                    fields.Add(new VortexField(path.Text, VariantFieldExpr.TypeOf(path.Read)));
                }

                continue;
            }

            FieldExpr inner = Inner(key);
            int field = columns.IndexOf(inner.Path);
            if (!keyFields.Contains(field))
            {
                keyFields.Add(field);
                fields.Add(new VortexField(StateRequest.KeyColumn(inner.Path), columns[field].Type.Nullable));
            }
        }

        fields.Add(new VortexField(StateRequest.RowsColumn, VortexType.Int64));
        List<(string Name, int Field, bool Floats, bool Sketch)> measures = [];
        for (int i = 0; i < request.Inputs.Count; i++)
        {
            if (request.Inputs[i] is not { } name)
            {
                continue;
            }

            bool sketch = request.Kinds[i] is AggregateKind.Distribution or AggregateKind.Quantile;
            int at = measures.FindIndex(measure => string.Equals(measure.Name, name, StringComparison.Ordinal));
            if (at >= 0)
            {
                measures[at] = measures[at] with { Sketch = measures[at].Sketch || sketch };
                continue;
            }

            if (request.InputFields[i] is VariantFieldExpr path)
            {
                measures.Add((name, columns.Count + PathNumber(paths ??= [], path.Text), path.Read is VariantRead.AsDouble or VariantRead.ToDouble, sketch));
                continue;
            }

            int field = columns.IndexOf(name);
            measures.Add((name, field, schema.GetField(field) is { Kind: DTypeKind.Primitive, PType: PType.F32 or PType.F64 }, sketch));
        }

        foreach ((string name, _, bool floats, _) in measures)
        {
            fields.Add(new VortexField(StateRequest.ValuesOf(name), VortexType.Int64));
            foreach (string word in MeasureLayout.SumWords(floats))
            {
                fields.Add(new VortexField(StateRequest.SumWord(name, word), VortexType.Int64));
            }

            fields.Add(new VortexField(StateRequest.LeastOf(name), VortexType.Int64));
            fields.Add(new VortexField(StateRequest.GreatestOf(name), VortexType.Int64));
        }

        foreach ((string name, _, _, bool sketch) in measures)
        {
            if (sketch)
            {
                fields.Add(new VortexField(StateRequest.SketchOf(name), VortexType.Binary.Nullable));
            }
        }

        return ([.. keyFields], [.. measures], VortexTypes.ToDType(VortexSchema.Create([.. fields]), types));
    }

    /// <summary>The place of the path <paramref name="text"/> among <paramref name="paths"/>, added at their end the first time.</summary>
    private static int PathNumber(List<string> paths, string text)
    {
        int at = paths.IndexOf(text);
        if (at < 0)
        {
            paths.Add(text);
            at = paths.Count - 1;
        }

        return at;
    }

    /// <summary>
    /// The column and the values <paramref name="conjunct"/> asks by equality, by a set, or by a disjunction of them over
    /// one column; (null, null) for any other.
    /// </summary>
    private static (FieldExpr? Field, FilterLiteral[]? Literals) Asked(VortexExpr conjunct) => conjunct switch
    {
        ComparisonExpr { Op: ComparisonOp.Equal } equal => (equal.Field, [equal.Value]),
        InExpr set => (set.Field, set.Literals),
        LogicalExpr { IsAnd: false } either
            when Asked(either.Left) is (ColumnFieldExpr left, { } some) && Asked(either.Right) is (ColumnFieldExpr right, { } others)
            && left.Path == right.Path => (left, [.. some, .. others]),
        _ => (null, null),
    };

    /// <summary>The top-level column <paramref name="field"/> reads as it is, or null for a path, a function or a column the schema lacks.</summary>
    private static int? Top(FieldExpr field, DType schema) =>
        field is ColumnFieldExpr && !field.Path.Contains('.', StringComparison.Ordinal) && schema.IndexOfField(field.Path) is int index and >= 0
            ? index
            : null;

    /// <summary>The column of the least counts region of <paramref name="contents"/> among those that answer (<see cref="Carries"/>); null for none.</summary>
    private int? Least(ObjectContents contents)
    {
        (int Field, long Bytes)? least = null;
        foreach ((int field, IndexSegment region) in contents.Counts)
        {
            if (Carries(contents, field) && region.Length < (least?.Bytes ?? long.MaxValue))
            {
                least = (field, region.Length);
            }
        }

        return least?.Field;
    }

    /// <summary>
    /// The bytes of each of <paramref name="literals"/> as a column of <paramref name="dtype"/> stores them, each once, in the
    /// order they first come, which the entries of the counts that answer follow; null for one it cannot hold so.
    /// </summary>
    internal static List<byte[]>? ValuesOf(FilterLiteral[] literals, DType dtype) =>
        KeyLayout.TryOf(dtype, out KeyLayout layout) ? ValuesOf(literals, layout) : null;

    /// <summary><see cref="ValuesOf(FilterLiteral[], DType)"/> of the values of <paramref name="set"/>, encoded once and kept with it.</summary>
    internal static List<byte[]>? ValuesOf(InExpr set, DType dtype) =>
        KeyLayout.TryOf(dtype, out KeyLayout layout) ? set.StoredFor(layout, ValuesOf) : null;

    private static List<byte[]>? ValuesOf(FilterLiteral[] literals, KeyLayout layout)
    {
        // One literal gives no value twice, a zero's two encodings being of other bytes; those of more are told apart by hash.
        List<byte[]> values = new List<byte[]>(literals.Length);
        HashSet<byte[]>? held = literals.Length > 1 ? new HashSet<byte[]>(literals.Length, ByteKeys.Instance) : null;
        Span<byte> scratch = stackalloc byte[sizeof(ulong)];
        Span<byte> zero = stackalloc byte[sizeof(ulong)];
        foreach (FilterLiteral literal in literals)
        {
            if (literal.Kind == FilterLiteralKind.Null || !layout.TryEncode(literal, scratch, out ReadOnlySpan<byte> key, zero, out bool hasOtherZero))
            {
                return null;
            }

            Add(key);
            if (hasOtherZero)
            {
                Add(zero[..layout.Width]);
            }
        }

        return values;

        void Add(ReadOnlySpan<byte> value)
        {
            byte[] bytes = value.ToArray();
            if (held is null || held.Add(bytes))
            {
                values.Add(bytes);
            }
        }
    }
}

/// <summary>
/// An object's entries of the counts that answer, as batches of states (<see cref="RecordBatch.CarriesStates"/>): a row an
/// entry, its keys' columns, the column's value and the values the object holds constant, its rows, and each measure's
/// states and sketch under the names <see cref="StateRequest"/> gives them, in the columns the answer lays out. A stream's
/// holds one object's after another (<see cref="CountsAnswer.Fill"/>), its arrays kept, its entries' rented until
/// <see cref="Release"/>.
/// </summary>
internal sealed class StateRows : StateTable
{
    private ColumnCounts _counts = null!;
    private ColumnSketches? _sketches;
    private Block<int> _entries;
    private int _count;

    // Each measure, its place among the counts', and its first word among an entry's.
    private readonly (string Name, int Field, bool Floats, bool Sketch)[] _measures;
    private readonly int[] _places;
    private readonly int[] _wordAt;

    // The value each key's column holds over the object, as the column stores it, for a column the object holds constant;
    // null for the counted column, whose entries give their own.
    private readonly byte[]?[] _constants;

    /// <summary>Rows of the states of <paramref name="answer"/>, holding none yet.</summary>
    internal StateRows(CountsAnswer answer)
        : base(answer.KeyFields.Length, answer.Measures, answer.Type, answer.Bool)
    {
        _measures = answer.Measures;
        _places = new int[_measures.Length];
        _wordAt = new int[_measures.Length];
        _constants = new byte[]?[answer.KeyFields.Length];
    }

    /// <summary>The rows of states: an entry each.</summary>
    internal int Count => _count;

    /// <summary>Each measure's place among those of the counts held next, which the answer sets.</summary>
    internal Span<int> Places => _places;

    /// <summary>The value each key's column holds over the object held next, which the answer sets.</summary>
    internal Span<byte[]?> Constants => _constants;

    /// <summary>Room for <paramref name="entries"/> entries of the counts held next, a block of the pool, which the answer fills.</summary>
    internal Span<int> Entries(int entries)
    {
        Blocks.Ensure(ref _entries, entries);
        return _entries.AsSpan(0, entries);
    }

    /// <summary>Holds the first <paramref name="count"/> entries set of <paramref name="counts"/>, with <paramref name="sketches"/> their sketches.</summary>
    internal void Hold(ColumnCounts counts, ColumnSketches? sketches, int count)
    {
        _counts = counts;
        _sketches = sketches;
        _count = count;

        // Each measure's first word among an entry's: past the rows', those of the measures before its place.
        for (int i = 0; i < _places.Length; i++)
        {
            int at = 1;
            for (int m = 0; m < _places[i]; m++)
            {
                at += MeasureLayout.Words(counts.Kinds[m] == MeasureKind.Float);
            }

            _wordAt[i] = at;
        }
    }

    /// <summary>Gives the entries' block back: no row is read after.</summary>
    internal void Release()
    {
        Blocks.Return(_entries);
        (_entries, _count, _counts, _sketches) = (default, 0, null!, null);
        _constants.AsSpan().Clear();
    }

    /// <inheritdoc/>
    protected override void FillWords(Span<long> into, int start, int word)
    {
        // The word among an entry's: its rows, or a measure's word where the measure's place among the counts' puts it.
        int at = word;
        for (int i = 0, rest = word - 1; rest >= 0 && i < _places.Length; i++)
        {
            int length = MeasureLayout.Words(_measures[i].Floats);
            if (rest < length)
            {
                at = _wordAt[i] + rest;
                break;
            }

            rest -= length;
        }

        for (int i = 0; i < into.Length; i++)
        {
            into[i] = _counts.WordsOf(_entries[start + i])[at];
        }
    }

    /// <inheritdoc/>
    protected override bool KeyOf(int row, int key, out ReadOnlySpan<byte> value)
    {
        byte[]? bytes = _constants[key] ?? ValueOf(_entries[row]);
        value = bytes;
        return bytes is not null;
    }

    /// <inheritdoc/>
    protected override bool SketchOf(int row, int measure, out ReadOnlySpan<byte> sketch)
    {
        byte[]? held = _sketches!.SketchOf(_entries[row], _places[measure]);
        sketch = held;
        return held is not null;
    }

    /// <summary>The value of the group entry <paramref name="entry"/> belongs to; null for the nulls'.</summary>
    private byte[]? ValueOf(int entry)
    {
        CountGroup[] groups = _counts.Groups;
        int low = 0;
        int high = groups.Length - 1;
        while (low < high)
        {
            int middle = (low + high + 1) / 2;
            if (groups[middle].FirstEntry <= entry)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return groups[low].Value;
    }
}

/// <summary>
/// One value of a declared identifier a filter leaves out (<see cref="CountsAnswer.Exclusion"/>), or of another column
/// (<see cref="GranuleAnswer"/>): the column, its name, and the equality its postings, or another column's locate, Bloom
/// filters or postings, place the rows of. The question that asks it places the value through it, an identifier's lookup
/// over the partitions' indexes made once, the objects it may be placed in noted as the plan finds them, and its places in
/// the objects answered through their granules as their reads find them; made apart, it costs nothing to the questions
/// that leave no value out.
/// </summary>
internal sealed class ExcludedValue(int field, string path, VortexExpr found, bool identifier = true)
{
    private PartitionLookup? _lookup;
    private bool _looked;
    private HashSet<UInt128>? _placed;
    private System.Collections.Concurrent.ConcurrentDictionary<UInt128, List<RowRange>?>? _places;

    /// <summary>The value's column.</summary>
    internal int Field { get; } = field;

    /// <summary>
    /// The shredded key of the variant column <see cref="Field"/> the value is left out of, read in a class its statistics
    /// over the granules list; null for a column's value. A row that holds no value of the key is left out too.
    /// </summary>
    internal VariantFieldExpr? Key { get; init; }

    /// <summary>
    /// Whether the column is a declared identifier, whose postings place the value, an object they do not place it in left to
    /// its rows; another column's is placed by its object's indexes, an object none of them places it in judged under the
    /// whole filter.
    /// </summary>
    internal bool Identifier { get; } = identifier;

    /// <summary>Its name, as the filter names it.</summary>
    internal string Path { get; } = path;

    /// <summary><c>id == v</c>, which the identifier's postings place the rows of.</summary>
    internal VortexExpr Found { get; } = found;

    /// <summary>The lookup of the value over the partitions' indexes of <paramref name="version"/>, made once; null where they hold none.</summary>
    internal PartitionLookup? Lookup(VortexDataset dataset, DatasetSnapshot version)
    {
        if (!_looked)
        {
            _lookup = PartitionLookup.Of(dataset, version, Found);
            _looked = true;
        }

        return _lookup;
    }

    /// <summary>
    /// Notes <paramref name="places"/>, the runs of the rows of the object <paramref name="uid"/> that may hold the value, as
    /// its read found them, beside its statistics; null where its postings did not say. Read side by side, objects note theirs
    /// at once.
    /// </summary>
    internal void Hold(UInt128 uid, List<RowRange>? places) =>
        System.Threading.LazyInitializer.EnsureInitialized(ref _places, static () => new System.Collections.Concurrent.ConcurrentDictionary<UInt128, List<RowRange>?>())[uid] = places;

    /// <summary>The places of the value in the object <paramref name="uid"/> its read noted, taken; null for none.</summary>
    internal List<RowRange>? PlacesOf(UInt128 uid) => _places is { } held && held.TryRemove(uid, out List<RowRange>? places) ? places : null;

    /// <summary>Notes that the postings of an identifier may place the value in the object <paramref name="uid"/>.</summary>
    internal void Place(UInt128 uid) => (_placed ??= []).Add(uid);

    /// <summary>Whether the postings of an identifier may place the value in the object <paramref name="uid"/>, as noted.</summary>
    internal bool Placed(UInt128 uid) => _placed?.Contains(uid) == true;

    internal void Deconstruct(out int field, out string path, out VortexExpr found) => (field, path, found) = (Field, Path, Found);
}
