using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vorticity.Expressions;
using Vorticity.RowEncoding;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Types.Serialization;

namespace Vorticity.Dataset;

/// <summary>A column name the dataset no longer uses, and what became of its column.</summary>
/// <param name="Name">
/// The name. No column of the dataset takes it again, so that an object written while the name was
/// in use can never lend its values to another column.
/// </param>
/// <param name="Current">The column's name now, when it was renamed; empty when it was dropped.</param>
internal readonly record struct RetiredColumn(string Name, string Current);

/// <summary>
/// The dataset's columns at one version, the layout over them, and the names its columns
/// had before. An object written under an earlier schema still holds its columns under those
/// names, with the types they had then, and reads as this schema through <see cref="ColumnsOf"/>.
/// </summary>
/// <remarks>
/// Columns are matched by name, which is sound because a name is never used for a second column:
/// an object's field is the column of that name now, or the column a rename moved the name to,
/// or nothing when its column was dropped. The summaries an entry carries are keyed by those
/// names too, so a column read under another name is simply not pruned by them.
/// </remarks>
internal sealed class DatasetSchema
{
    private readonly Dictionary<string, string> _renamed;
    private readonly HashSet<string> _retired;
    private readonly int _hash;

    // What ColumnsOf found for each file's dtype: a file's dtype lives in an arena of its own for as
    // long as the file is open, and an object every scan of a version reads is asked about each time.
    private readonly ConditionalWeakTable<DTypeArena, Mapped> _mapped = new ConditionalWeakTable<DTypeArena, Mapped>();

    private DatasetSchema(
        ReadOnlyMemory<byte> bytes, IReadOnlyList<RetiredColumn> retired, DatasetLayout? layout, ReadOnlyMemory<byte> policy,
        IReadOnlyList<string> identifiers, IReadOnlyList<string> shreddedPaths)
    {
        Bytes = bytes;
        Retired = retired;
        PolicyBytes = policy;
        Identifiers = identifiers;
        ShreddedPaths = shreddedPaths;
        IndexPolicy = Indexes.IndexDirectory.PolicyOf(policy.Span);
        IndexedColumns = new HashSet<string>(IndexPolicy.Columns.Keys, StringComparer.Ordinal);
        DType = bytes.IsEmpty ? default : DTypeProtobuf.Read(bytes.Span, new DTypeArena());

        // The schema as an object's table of contents holds it, kept by its hash for the tables that name it by that hash:
        // those of the small objects written under this schema.
        if (!DType.IsDefault)
        {
            FileSchema = Vorticity.Types.Serialization.DTypeFlatBuffers.Serialize(DType);
            FileSchemaHash = Indexes.SchemaInterns.Intern(FileSchema);
        }

        Columns = DType.IsDefault ? VortexSchema.Create([]) : VortexTypes.SchemaOf(DType);
        Layout = DType.IsDefault ? null : LayoutPlan.Of(layout, DType);
        Tree = Layout is { } plan && (plan.Partition is not null || plan.Components.Count > 0)
            ? SortKey.Of(plan, partition: true, plan.Components.Count)
            : null;
        ObjectOrder = Layout?.Order(partition: false);
        TreeOrder = Layout?.Order(partition: true);
        Key = Layout is { Partition: null } && Layout.ColumnPaths() is { } paths ? DatasetKey.OfLayout(paths, DType) : null;
        Cut = ValueCut.Of(Layout, Tree);
        RollupKey = Key ?? (Cut is { Path: { } partitioned } ? DatasetKey.For([partitioned], DType) : null);
        _hash = DType.IsDefault ? 0 : DType.GetHashCode();
        _renamed = new Dictionary<string, string>(StringComparer.Ordinal);
        _retired = new HashSet<string>(StringComparer.Ordinal);
        foreach (RetiredColumn column in retired)
        {
            _retired.Add(column.Name);
            if (column.Current.Length > 0)
            {
                _renamed[column.Name] = column.Current;
            }
        }
    }

    /// <summary>The schema as a header records it.</summary>
    internal ReadOnlyMemory<byte> Bytes { get; }

    /// <summary>The schema as the engine holds it; default for a dataset that has none yet.</summary>
    internal DType DType { get; }

    /// <summary>
    /// The schema as the file of an object written under it holds it, and as its table of contents does; empty for a
    /// dataset that has none yet.
    /// </summary>
    internal byte[] FileSchema { get; } = [];

    /// <summary>The hash a table of contents names <see cref="FileSchema"/> by (<see cref="Indexes.SchemaInterns"/>).</summary>
    internal UInt128 FileSchemaHash { get; }

    /// <summary>The schema as a caller sees it, and binds a record to.</summary>
    internal VortexSchema Columns { get; }

    /// <summary>The dataset's layout resolved against these columns; null when it states neither a partition nor a key.</summary>
    internal LayoutPlan? Layout { get; }

    /// <summary>
    /// The order of the dataset's rows and of its trees, row-encoded: the partition, then the key's components, each
    /// ascending with nulls last; null when the layout states neither. What a tree key leads with, what an entry's last
    /// key holds, and what a merge compares.
    /// </summary>
    internal SortKey? Tree { get; }

    /// <summary>Whether the layout states a key, whose order every object's rows are in.</summary>
    internal bool Keyed => Layout is { Components.Count: > 0 };

    /// <summary>Whether the layout states a partition, which leads the tree and holds each object's rows.</summary>
    internal bool Partitioned => Layout?.Partition is not null;

    /// <summary>
    /// The top-level column the key's first component reads as it is, whose values an object's rows come in the order of:
    /// what its dictionary is priced as sorted by; -1 for none.
    /// </summary>
    internal int SortedColumn => Layout is { Components: [{ Function: null, Read: null } first, ..] }
        && !first.Value.SourcePath.Contains('.', StringComparison.Ordinal) ? first.Field : -1;

    /// <summary>
    /// The key over the columns of the layout's components, when each is a column's own values and no partition leads the
    /// tree's keys: what the reads seek by until they seek by the sparse index. Null for a layout of no key, of a computed
    /// component or of a partition, whose reads prune by summaries alone until then.
    /// </summary>
    internal DatasetKey? Key { get; }

    /// <summary>
    /// The column a rollup bounds its buckets by, as a key of it alone: under a partition over a column, that column, a
    /// rollup of rank 1 holding one partition; otherwise the layout key's, with no buckets. Null when the dataset has
    /// neither, and so no rollup.
    /// </summary>
    internal DatasetKey? RollupKey { get; }

    /// <summary>
    /// The columns every object's rows lie in the order of, nulls last, as the key's components order them
    /// (<see cref="LayoutPlan.Order"/>): <c>(Service, Bucket(Sequence), Sequence)</c> orders by the service then the
    /// sequence. Null when the key's first component orders no column, or the layout has no key.
    /// </summary>
    internal ColumnOrder? ObjectOrder { get; }

    /// <summary>
    /// The columns the tree's keys, the partition then the key's components, lie in the order of, and so the objects of a
    /// level and the rows across them (<see cref="LayoutPlan.Order"/>): the partition's column then the key's under a
    /// partition by a column, the key's columns under a partition by a function of its first. Null when the partition
    /// orders no column and leads the key.
    /// </summary>
    internal ColumnOrder? TreeOrder { get; }

    /// <summary>The partition the dataset's jobs cut their objects by, over the tree's keys; null when it declares none.</summary>
    internal ValueCut? Cut { get; }

    /// <summary>Every name a column of the dataset gave up, in the order they were given up.</summary>
    internal IReadOnlyList<RetiredColumn> Retired { get; }

    /// <summary>The indexes every writer builds at this version, as the header records them.</summary>
    internal ReadOnlyMemory<byte> PolicyBytes { get; }

    /// <summary>
    /// The indexes every writer builds into an object at this version, besides those of its own
    /// options: what <see cref="VortexDataset.IndexAsync"/> added.
    /// </summary>
    internal Indexes.WritePolicy IndexPolicy { get; }

    /// <summary>The columns <see cref="IndexPolicy"/> names, whose indexes no writer's budget refuses.</summary>
    internal IReadOnlySet<string> IndexedColumns { get; }

    /// <summary>
    /// The identifiers every writer indexes at this version (<see cref="DatasetOptions.Identifiers"/>), as the header
    /// records them: those the dataset was created with and those <see cref="VortexDataset.AddIdentifiersAsync"/> added.
    /// </summary>
    internal IReadOnlyList<string> Identifiers { get; }

    /// <summary>
    /// The keys of variant columns every job shreds at this version (<see cref="DatasetOptions.ShreddedPaths"/>), as the
    /// header records them, which <see cref="VortexDataset.SetShreddedPathsAsync"/> changes.
    /// </summary>
    internal IReadOnlyList<string> ShreddedPaths { get; }

    /// <summary>
    /// The schema a header names, <paramref name="previous"/> itself when the header names the same
    /// one: parsed once, and a record bound to it stays bound.
    /// </summary>
    internal static DatasetSchema Of(CommitHeader header, DatasetSchema? previous) =>
        previous is not null && previous.Bytes.Span.SequenceEqual(header.Schema.Span) && Same(previous.Retired, header.Retired)
            && previous.PolicyBytes.Span.SequenceEqual(header.WritePolicy.Span)
            && Same(previous.Identifiers, header.Identifiers) && Same(previous.ShreddedPaths, header.ShreddedPaths)
            && Equals(previous.Layout?.Layout, header.Layout)
            ? previous
            : new DatasetSchema(header.Schema, header.Retired, header.Layout, header.WritePolicy, header.Identifiers, header.ShreddedPaths);

    /// <summary>
    /// How an object of this dtype answers for these columns: null when it holds exactly them, the
    /// case of every object written since the schema last changed. Worked out once for each open
    /// file: the comparison walks every column of a schema it matches, and the mapping of an object
    /// of an earlier schema allocates.
    /// </summary>
    /// <exception cref="VortexSchemaException">The object's columns do not read as these.</exception>
    internal ObjectColumns? ColumnsOf(DType file, string objectKey)
    {
        DTypeArena arena = file.Arena;
        if (_mapped.TryGetValue(arena, out Mapped? known)
            && known.Index == file.NodeIndex
            && known.Generation == arena.Generation
            && string.Equals(known.Key, objectKey, StringComparison.Ordinal))
        {
            return known.Columns;
        }

        ObjectColumns? columns = file.GetHashCode() == _hash && file == DType ? null : ObjectColumns.Map(this, file, objectKey, strict: false);
        _mapped.AddOrUpdate(arena, new Mapped(file.NodeIndex, arena.Generation, objectKey, columns));
        return columns;
    }

    /// <summary>
    /// Whether the object <paramref name="entry"/> names holds exactly these columns, each in its place and of its type:
    /// what its synopses take to answer for them, which name its columns by their places and hold its values as it stores
    /// them. An object written before the schema last changed answers through its rows until a job rewrites it.
    /// </summary>
    /// <remarks>
    /// The bytes of its schema settle it for an object written since, as nearly all are: one serializer wrote both. Its
    /// types, some hundred of them in an arena the entry keeps, are then left alone.
    /// </remarks>
    /// <exception cref="VortexSchemaException">The object's columns do not read as these.</exception>
    internal bool Holds(ObjectEntry entry) =>
        entry.Contents is { } contents
        && (contents.Schema.AsSpan().SequenceEqual(FileSchema) || ColumnsOf(contents.SchemaType, entry.Key) is null);

    /// <summary>
    /// An object's <paramref name="summaries"/> with what its keys prove of its rows, its first key <paramref name="first"/>,
    /// which its tree key leads with, and its last <paramref name="last"/>, as the tree orders them (<see cref="Tree"/>): the
    /// partition's column, a column as it is, holding the one value they lead with; the key's first column, a column as it
    /// is, between their first values past the partition's. A column the summaries bound already keeps its bounds, a
    /// text's being bound by the keys alone; the bounds are the extremes when <paramref name="exact"/>.
    /// </summary>
    internal ObjectSummaries Bounded(ObjectSummaries summaries, ReadOnlySpan<byte> first, ReadOnlySpan<byte> last, bool exact)
    {
        if (Tree is not { } tree || Layout is not { } layout || first.IsEmpty)
        {
            return summaries;
        }

        List<ColumnSummary>? bounded = null;
        int position = 0;
        if (layout.Partition is { } partition)
        {
            int length = tree.PrefixLength(first, 1);
            int lastLength = last.IsEmpty ? 0 : tree.PrefixLength(last, 1);
            if (length < 0 || lastLength < 0)
            {
                return summaries;
            }

            if (partition.IsColumn)
            {
                FilterLiteral value = RowEncoder.ReadFirstValue(first, tree.TypeAt(0));
                Bound(ref bounded, summaries, partition.Value.SourcePath, value, value, exact);
            }

            first = first[length..];
            last = last.IsEmpty ? last : last[lastLength..];
            position = 1;
        }

        if (layout.Components is [{ IsColumn: true } leading, ..] && !last.IsEmpty && position < tree.Count)
        {
            FilterLiteral low = RowEncoder.ReadFirstValue(first, tree.TypeAt(position));
            FilterLiteral high = RowEncoder.ReadFirstValue(last, tree.TypeAt(position));
            Bound(ref bounded, summaries, leading.Value.SourcePath, low, high, exact);
        }

        return bounded is null ? summaries : ObjectSummaries.From(bounded);

        static void Bound(ref List<ColumnSummary>? bounded, ObjectSummaries summaries, string path, FilterLiteral low, FilterLiteral high, bool exact)
        {
            if (low.Kind == FilterLiteralKind.Null || high.Kind == FilterLiteralKind.Null
                || (summaries.TryGet(path, out ColumnSummary held) && held.HasMin && held.HasMax))
            {
                return;
            }

            bounded ??= [.. summaries.Columns];
            ColumnSummary keyed = new ColumnSummary(path, low, true, high, true, exact, 0, true);
            int at = bounded.Count - 1;
            while (at >= 0 && !string.Equals(bounded[at].Path, path, StringComparison.Ordinal))
            {
                at--;
            }

            if (at < 0)
            {
                bounded.Add(keyed);
            }
            else if (!bounded[at].HasMin || !bounded[at].HasMax)
            {
                bounded[at] = keyed;
            }
        }
    }

    /// <summary>What <see cref="ColumnsOf"/> found for one file's dtype, at its place in its arena.</summary>
    private sealed record Mapped(int Index, int Generation, string Key, ObjectColumns? Columns);

    /// <summary>
    /// The current name of the column an object holds under <paramref name="name"/>: the name
    /// itself, or the one a rename moved it to; null when the column was dropped or never was.
    /// </summary>
    internal string? CurrentOf(string name) =>
        DType.IndexOfField(name) >= 0 ? name : _renamed.GetValueOrDefault(name);

    /// <summary>Whether a column of the dataset once had this name and gave it up.</summary>
    internal bool IsRetired(string name) => _retired.Contains(name);

    /// <summary>
    /// The names retired once the schema becomes <paramref name="next"/>, a new name mapped to the
    /// old one in <paramref name="renamed"/>, having checked that every object written under this
    /// schema reads as the next.
    /// </summary>
    /// <remarks>
    /// A column is kept under its name or a new one, and its type may widen a number within its kind
    /// or become nullable, which every value it holds survives. A new column is nullable, since the
    /// objects written before it hold no value for it, and takes a name no column ever had. A column
    /// the layout reads partitions and orders every object, and keeps its name and its type.
    /// </remarks>
    /// <exception cref="ArgumentException">The next schema is not one this one's objects read as, with the reason.</exception>
    internal IReadOnlyList<RetiredColumn> Evolve(DType next, IReadOnlyDictionary<string, string>? renamed)
    {
        if (next.Kind != DTypeKind.Struct)
        {
            throw new ArgumentException("A dataset's schema is a struct of columns.", nameof(next));
        }

        Dictionary<string, string> from = new Dictionary<string, string>(StringComparer.Ordinal);
        HashSet<string> movedAway = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string newName, string oldName) in renamed ?? new Dictionary<string, string>())
        {
            if (DType.IndexOfField(oldName) < 0)
            {
                throw new ArgumentException($"'{oldName}' is renamed, and the dataset has no column of that name.", nameof(renamed));
            }

            if (next.IndexOfField(newName) < 0)
            {
                throw new ArgumentException($"'{oldName}' is renamed to '{newName}', which the new schema does not hold.", nameof(renamed));
            }

            if (string.Equals(newName, oldName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!movedAway.Add(oldName))
            {
                throw new ArgumentException($"'{oldName}' is renamed twice.", nameof(renamed));
            }

            from[newName] = oldName;
        }

        HashSet<string> kept = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < next.FieldCount; i++)
        {
            string name = next.GetFieldName(i);
            DType type = next.GetField(i);
            string? old = from.GetValueOrDefault(name) ?? (DType.IndexOfField(name) >= 0 && !movedAway.Contains(name) ? name : null);
            if (old is null || !string.Equals(old, name, StringComparison.Ordinal))
            {
                // A name taken for a new column, or by a rename, is one no column holds or held.
                if (DType.IndexOfField(name) >= 0)
                {
                    throw new ArgumentException(
                        $"'{name}' is a column already, which the new schema renames away; a name moves to another " +
                        "column only once no object can hold it, which is never.",
                        nameof(next));
                }

                if (IsRetired(name))
                {
                    throw new ArgumentException(
                        $"'{name}' was a column of this dataset. A name is never used again, so that the objects " +
                        "written with it cannot lend their values to another column: choose another name.",
                        nameof(next));
                }
            }

            if (old is null)
            {
                if (type.Nullability != Nullability.Nullable)
                {
                    throw new ArgumentException(
                        $"'{name}' is new, and the objects written before it hold no value for it, which they read " +
                        "as null: it must be nullable.",
                        nameof(next));
                }

                continue;
            }

            kept.Add(old);
            DType was = DType.GetField(DType.IndexOfField(old));
            if (IsKeyed(old))
            {
                if (!string.Equals(old, name, StringComparison.Ordinal) || was != type)
                {
                    throw new ArgumentException(
                        $"'{old}' is read by the dataset's layout, which partitions and orders every object: it keeps its name and its type.",
                        nameof(next));
                }
            }
            else if (ObjectColumns.ChangeOf(was, type) is null)
            {
                throw new ArgumentException(
                    $"'{old}' is {was} and cannot become {type}: a column's type changes only by widening a number " +
                    "within its kind, or by becoming nullable, which every value it holds survives.",
                    nameof(next));
            }
        }

        List<RetiredColumn> retired = [.. Retired];
        for (int i = 0; i < DType.FieldCount; i++)
        {
            string name = DType.GetFieldName(i);
            if (kept.Contains(name))
            {
                continue;
            }

            if (IsKeyed(name))
            {
                throw new ArgumentException($"'{name}' is read by the dataset's layout, which partitions and orders every object: it cannot be dropped.", nameof(next));
            }

            Retire(retired, name, string.Empty);
        }

        foreach ((string newName, string oldName) in from)
        {
            Retire(retired, oldName, newName);
        }

        return retired;
    }

    /// <summary>Whether a top-level column is the source of the layout's partition or of a component of its key.</summary>
    internal bool IsKeyed(string column) => Layout?.Reads(column) == true;

    /// <summary>Retires a name, the column's earlier names following it to its new name or out of the schema.</summary>
    private static void Retire(List<RetiredColumn> retired, string name, string current)
    {
        for (int i = 0; i < retired.Count; i++)
        {
            if (string.Equals(retired[i].Current, name, StringComparison.Ordinal))
            {
                retired[i] = retired[i] with { Current = current };
            }
        }

        retired.Add(new RetiredColumn(name, current));
    }

    private static bool Same<T>(IReadOnlyList<T> left, IReadOnlyList<T> right)
        where T : IEquatable<T>
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int i = 0; i < left.Count; i++)
        {
            if (!left[i].Equals(right[i]))
            {
                return false;
            }
        }

        return true;
    }
}
