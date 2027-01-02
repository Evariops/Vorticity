using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Arrays;
using Vorticity.Arrays.Decoders.Canonical;
using Vorticity.Buffers;
using Vorticity.Execution;
using Vorticity.Expressions;
using Vorticity.Indexes;
using Vorticity.Layouts;
using Vorticity.Types;
using Vorticity.Types.Serialization;

namespace Vorticity.Writing;

/// <summary>
/// What binds an index fragment to the version of the file it indexes. <c>Hash</c> is the XXH3-128
/// of the file's bytes when the indexer happens to know it; no reader computes it.
/// </summary>
internal sealed record FragmentBinding(long Length, Guid? Identity, string? Token, UInt128? Hash, IReadOnlyList<string> Encodings);

/// <summary>
/// Builds the indexes of one file and the directory that lists them. A kind that cannot be built is
/// reported abandoned with its reason rather than skipped or thrown: an index is a hint whose
/// absence costs no correctness, and a caller who asked for one reads what happened to it.
/// </summary>
internal sealed class IndexWriter : IDisposable
{
    // Whom the arenas the indexes slice keys and variant rows into are counted for: the writer's or the indexer's work.
    private readonly MemoryAccount _account;
    private readonly WritePolicy _policy;
    private readonly bool _isTabular;
    private readonly int _budgetPerMille;
    private readonly string[] _paths;

    // The type each shredded key's slot reads its class as; default for another slot.
    private readonly DType[] _pathTypes;
    private readonly IndexSpec[] _columns;
    private readonly List<IndexBuilder>[] _builders;
    private readonly string?[] _refusals;
    private readonly long[] _columnBytes;
    private readonly int _fieldCount;
    private readonly IKeyEncoder? _keyEncoder;

    /// <summary>For a composite key's slot, the columns it encodes in key order, each a field-index path.</summary>
    private readonly int[][]?[] _keyFields;

    /// <summary>For a composite key's slot, the key columns as the encoder sees them.</summary>
    private readonly VortexSchema?[] _keySchemas;

    /// <summary>
    /// For a nested column's slot, its field-index path from the root; <see langword="null"/> when
    /// the policy names no nested column, which is every default write.
    /// </summary>
    private readonly int[]?[]? _nested;

    /// <summary>
    /// For a path's slot, the variant column it reads and the path read in one class; null when no
    /// variant column shreds a key, which is every write but a job's.
    /// </summary>
    private readonly (int Field, Compute.VariantFieldExpr Path)?[]? _variants;

    /// <summary>
    /// For each variant column whose shredded keys feed builders, those keys, read together as the column is fed; null when
    /// no key feeds one. Grouped again whenever a builder joins a key's slot (<see cref="GroupVariants"/>).
    /// </summary>
    private VariantFeed?[]? _variantFeeds;
    private CanonicalArena? _keySlices;
    private DTypeArena? _maskTypes;
    private bool _firstBlockClosed;

    /// <summary>
    /// The share of a column's written bytes, in parts per thousand, a Bloom filter may take before
    /// `Auto` gives it up.
    /// </summary>
    internal const int AutoBloomShare = 20;
    private readonly List<IndexEntry> _entries = [];
    private readonly List<IndexWriteReport> _reports = [];

    // Created on the first payload, so a policy of payload-free kinds never makes one.
    private ScanContext? _payloads;
    private DTypeArena? _payloadTypes;
    private long _payloadBytes;

    /// <summary>The builders holding queued payloads, and how many.</summary>
    private readonly PendingLedger _ledger = new PendingLedger();

    // The living bytes while a flush places payloads, or -1 when unknown: summed at the flush's
    // first verdict, then moved by each payload placed, since no builder takes in data while a
    // flush writes. Forgotten when the flush ends and whenever a builder may be given up.
    private long _living = -1;

    /// <summary>
    /// The budget is a share per mille of the data bytes. Rows per block is 0 when the caller's
    /// batches are the blocks, and a row span past <c>wideRowsAbove</c> writes rows at 64 bits. The
    /// hashed postings of a column or a path <paramref name="taps"/> gives a tap for hand their hashes
    /// there and write nothing.
    /// </summary>
    internal IndexWriter(
        MemoryAccount account, WritePolicy policy, DType schema, bool isTabular, int fieldCount, int budgetPerMille = 100, int blockRows = 0,
        IKeyEncoder? keyEncoder = null, string? scratchDirectory = null, long scratchMemoryBytes = DefaultScratchMemoryBytes,
        long wideRowsAbove = uint.MaxValue, bool sealScratch = false,
        IReadOnlyList<(int Field, string Key, Types.Variants.PathClass Class)>? variantKeys = null,
        Func<string, IHashTap?>? taps = null, long hashedUnitBytes = 0)
    {
        _account = account;
        _policy = policy;
        _isTabular = isTabular;
        _budgetPerMille = budgetPerMille;
        _fieldCount = fieldCount;
        _keyEncoder = keyEncoder;

        // A composite key is one more column after the real ones, a nested column one more after the
        // keys, and a shredded key read in one class one more after those, so every loop over the
        // builders serves them with no second path; only the feed differs. An override naming nothing
        // in the schema takes a slot too, so the report says so.
        List<string>? nested = Unmatched(policy, schema, isTabular);
        int keys = policy.Keys.Count;
        int paths = isTabular ? variantKeys?.Count ?? 0 : 0;
        int total = fieldCount + keys + (nested?.Count ?? 0) + paths;
        _paths = new string[total];
        _pathTypes = new DType[total];
        _columns = new IndexSpec[total];
        _builders = new List<IndexBuilder>[total];
        _refusals = new string?[total];
        _columnBytes = new long[total];
        _keyFields = new int[][]?[total];
        _keySchemas = new VortexSchema?[total];
        for (int n = 0; n < (nested?.Count ?? 0); n++)
        {
            int slot = fieldCount + keys + n;
            string path = nested![n];
            IndexSpec column = policy.Of(path);
            _paths[slot] = path;
            _columns[slot] = column;
            _builders[slot] = [];
            if (!TryResolve(schema, isTabular, path, out int[] chain, out DType leaf, out string? missing))
            {
                _refusals[slot] = missing;
                continue;
            }

            (_nested ??= new int[]?[total])[slot] = chain;
            _refusals[slot] = column.Kind == IndexPolicyKind.Auto
                ? "Auto chooses among the top-level columns; a nested column is indexed when its override names a kind"
                : Explicit(column, leaf, _builders[slot], taps?.Invoke(path), hashedUnitBytes, blockRows);
        }

        // Each shredded key in its class is a column of its own, under the policy that names it, as
        // Attributes['user'].AsString(), or else its variant column's: Auto's Bloom filter, an explicit
        // one, or hashed postings for an identifier. The other locating kinds read no path yet.
        DTypeArena? classTypes = null;
        for (int p = 0; p < paths; p++)
        {
            int slot = fieldCount + keys + (nested?.Count ?? 0) + p;
            (int field, string key, Types.Variants.PathClass @class) = variantKeys![p];
            string name = schema.GetFieldName(field);
            Compute.VariantFieldExpr path = new Compute.VariantFieldExpr(new ColumnFieldExpr(name), Compute.VariantFieldExpr.StepsOf(key), ReadOf(@class));
            IndexSpec column = policy.Columns.TryGetValue(path.Text, out IndexSpec own) ? own : policy.Of(name);
            DType dtype = ClassType(classTypes ??= new DTypeArena(), @class);
            _paths[slot] = path.Text;
            _pathTypes[slot] = dtype;
            _columns[slot] = column;
            _builders[slot] = [];
            (_variants ??= new (int, Compute.VariantFieldExpr)?[total])[slot] = (field, path);
            _refusals[slot] = column.Kind switch
            {
                IndexPolicyKind.None => null,
                IndexPolicyKind.Auto when BloomBuilder.Supports(dtype, out _) => AutoBloom(_builders[slot], blockRows),
                IndexPolicyKind.Auto => null,
                IndexPolicyKind.Bloom or IndexPolicyKind.HashedPostings => Explicit(column, dtype, _builders[slot], taps?.Invoke(path.Text), hashedUnitBytes, blockRows),
                _ => $"a path takes a Bloom filter or hashed postings, and {column.Kind} reads no path yet",
            };
        }

        for (int k = 0; k < keys; k++)
        {
            int field = fieldCount + k;
            CompositeKeyPolicy key = policy.Keys[k];
            _paths[field] = "(" + string.Join(", ", key.Paths) + ")";
            _columns[field] = key.Policy;
            _builders[field] = [];
            _refusals[field] = Composite(key, schema, isTabular, keyEncoder, out _keyFields[field], out _keySchemas[field]);
            if (_refusals[field] is null)
            {
                _builders[field].Add(new KeyIndexBuilder(
                    rows: true, new KeyLayout(KeyShape.Bytes, 0, default), utf8: false, key.Policy.SegmentEntries));
            }
        }

        for (int field = 0; field < fieldCount; field++)
        {
            _paths[field] = isTabular ? schema.GetFieldName(field) : string.Empty;
            IndexSpec column = policy.Of(_paths[field]);
            _columns[field] = column;
            DType dtype = isTabular ? schema.GetField(field) : schema;
            List<IndexBuilder> builders = [];
            _builders[field] = builders;
            string? reason = null;
            switch (column.Kind)
            {
                case IndexPolicyKind.Auto:
                    // Every cheap builder that applies starts at block 0; a dtype one does not apply
                    // to is not a candidate, and is not reported as refused. Sorted runs cost a sort
                    // per chunk and postings an intern per row, so neither is ever Auto's.
                    if (BloomBuilder.Supports(dtype, out _))
                    {
                        AutoBloom(builders, blockRows);
                    }

                    break;
                default:
                    reason = Explicit(column, dtype, builders, taps?.Invoke(_paths[field]), hashedUnitBytes, blockRows);
                    break;
            }

            _refusals[field] = reason;
        }

        // The locating builders share one scratch, made only when there is one such builder. Every
        // builder reports its queued payloads to the ledger, ranked in the order they go out.
        int order = 0;
        foreach (List<IndexBuilder> builders in _builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                builder.Ledger = _ledger;
                builder.Order = order++;
                if (builder is KeyIndexBuilder locating)
                {
                    _scratch ??= new RunScratch(scratchMemoryBytes, scratchDirectory, sealScratch);
                    locating.Scratch = _scratch;
                    locating.BlockRows = blockRows;
                    locating.WideRowsAbove = wideRowsAbove;
                }
            }
        }

        GroupVariants();
    }

    private readonly RunScratch? _scratch;

    /// <summary>The bytes the indexes' runs went to disk with, past what their scratch's memory held.</summary>
    internal long ScratchBytes => _scratch?.FileBytes ?? 0;

    /// <summary>The default memory the chunk runs may hold before they move to a file.</summary>
    internal const long DefaultScratchMemoryBytes = 64L << 20;

    /// <summary>The builder a policy names for a column, or why there is none.</summary>
    /// <summary>Why an index of <paramref name="column"/> cannot be built on a column of <paramref name="dtype"/>, or null when it can.</summary>
    /// <param name="column">The index asked for.</param>
    /// <param name="dtype">The column's dtype.</param>
    internal static string? Refusal(IndexSpec column, DType dtype)
    {
        string? reason = null;
        bool supported = column.Kind switch
        {
            IndexPolicyKind.Bloom => BloomBuilder.Supports(dtype, out reason),
            IndexPolicyKind.NgramBloom or IndexPolicyKind.NgramPostings or IndexPolicyKind.TokenPostings => BloomBuilder.Supports(dtype, trigrams: true, out reason),
            IndexPolicyKind.Postings or IndexPolicyKind.SortedRuns or IndexPolicyKind.HashedPostings => KeyIndexBuilder.Supports(dtype, out _, out _, out reason),
            _ => true,
        };
        return supported ? null : reason;
    }

    private static string? Explicit(IndexSpec column, DType dtype, List<IndexBuilder> builders, IHashTap? tap, long hashedUnitBytes, int blockRows)
    {
        string? reason = null;
        switch (column.Kind)
        {
            case IndexPolicyKind.Bloom:
                if (BloomBuilder.Supports(dtype, out reason))
                {
                    builders.Add(new BloomBuilder(column));
                }

                break;
            case IndexPolicyKind.NgramBloom:
                if (BloomBuilder.Supports(dtype, trigrams: true, out reason))
                {
                    builders.Add(new BloomBuilder(column));
                }

                break;
            case IndexPolicyKind.NgramPostings:
                if (BloomBuilder.Supports(dtype, trigrams: true, out reason))
                {
                    builders.Add(KeyIndexBuilder.ForTrigrams(column.CaseInsensitive, column.SegmentEntries));
                }

                break;
            case IndexPolicyKind.TokenPostings:
                if (BloomBuilder.Supports(dtype, trigrams: true, out reason))
                {
                    builders.Add(KeyIndexBuilder.ForTokens(column.CaseInsensitive, column.SegmentEntries));
                }

                break;
            case IndexPolicyKind.Postings or IndexPolicyKind.SortedRuns:
                if (KeyIndexBuilder.Supports(dtype, out KeyLayout layout, out bool utf8, out reason))
                {
                    builders.Add(new KeyIndexBuilder(
                        column.Kind == IndexPolicyKind.SortedRuns, layout, utf8, column.SegmentEntries));
                }

                break;
            case IndexPolicyKind.HashedPostings:
                if (KeyIndexBuilder.Supports(dtype, out KeyLayout values, out _, out reason))
                {
                    builders.Add(KeyIndexBuilder.ForHashes(
                        values, column.SegmentEntries, tap, KeyRunOptions.HashedUnitBlocks(values.Width, hashedUnitBytes, blockRows)));
                }

                break;
            default:
                break;
        }

        return reason;
    }

    /// <summary>Whether <paramref name="path"/> names a first-level key of a variant column of <paramref name="schema"/>, read in one class.</summary>
    private static bool IsVariantKey(DType schema, string path) =>
        path.Contains('[', StringComparison.Ordinal)
        && Expressions.ExprText.LastPath(path) is ([string column], [{ Key: not null }], not null)
        && schema.IndexOfField(column) is int field and >= 0
        && schema.GetField(field).Kind == DTypeKind.Variant;

    /// <summary>
    /// The override paths that are not a top-level column, in ordinal order so that one policy
    /// always lays its slots out the same way; null when there is none.
    /// </summary>
    private static List<string>? Unmatched(WritePolicy policy, DType schema, bool isTabular)
    {
        List<string>? unmatched = null;
        foreach (string path in policy.Columns.Keys)
        {
            // A key of a variant column read in one class, Attributes['user'].AsString(), is the slot
            // of that key when the file shreds it, and no slot of its own when it does not.
            bool column = isTabular ? schema.IndexOfField(path) >= 0 || IsVariantKey(schema, path) : path.Length == 0;
            if (!column)
            {
                (unmatched ??= []).Add(path);
            }
        }

        unmatched?.Sort(StringComparer.Ordinal);
        return unmatched;
    }

    /// <summary>
    /// A column path as field indices from the root, through structs and the extensions around
    /// them, and the dtype it ends on; or why it names nothing. The path is <c>.</c>-separated, as
    /// the scan spells it.
    /// </summary>
    internal static bool TryResolve(
        DType schema, bool isTabular, string path, out int[] chain, out DType leaf, out string? reason)
    {
        leaf = schema;
        if (!isTabular)
        {
            chain = [];
            reason = $"'{path}' names no column: the file's root is its only column";
            return false;
        }

        // A top-level name that holds a dot is that column, as the scan reads it.
        int top = schema.IndexOfField(path);
        if (top >= 0)
        {
            chain = [top];
            leaf = schema.GetField(top);
            reason = null;
            return true;
        }

        string[] names = path.Split('.');
        chain = new int[names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            while (leaf.Kind == DTypeKind.Extension)
            {
                leaf = leaf.StorageType;
            }

            int field = leaf.Kind == DTypeKind.Struct ? leaf.IndexOfField(names[i]) : -1;
            if (field < 0)
            {
                reason = $"'{path}' names no column of the schema";
                return false;
            }

            chain[i] = field;
            leaf = leaf.GetField(field);
        }

        reason = null;
        return true;
    }

    /// <summary>
    /// Whether a policy can ask for anything at all: a default of <see cref="IndexPolicyKind.None"/>
    /// with no override is the one that cannot, and the writer then builds no index writer.
    /// </summary>
    internal static bool Asks(WritePolicy policy) =>
        policy.Default.Kind != IndexPolicyKind.None || policy.Columns.Count > 0 || policy.Keys.Count > 0;

    /// <summary>Why a composite key cannot be built, or null; and the columns it encodes, as field-index paths and as a schema.</summary>
    private static string? Composite(
        CompositeKeyPolicy key, DType schema, bool isTabular, IKeyEncoder? encoder, out int[][]? fields, out VortexSchema? columns)
    {
        fields = null;
        columns = null;
        if (!isTabular)
        {
            return "a composite key needs a file whose root is a struct of columns";
        }

        if (encoder is null)
        {
            return "no key encoder: declare the key with IndexPolicy.ForKey(columns, kind, encoder), e.g. with the RowKeyEncoder of Vorticity.RowEncoding";
        }

        int[][] resolved = new int[key.Paths.Count][];
        VortexField[] named = new VortexField[resolved.Length];
        for (int i = 0; i < resolved.Length; i++)
        {
            if (!TryResolve(schema, isTabular, key.Paths[i], out resolved[i], out DType leaf, out string? reason))
            {
                return reason;
            }

            named[i] = new VortexField(key.Paths[i], VortexTypes.FromDType(leaf));
        }

        fields = resolved;
        columns = VortexSchema.Create(named);
        return null;
    }

    /// <summary>
    /// Feeds every composite key the same rows: the key columns cut to the range -- records, not
    /// bytes -- encoded together, and every row whose tuple holds a null left out.
    /// </summary>
    internal void AccumulateKeys(CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int start, int count)
    {
        for (int field = _fieldCount; field < _builders.Length; field++)
        {
            if (_keyFields[field] is not { } fields
                || _builders[field].Count == 0 || _builders[field][0] is not KeyIndexBuilder builder)
            {
                continue;
            }

            if (builder.Abandoned is not null || count <= 0)
            {
                builder.Skip(count);
                continue;
            }

            CanonicalArena slices = _keySlices ??= new CanonicalArena(64, _account);
            slices.Reset();

            // Rented for the batch, as a nested column's are: two arrays a key and a batch were made new.
            Block<int> rentedColumns = Buffers.Blocks.Rent<int>(fields.Length);
            Block<bool> rentedInclude = Buffers.Blocks.Rent<bool>(count);
            try
            {
                Span<int> columns = rentedColumns;
                Span<bool> include = rentedInclude;
                include.Fill(true);
                bool masked = true;
                for (int c = 0; c < fields.Length; c++)
                {
                    int leaf = Descend(arena, fieldNodes, fields[c], start, include, ref masked);
                    if (leaf < 0)
                    {
                        builder.Abandon($"a batch has no column at '{_paths[field]}''s path");
                        builder.Skip(count);
                        break;
                    }

                    columns[c] = Layouts.CanonicalSlice.SliceAcross(arena, slices, leaf, start, count);
                    ValidityMask validity = ValidityMask.From(slices, slices.GetNode(columns[c]).Validity);
                    if (validity.AllValid)
                    {
                        continue;
                    }

                    for (int row = 0; row < count; row++)
                    {
                        include[row] &= validity.IsValid(row);
                    }
                }

                if (builder.Abandoned is not null)
                {
                    continue;
                }

                try
                {
                    using IEncodedKeys keys = _keyEncoder!.Encode(new BatchView(slices, columns, _keySchemas[field]!));
                    builder.AccumulateEncoded(keys, include);
                }
                catch (Exception e) when (e is VortexUnsupportedException or ArgumentException)
                {
                    builder.Abandon($"the key encoder refused the key: {e.Message}");
                    builder.Skip(count);
                }
            }
            finally
            {
                Buffers.Blocks.Return(rentedColumns);
                Buffers.Blocks.Return(rentedInclude);
            }
        }
    }

    /// <summary>
    /// Feeds every nested column its rows: its node, reached from its top-level column, as it
    /// stands when no parent is null, and otherwise re-published over the range with the parents'
    /// nulls folded into its validity -- so a builder reads a nested column as it reads any other.
    /// </summary>
    internal void AccumulateNested(CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int start, int count)
    {
        if (_nested is not { } nested || count <= 0)
        {
            return;
        }

        for (int field = 0; field < nested.Length; field++)
        {
            if (nested[field] is not { } chain || _builders[field].Count == 0)
            {
                continue;
            }

            Block<bool> include = Buffers.Blocks.Rent<bool>(count);
            try
            {
                bool masked = false;
                int leaf = Descend(arena, fieldNodes, chain, start, include, ref masked);
                if (leaf < 0)
                {
                    foreach (IndexBuilder builder in _builders[field])
                    {
                        builder.Abandon($"a batch has no column at '{_paths[field]}'");
                    }

                    continue;
                }

                CanonicalArena source = arena;
                int from = start;
                if (masked)
                {
                    source = _keySlices ??= new CanonicalArena(64, _account);
                    leaf = Masked(arena, leaf, start, include);
                    from = 0;
                }

                foreach (IndexBuilder builder in _builders[field])
                {
                    builder.Accumulate(source, leaf, from, count);
                }
            }
            finally
            {
                Buffers.Blocks.Return(include);
            }
        }
    }

    /// <summary>
    /// The node a field-index path ends on in a batch, with the rows its parents null out cleared
    /// in <paramref name="include"/>; -1 when the batch does not have the path. The first parent
    /// with a null fills <c>include</c> and sets <c>masked</c>, which says whether it holds
    /// anything yet.
    /// </summary>
    private static int Descend(
        CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int[] chain, int start, Span<bool> include, ref bool masked)
    {
        int node = fieldNodes[chain[0]];
        for (int d = 1; d < chain.Length; d++)
        {
            CanonicalNode parent = arena.GetNode(node);
            Exclude(arena, parent.Validity, start, include, ref masked);
            while (parent.Kind == CanonicalKind.Extension)
            {
                parent = arena.GetNode(parent.StorageIndex);
                Exclude(arena, parent.Validity, start, include, ref masked);
            }

            if (parent.Kind != CanonicalKind.Struct || chain[d] >= parent.FieldCount)
            {
                return -1;
            }

            node = parent.GetFieldIndex(chain[d]);
        }

        return node;
    }

    private static void Exclude(CanonicalArena arena, Validity validity, int start, Span<bool> include, ref bool masked)
    {
        ValidityMask mask = ValidityMask.From(arena, validity);
        if (mask.AllValid)
        {
            return;
        }

        if (!masked)
        {
            include.Fill(true);
            masked = true;
        }

        for (int row = 0; row < include.Length; row++)
        {
            include[row] &= mask.IsValid(start + row);
        }
    }

    /// <summary>
    /// Rows <c>[start, start + include.Length)</c> of <paramref name="leaf"/>, in the scratch arena,
    /// valid where the leaf is and <paramref name="include"/> says so.
    /// </summary>
    private int Masked(CanonicalArena arena, int leaf, int start, ReadOnlySpan<bool> include)
    {
        int count = include.Length;
        CanonicalArena slices = _keySlices!;
        slices.Reset();
        int sliced = Layouts.CanonicalSlice.SliceAcross(arena, slices, leaf, start, count);
        CanonicalNode outer = slices.GetNode(sliced);
        CanonicalNode node = outer;
        while (node.Kind == CanonicalKind.Extension)
        {
            node = slices.GetNode(node.StorageIndex);
        }

        ValidityMask own = ValidityMask.From(slices, node.Validity);
        ValidityMask wrapper = ValidityMask.From(slices, outer.Validity);
        Buffers.VortexBuffer bits = slices.Allocate(Math.Max((count + 7) / 8, 1), 1, out Span<byte> raw);
        raw.Clear();
        for (int row = 0; row < count; row++)
        {
            if (include[row] && own.IsValid(row) && wrapper.IsValid(row))
            {
                raw[row >> 3] |= (byte)(1 << (row & 7));
            }
        }

        DTypeArena types = _maskTypes ??= new DTypeArena();
        Validity validity = Validity.Bitmap(
            slices.AddBool(types.Bool(Nullability.NonNullable), count, Validity.NonNullable, bits, 0));
        DType dtype = node.DType;
        return node.Kind switch
        {
            CanonicalKind.Primitive => slices.AddPrimitive(dtype, count, validity, node.PType, node.Values),
            CanonicalKind.Decimal => slices.AddDecimal(
                dtype, count, validity, node.Storage, node.Precision, node.Scale, node.Values),
            CanonicalKind.Bool => slices.AddBool(dtype, count, validity, node.Bits, node.BitOffset),
            CanonicalKind.Constant => slices.AddConstant(dtype, count, validity, node.ConstantElement),
            CanonicalKind.VarBinView => MaskedViews(slices, node, dtype, count, validity),

            // A list under a null parent names no element: the same offsets and elements, under the
            // folded validity.
            CanonicalKind.ListView => slices.AddListView(
                dtype, count, validity, node.ElementsIndex, node.Offsets, node.OffsetPType, node.Sizes, node.SizePType),
            CanonicalKind.FixedSizeList => slices.AddFixedSizeList(
                dtype, count, validity, node.ElementsIndex, node.FixedSize),

            // No builder keys the other kinds, and each says so when it is fed one.
            _ => sliced,
        };
    }

    private static int MaskedViews(CanonicalArena slices, CanonicalNode node, DType dtype, int count, Validity validity)
    {
        Buffers.VortexBuffer[] data = new Buffers.VortexBuffer[node.DataBufferCount];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = node.GetDataBuffer(i);
        }

        return slices.AddVarBinView(dtype, count, validity, node.Views, data, padded: false, standsFor: node.Arena.StandsFor(node.Index));
    }

    // Both created by the call that fills them: a plain write allocates neither.
    private List<IndexEntry>? _prior;
    private ulong _previousEof;

    /// <summary>
    /// Continues an existing file's indexes: every builder starts at <paramref name="boundary"/>,
    /// and the old entries' runs that end at or before it are listed again beside the new ones. A
    /// run reaching past it covered rows the append writes again -- a re-opened chunk, a short last
    /// block -- and is dropped; a dictionary probe is recomputed from the chunks' schemes.
    /// The absorbed entries are the old ones whose tail of runs was read back to be merged into the
    /// append's run, and the writer disposes the scratch they lie in.
    /// </summary>
    internal void Continue(
        IReadOnlyList<IndexEntry> entries, int boundary, long row, long previousEof,
        List<AbsorbedEntry>? absorbed = null, RunScratch? absorbedScratch = null)
    {
        _previousEof = (ulong)previousEof;
        _adopted = absorbedScratch;
        Begin(boundary, row);

        foreach (IndexEntry entry in entries)
        {
            // The key index, the chunks and the variant paths describe the file as its writer cut it, which an
            // append changes, and the path directory counts rows the append does not parse.
            if (entry.Kind is IndexKinds.DictProbe or IndexKinds.KeyIndex or IndexKinds.SliceChunks or IndexKinds.Marks or IndexKinds.VariantPaths
                    or IndexKinds.VariantDirectory or IndexKinds.VariantBlocks
                || Kept(entry, boundary) is not { } kept)
            {
                continue;
            }

            // A tail read back is merged only by the builder that continues the entry -- same kind,
            // column and options. Without one, the runs stay listed.
            int count = 0;
            if (absorbed?.Find(a => Same(a.Entry, entry)) is { } tail && Continuing(entry) is { } builder)
            {
                builder.Absorbed = tail.Runs;
                builder.AbsorbedScratch = absorbedScratch;
                count = tail.Count;
            }

            (_prior ??= []).Add(kept);
            (_priorAbsorbed ??= []).Add(count);
        }
    }

    /// <summary>
    /// Numbers the first block and row this pass is about to be fed, so its runs say which blocks of
    /// the file they cover. Separate from <see cref="Continue"/> because indexing a block range
    /// wants only this half: <see cref="Continue"/> also drops every old run reaching past its
    /// boundary, which is right for a suffix and wrong for a range.
    /// </summary>
    internal void Begin(int firstBlock, long firstRow)
    {
        foreach (List<IndexBuilder> builders in _builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                builder.Start(firstBlock, firstRow);
            }
        }
    }

    /// <summary>The scratch an append handed over with the runs it read back.</summary>
    private RunScratch? _adopted;

    /// <summary>Per entry of <see cref="_prior"/>, how many of its last runs its builder merges.</summary>
    private List<int>? _priorAbsorbed;

    private static bool Same(IndexEntry a, IndexEntry b) =>
        a.Kind == b.Kind && SamePath(a.ColumnPath, b.ColumnPath) && SameKey(a, b) && a.Options.AsSpan().SequenceEqual(b.Options);

    /// <summary>The locating builder whose entry would continue <paramref name="old"/>, or null.</summary>
    private KeyIndexBuilder? Continuing(IndexEntry old)
    {
        for (int field = 0; field < _builders.Length; field++)
        {
            if (!SamePath(ColumnPath(field), old.ColumnPath))
            {
                continue;
            }

            foreach (IndexBuilder builder in _builders[field])
            {
                if (builder is KeyIndexBuilder keys && keys.Kind == old.Kind
                    && ExpectedOptions(field, keys).AsSpan().SequenceEqual(old.Options))
                {
                    return keys;
                }
            }
        }

        return null;
    }

    /// <summary>The options a locating entry of this slot is written with.</summary>
    private byte[] ExpectedOptions(int field, KeyIndexBuilder keys) =>
        KeyRunOptions.Entry(
            keys.SegmentEntries, keys.CaseInsensitive, KeyColumns(field),
            _keyFields[field] is null ? null : _keyEncoder!.Format);

    /// <summary>
    /// An old entry restricted to the runs that end by <paramref name="boundary"/>, or null. A
    /// filter tree is cut rather than dropped: its nodes over the rewritten blocks only say "maybe"
    /// more often, and the shorter range leaves those blocks to the append's own tree.
    /// </summary>
    private static IndexEntry? Kept(IndexEntry entry, int boundary)
    {
        bool bloom = IsBloom(entry.Kind);
        if (bloom && !BloomIndexOptions.TryParse(entry.Options, out _))
        {
            return null;
        }

        List<IndexRun> runs = [];
        foreach (IndexRun run in entry.Runs)
        {
            if (run.EndBlock <= (ulong)boundary)
            {
                runs.Add(run);
            }
            else if (bloom && run.FirstBlock < (ulong)boundary)
            {
                runs.Add(run with { BlockCount = checked((uint)((ulong)boundary - run.FirstBlock)) });
            }
        }

        return runs.Count == 0 ? null : entry with { Runs = runs };
    }

    private static bool IsBloom(string kind) => kind is IndexKinds.BloomSbbf or IndexKinds.BloomNgram3;

    private List<IndexEntry>? _preserved;

    /// <summary>
    /// For an index built after the fact: the old directory's entries, listed again unless a new
    /// entry indexes the same column with the same kind -- the new one covers every block and
    /// replaces it.
    /// The previous end of file is the old file's length when the new runs are appended to it, and
    /// 0 for a fragment.
    /// </summary>
    internal void Preserve(IReadOnlyList<IndexEntry> entries, long previousEof)
    {
        (_preserved ??= []).AddRange(entries);
        _previousEof = (ulong)previousEof;
    }

    /// <summary>The new entries with the old ones laid before them, entry by entry.</summary>
    private List<IndexEntry> Merged()
    {
        if (_preserved is { Count: > 0 } preserved)
        {
            List<IndexEntry> all = [.. _entries];
            foreach (IndexEntry old in preserved)
            {
                if (!_entries.Exists(e => e.Kind == old.Kind && SamePath(e.ColumnPath, old.ColumnPath) && SameKey(e, old)))
                {
                    all.Add(old);
                }
            }

            return all;
        }

        if (_prior is not { Count: > 0 } prior)
        {
            return _entries;
        }

        List<IndexEntry> merged = [.. _entries];
        for (int p = 0; p < prior.Count; p++)
        {
            IndexEntry old = prior[p];
            int match = merged.FindIndex(e => Continues(old, e));
            if (match < 0)
            {
                // No new entry, so nothing merged the runs read back: they stay listed.
                merged.Add(old);
                continue;
            }

            // The new entry's first run covers the tail its builder read back and merged.
            int absorbed = _priorAbsorbed?[p] ?? 0;
            if (absorbed > 0)
            {
                List<IndexRun> remaining = [.. old.Runs];
                remaining.RemoveRange(remaining.Count - absorbed, absorbed);
                old = old with { Runs = remaining };
            }

            IndexEntry current = merged[match];
            merged[match] = current with { Runs = [.. old.Runs, .. current.Runs] };
        }

        return merged;
    }

    private static bool SamePath(IReadOnlyList<uint> a, IReadOnlyList<uint> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (a[i] != b[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether a new entry continues an old one: same kind, column, block length and options. No
    /// entry's options hold anything that grows with the file, so the bytes decide.
    /// </summary>
    private static bool Continues(IndexEntry old, IndexEntry current) =>
        old.Kind == current.Kind
        && SamePath(old.ColumnPath, current.ColumnPath)
        && SameKey(old, current)
        && old.BlockLength == current.BlockLength
        && old.Options.AsSpan().SequenceEqual(current.Options);

    /// <summary>Whether two entries index the same key of a variant column in the same class, or both a whole column.</summary>
    internal static bool SameKey(IndexEntry a, IndexEntry b)
    {
        if (a.VariantClass != b.VariantClass || (a.VariantPath?.Count ?? 0) != (b.VariantPath?.Count ?? 0))
        {
            return false;
        }

        for (int i = 0; i < (a.VariantPath?.Count ?? 0); i++)
        {
            if (!string.Equals(a.VariantPath![i], b.VariantPath![i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether any column asked for anything: a file with no request carries no directory.</summary>
    internal bool Enabled
    {
        get
        {
            foreach (IndexSpec column in _columns)
            {
                if (column.Kind != IndexPolicyKind.None)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Whether the policy asks for no index and no column keeps a sheet: the writer holds this one only for what rides
    /// in the directory, the slices, and its ingest needs nothing of it.
    /// </summary>
    internal bool AsksNothing => !Asks(_policy) && !_keepsSheets;

    /// <summary>
    /// Whether an index may be given up for what its column or the file weighs: the policy asks for one. A column's sheet
    /// is weighed against nothing.
    /// </summary>
    internal bool WeighsColumns => Asks(_policy);

    /// <summary>Whether a column keeps a sheet (<see cref="AddSheets"/>).</summary>
    private bool _keepsSheets;

    /// <summary>Whether a column feeds a streaming builder, so the ingest has something to call.</summary>
    internal bool Streams
    {
        get
        {
            foreach (List<IndexBuilder> builders in _builders)
            {
                if (builders.Count > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Hands rows <paramref name="start"/> to <paramref name="start"/> + <paramref name="count"/> of column
    /// <paramref name="field"/> to its builders, and each key the column shreds, read in its slot's class, to that slot's.
    /// </summary>
    /// <param name="field">The column.</param>
    /// <param name="arena">The batch's arena.</param>
    /// <param name="nodeIndex">The column's node.</param>
    /// <param name="start">The first row.</param>
    /// <param name="count">The rows.</param>
    /// <param name="keys">
    /// Whether the keys the column shreds are fed too; false where they are fed apart, read once and written in groups
    /// (<see cref="ReadKeys"/>, <see cref="FeedKeys"/>).
    /// </param>
    /// <param name="counted">What the batch's counts read beside the column, the batch's own; null for a file that keeps no counts.</param>
    internal void Accumulate(int field, CanonicalArena arena, int nodeIndex, int start, int count, bool keys = true, CountedRows? counted = null)
    {
        foreach (IndexBuilder builder in _builders[field])
        {
            builder.Counted = counted;
            builder.Accumulate(arena, nodeIndex, start, count);
        }

        if (keys && _variantFeeds?[field] is { } feed && count > 0)
        {
            FeedVariant(feed, arena, nodeIndex, start, count, counted);
        }
    }

    /// <summary>
    /// The number of groups the keys variant column <paramref name="field"/> shreds are written in apart, each on a lane of the
    /// writer's (<see cref="FeedKeys"/>); 0 for a column whose keys are fed with it.
    /// </summary>
    internal int KeyGroups(int field) => _variantFeeds?[field]?.Groups ?? 0;

    /// <summary>Whether variant column <paramref name="field"/>, its keys fed apart, has nested paths whose builders are fed apart from its groups (<see cref="FeedNested"/>).</summary>
    internal bool FeedsNested(int field) => _variantFeeds?[field]?.Nested.Length > 0;

    /// <summary>
    /// The threads the keys of a variant column may be written on apart, the writer's lanes: its keys are dealt into as many
    /// groups, a key to each in turn, and none is split below two keys read together. A log's attributes shred hundreds of
    /// keys, whose columns and builders, fed on the one thread that ingests the column, held every block of a merge of log
    /// records at fourteen lanes: 9.7 s of its 13.8 (2026-11-16).
    /// </summary>
    internal int KeyLanes
    {
        get => _keyLanes;
        set
        {
            _keyLanes = value;
            foreach (VariantFeed? feed in _variantFeeds ?? [])
            {
                feed?.Split(value);
            }
        }
    }

    private int _keyLanes = 1;

    /// <summary>
    /// The first part of feeding the keys variant column <paramref name="field"/> shreds, where they are written in groups
    /// apart: on one thread, the batch's <paramref name="rows"/> read once for every key (<see cref="Compute.VariantFieldExpr.KeyReads.Read"/>),
    /// and the nested paths fed; where the rows cannot be read so, every key fed here. The groups follow
    /// (<see cref="FeedKeys"/>), then <see cref="KeyPass.End"/>.
    /// </summary>
    /// <param name="field">The variant column.</param>
    /// <param name="pass">The batch's pass over the column's keys (<see cref="NewKeyPass"/>).</param>
    /// <param name="arena">The batch's arena.</param>
    /// <param name="nodeIndex">The column's node.</param>
    /// <param name="rows">The batch's rows.</param>
    /// <param name="filled">The rows of the open block before the batch's.</param>
    /// <param name="blockRows">The rows of a block.</param>
    internal void ReadKeys(int field, KeyPass pass, CanonicalArena arena, int nodeIndex, int rows, int filled, int blockRows)
    {
        TakeKeys(field, pass, arena, nodeIndex, rows);
        VariantFeed feed = _variantFeeds![field]!;
        int keyed = feed.Slots.Length - feed.Nested.Length;
        FeedSlots(feed, pass.Nodes, pass.Rows, pass.Whole ? 0 : keyed, feed.Slots.Length, 1, rows, filled, blockRows);
    }

    /// <summary>
    /// <see cref="ReadKeys"/> without its feeding: the batch's rows of variant column <paramref name="field"/> read into
    /// <paramref name="pass"/> once for every key, or each key read whole when they cannot be, and each nested path read,
    /// touching no builder, so that it runs beside anything. The nested paths' builders are fed next
    /// (<see cref="FeedNested"/>), and each group's (<see cref="FeedGroup"/>), each on its own.
    /// </summary>
    /// <param name="field">The variant column.</param>
    /// <param name="pass">The batch's pass over the column's keys.</param>
    /// <param name="arena">The batch's arena.</param>
    /// <param name="nodeIndex">The column's node.</param>
    /// <param name="rows">The batch's rows.</param>
    /// <param name="taken">
    /// What a read of the batch's rows alone took of the column's shredding, when one did and every key is written from it
    /// (<see cref="TakenKeys"/>): the rows are then not read for the keys, whose columns each group writes from it.
    /// </param>
    internal void TakeKeys(int field, KeyPass pass, CanonicalArena arena, int nodeIndex, int rows, VariantShredder.Shredding? taken = null)
    {
        VariantFeed feed = _variantFeeds![field]!;
        CanonicalArena into = pass.Rows;
        int keyed = feed.Slots.Length - feed.Nested.Length;
        Compute.VariantFieldExpr.KeyReads reads = pass.Reads!;
        pass.Taken = taken is { Dropped: false } && TakenKeys(field, taken.Plan) is { Length: > 0 } ? taken : null;
        if (pass.Taken is not null && feed.Nested.Length == 0)
        {
            pass.Whole = false;
            return;
        }

        int variant = CanonicalSlice.SliceAcross(arena, into, nodeIndex, 0, rows);
        if (pass.Taken is not null)
        {
            pass.Whole = false;
        }
        else
        {
            pass.Whole = !reads.Read(into, variant);
            if (pass.Whole)
            {
                for (int i = 0; i < keyed; i++)
                {
                    pass.Nodes[i] = reads.Paths[i].Apply(into, variant);
                }
            }
        }

        for (int n = 0; n < feed.Nested.Length; n++)
        {
            pass.Nodes[keyed + n] = feed.Nested[n].Apply(into, variant);
        }
    }

    /// <summary>
    /// Whether feeding the keys variant column <paramref name="field"/> shreds reads the rows of a batch
    /// <paramref name="taken"/> holds the column's shredding of, rather than what <paramref name="taken"/> took
    /// (<see cref="TakeKeys"/>): its keys fed with the column, not apart (<paramref name="keysApart"/>), or a nested path,
    /// which is read from the rows, or a key the shredding does not type in the class it is read in, or dropped. False
    /// for a column that feeds no key.
    /// </summary>
    internal bool ReadsRows(int field, VariantShredder.Shredding taken, bool keysApart) =>
        _variantFeeds?[field] is { } feed
        && (!keysApart || feed.Groups == 0 || feed.Nested.Length > 0 || taken.Dropped || TakenKeys(field, taken.Plan).Length == 0);

    // By variant column, the key of the column's shredding each of its top-level keys is, once known: empty when one of
    // them is not a key the shredding types in the class it is read in.
    private int[]?[]? _takenKeys;

    /// <summary>
    /// For each top-level key variant column <paramref name="field"/> feeds, the key of <paramref name="plan"/>, the column's
    /// shredding, that it is, when each is one the shredding types in the class it is read in
    /// (<see cref="VariantShredder.Shredding.Reads"/>): their columns over a block are then written from what the block's
    /// read took. Empty otherwise.
    /// </summary>
    internal int[] TakenKeys(int field, Types.Variants.VariantShredding plan)
    {
        int[]?[] known = _takenKeys ??= new int[]?[_fieldCount];
        if (known[field] is { } made)
        {
            return made;
        }

        Compute.VariantFieldExpr[] paths = _variantFeeds![field]!.Reads?.Paths ?? [];
        int[] keys = new int[paths.Length];
        for (int i = 0; i < paths.Length; i++)
        {
            keys[i] = plan.Kind == Types.Variants.VariantShreddingKind.Object ? plan.IndexOf(System.Text.Encoding.UTF8.GetBytes(paths[i].Steps[0].Key!)) : -1;
            if (!VariantShredder.Shredding.Reads(plan, keys[i], paths[i].Read))
            {
                keys = [];
                break;
            }
        }

        // Made twice by two blocks' reads at once, the same both times.
        known[field] = keys;
        return keys;
    }

    /// <summary>Feeds the builders of the nested paths of variant column <paramref name="field"/> what <see cref="TakeKeys"/> read into <paramref name="pass"/>.</summary>
    internal void FeedNested(int field, KeyPass pass, int rows, int filled, int blockRows)
    {
        VariantFeed feed = _variantFeeds![field]!;
        FeedSlots(feed, pass.Nodes, pass.Rows, feed.Slots.Length - feed.Nested.Length, feed.Slots.Length, 1, rows, filled, blockRows);
    }

    /// <summary>
    /// <see cref="FeedKeys"/> after <see cref="TakeKeys"/>: group <paramref name="group"/>'s keys of variant column
    /// <paramref name="field"/> written from the read and their builders fed; where the rows were read key by key, each of
    /// the group's keys fed what was read of it. A builder is fed the same calls whichever item feeds it.
    /// </summary>
    internal void FeedGroup(int field, int group, KeyPass pass, int rows, int filled, int blockRows)
    {
        if (!pass.Whole)
        {
            FeedKeys(field, group, pass, rows, filled, blockRows);
            return;
        }

        VariantFeed feed = _variantFeeds![field]!;
        FeedSlots(feed, pass.Nodes, pass.Rows, group, feed.Slots.Length - feed.Nested.Length, feed.Groups, rows, filled, blockRows);
    }

    /// <summary>
    /// A pass over the keys variant column <paramref name="field"/> shreds, for one batch where they are fed apart
    /// (<see cref="ReadKeys"/>, <see cref="FeedKeys"/>, <see cref="KeyPass.End"/>): the batch's rows of the column sliced into an
    /// arena of the pass's own and read there once for every key, and the node each key and nested path was read into. Each
    /// batch in flight holds its own, kept from one batch to the next.
    /// </summary>
    internal KeyPass NewKeyPass(int field)
    {
        VariantFeed feed = _variantFeeds![field]!;
        return new KeyPass(new CanonicalArena(64, _account), feed.Reads?.Fork(), feed.Slots.Length);
    }

    /// <inheritdoc cref="NewKeyPass"/>
    internal sealed class KeyPass(CanonicalArena rows, Compute.VariantFieldExpr.KeyReads? reads, int slots) : IDisposable
    {
        /// <summary>Where the batch's rows of the column are sliced, and each key read whole into when they cannot be read once.</summary>
        internal CanonicalArena Rows { get; } = rows;

        /// <summary>The batch's read of the top-level keys, its notes held until <see cref="End"/>.</summary>
        internal Compute.VariantFieldExpr.KeyReads? Reads { get; } = reads;

        /// <summary>For each key, the node its values were read into.</summary>
        internal int[] Nodes { get; } = new int[slots];

        /// <summary>Whether the batch's rows could not be read once for every key, and <see cref="ReadKeys"/> fed them all.</summary>
        internal bool Whole { get; set; }

        /// <summary>What a read of the batch's rows alone took of the column's shredding, which the keys' columns are written from; null when they are read from the rows.</summary>
        internal VariantShredder.Shredding? Taken { get; set; }

        /// <summary>
        /// Ends the batch's pass: the read given back, the rows let go, the arena's blocks kept for the next batch, or
        /// given back when not <paramref name="keepsBlocks"/> (<see cref="VortexFileWriter.KeepsBlocks"/>).
        /// </summary>
        internal void End(bool keepsBlocks = true)
        {
            Taken = null;
            Reads?.Release();
            if (keepsBlocks)
            {
                Rows.ResetKeepingBlocks();
            }
            else
            {
                Rows.Reset();
            }
        }

        public void Dispose()
        {
            Reads?.Release();
            Rows.Reset();
        }
    }

    /// <summary>
    /// Writes group <paramref name="group"/>'s keys of variant column <paramref name="field"/> from the rows
    /// <see cref="ReadKeys"/> read, each into the group's own arena, and feeds their builders block by block: the groups of a
    /// column at once, each on its own thread, since no builder of a key reads another's.
    /// </summary>
    /// <param name="field">The variant column.</param>
    /// <param name="group">The group.</param>
    /// <param name="pass">The batch's pass over the column's keys, which <see cref="ReadKeys"/> read.</param>
    /// <param name="rows">The batch's rows.</param>
    /// <param name="filled">The rows of the open block before the batch's.</param>
    /// <param name="blockRows">The rows of a block.</param>
    /// <param name="keepsBlocks">
    /// Whether the group's arena keeps its blocks for the next batch, or gives them back: what the writer of a work short
    /// of room asks (<see cref="VortexFileWriter.KeepsBlocks"/>).
    /// </param>
    internal void FeedKeys(int field, int group, KeyPass pass, int rows, int filled, int blockRows, bool keepsBlocks = true)
    {
        VariantFeed feed = _variantFeeds![field]!;
        if (pass.Whole)
        {
            return;
        }

        int keyed = feed.Slots.Length - feed.Nested.Length;
        CanonicalArena into = feed.GroupRows(group);
        try
        {
            // From what the block's read took of each key, when it did, and from the notes of a read of the rows otherwise.
            VortexBuffer absent = default;
            int[]? takenKeys = pass.Taken is { } block ? TakenKeys(field, block.Plan) : null;
            for (int i = group; i < keyed; i += feed.Groups)
            {
                pass.Nodes[i] = takenKeys is null
                    ? pass.Reads!.Write(into, i, ref absent)
                    : pass.Taken!.KeyColumn(into, takenKeys[i], pass.Reads!.Paths[i].Read, rows, ref absent);
            }

            FeedSlots(feed, pass.Nodes, into, group, keyed, feed.Groups, rows, filled, blockRows);
        }
        finally
        {
            // Its blocks kept for the group's keys of the next batch, which take the same sizes: given back and rented again,
            // through the jobs' budget each way, from every lane at once, they took a sixth of a merge of log records at
            // fourteen lanes (2026-11-16). Given back all the same while the work the writer is part of does not hold what
            // the writer holds: kept, the groups' blocks were 41 MB of a consolidation's writer at its peak (2026-11-21).
            if (keepsBlocks)
            {
                into.ResetKeepingBlocks();
            }
            else
            {
                into.Reset();
            }
        }
    }

    /// <summary>
    /// Feeds the builders of the slots <paramref name="first"/>, <paramref name="first"/> + <paramref name="step"/>, and so on
    /// below <paramref name="end"/> of <paramref name="feed"/> their columns, the nodes <paramref name="nodes"/> names in
    /// <paramref name="arena"/>, over the batch's <paramref name="rows"/>, block by block, closing each block as it fills;
    /// <paramref name="filled"/> rows of the open block came before the batch's.
    /// </summary>
    private void FeedSlots(VariantFeed feed, int[] nodes, CanonicalArena arena, int first, int end, int step, int rows, int filled, int blockRows)
    {
        for (int offset = 0; offset < rows;)
        {
            int take = Math.Min(blockRows - filled, rows - offset);
            for (int k = first; k < end; k += step)
            {
                foreach (IndexBuilder builder in _builders[feed.Slots[k]])
                {
                    builder.Accumulate(arena, nodes[k], offset, take);
                }
            }

            offset += take;
            filled += take;
            if (filled == blockRows)
            {
                for (int k = first; k < end; k += step)
                {
                    foreach (IndexBuilder builder in _builders[feed.Slots[k]])
                    {
                        builder.CloseBlock();
                    }
                }

                filled = 0;
            }
        }
    }

    /// <summary>
    /// Whether a chunk's rows may feed the builders on the writer's threads, each column's builders on the thread that
    /// ingests the column, with those of the keys it shreds: once the first block is closed, which tells them once what the
    /// statistics say of it, and when no builder reads several columns at once, as a composite key's and a nested column's do.
    /// </summary>
    /// <remarks>
    /// A composite key reads several columns of the batch, and no more: it cuts them into an arena of its own and encodes them
    /// there (<see cref="AccumulateKeys"/>), so it is an item of its own beside the columns' (<see cref="FeedsKeys"/>). Kept
    /// on the ingest's own thread, it held a compaction's writer, whose objects index their key's prefix, to one core. A nested
    /// column's builders are fed a column published again over the batch's arena, and stay there.
    /// </remarks>
    internal bool FeedsAcross => _firstBlockClosed && _nested is null;

    /// <summary>Whether a composite key feeds a builder, which the ingest across the writer's threads feeds as an item of its own.</summary>
    internal bool FeedsKeys
    {
        get
        {
            for (int slot = _fieldCount; slot < _builders.Length; slot++)
            {
                if (_keyFields[slot] is not null && _builders[slot].Count > 0)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Seals the open block of every composite key's builders, as <see cref="CloseBlock(int, bool)"/> seals a column's.</summary>
    internal void CloseKeysBlock()
    {
        for (int slot = _fieldCount; slot < _builders.Length; slot++)
        {
            if (_keyFields[slot] is null)
            {
                continue;
            }

            foreach (IndexBuilder builder in _builders[slot])
            {
                builder.CloseBlock();
            }
        }
    }

    /// <summary>Whether column <paramref name="field"/> feeds a builder, its own or a key's it shreds.</summary>
    internal bool Feeds(int field) => _builders[field].Count > 0 || _variantFeeds?[field] is not null;

    /// <summary>The rows the file is bounded by, 0 when unknown: what a hashed postings builder sizes its buckets by.</summary>
    internal long ExpectedRows
    {
        set
        {
            foreach (List<IndexBuilder> builders in _builders)
            {
                foreach (IndexBuilder builder in builders)
                {
                    if (builder is KeyIndexBuilder key)
                    {
                        key.ExpectedRows = value;
                    }
                }
            }
        }
    }

    /// <summary>The bits hashed postings tell their buckets apart by, -1 for as many as the expected rows call for (VortexWriteOptions.HashedBucketBits).</summary>
    internal int BucketBits
    {
        set
        {
            foreach (List<IndexBuilder> builders in _builders)
            {
                foreach (IndexBuilder builder in builders)
                {
                    if (builder is KeyIndexBuilder key)
                    {
                        key.BucketBits = value;
                    }
                }
            }
        }
    }

    /// <summary>The session's lanes the writer computes on, which a hashed postings builder sorts its buckets ahead on; null for none.</summary>
    internal LaneBudget? Lanes
    {
        set
        {
            foreach (List<IndexBuilder> builders in _builders)
            {
                foreach (IndexBuilder builder in builders)
                {
                    if (builder is KeyIndexBuilder key)
                    {
                        key.Lanes = value;
                    }
                }
            }
        }
    }

    /// <summary>Seals the open block of column <paramref name="field"/>'s builders and of the keys it shreds, past the first block of the file.</summary>
    /// <param name="field">The column.</param>
    /// <param name="keys">Whether the builders of the keys the column shreds close too; false where they are fed apart.</param>
    internal void CloseBlock(int field, bool keys = true)
    {
        foreach (IndexBuilder builder in _builders[field])
        {
            builder.CloseBlock();
        }

        foreach (int slot in (keys ? _variantFeeds?[field]?.Slots : null) ?? [])
        {
            foreach (IndexBuilder builder in _builders[slot])
            {
                builder.CloseBlock();
            }
        }
    }

    /// <summary>Seals every builder's open block, telling them once what the statistics say of it.</summary>
    internal void CloseBlock(IReadOnlyList<ColumnWriter> columns)
    {
        for (int field = 0; field < _builders.Length; field++)
        {
            foreach (IndexBuilder builder in _builders[field])
            {
                if (!_firstBlockClosed && field < columns.Count && columns[field].Blocks.Count > 0)
                {
                    builder.FirstBlock(columns[field].Blocks[^1].IsSorted);
                }

                builder.CloseBlock();
            }
        }

        _firstBlockClosed = true;
    }

    /// <summary>Counts a chunk's data bytes toward its column, for `Auto`'s shares.</summary>
    internal void AddColumnBytes(int field, long bytes) => _columnBytes[field] += bytes;

    /// <summary>The bytes of the data of each of the first <paramref name="fields"/> columns, the top-level ones, by their place.</summary>
    internal long[] ColumnBytes(int fields) => _columnBytes[..fields];

    /// <summary>
    /// The column whose cut closes slot <paramref name="slot"/>'s chunk on a writer's line: a column's own, the variant column
    /// a shredded key or a nested path reads, the last column for a composite key, which reads several.
    /// </summary>
    internal int FieldOfSlot(int slot) =>
        slot < _fieldCount ? slot
        : _variants?[slot] is { } path ? path.Field
        : _nested?[slot] is { Length: > 0 } chain && chain[0] < _fieldCount ? chain[0]
        : _fieldCount - 1;

    /// <summary>
    /// Marks in <paramref name="reads"/> the top-level columns whose rows a builder still reads: a column's own builders, but
    /// where every one gave up, those of a composite key's columns, and those of the paths beneath the column. A pass over a
    /// written file decodes these and no other (<see cref="VortexFileIndexer"/>).
    /// </summary>
    /// <returns>How many are marked.</returns>
    internal int Reads(Span<bool> reads)
    {
        reads.Clear();
        for (int slot = 0; slot < _builders.Length; slot++)
        {
            if (_keyFields[slot] is { } key && _builders[slot].Count > 0)
            {
                foreach (int[] path in key)
                {
                    reads[path[0]] = true;
                }
            }
            else if (slot < _fieldCount ? _variantFeeds?[slot] is not null || StillReads(_builders[slot]) : _builders[slot].Count > 0)
            {
                reads[FieldOfSlot(slot)] = true;
            }
        }

        return reads.Count(true);

        // A builder that gave up takes its rows by their count alone.
        static bool StillReads(List<IndexBuilder> builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                if (builder.Abandoned is null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>Whether every builder of slot <paramref name="slot"/> closes its chunk at once, freezing what the verdict weighs alone (<see cref="IndexBuilder.ClosesChunkLater"/>).</summary>
    internal bool ClosesAtOnce(int slot)
    {
        foreach (IndexBuilder builder in _builders[slot])
        {
            if (builder.ClosesChunkLater)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Closes the chunk in slot <paramref name="slot"/>'s builders, which all close at once (<see cref="ClosesAtOnce"/>): what the verdict weighs frozen.</summary>
    internal void CloseChunkAtOnce(int slot)
    {
        foreach (IndexBuilder builder in _builders[slot])
        {
            builder.Freeze();
        }
    }

    /// <summary>
    /// Closes the chunk in the builders of slot <paramref name="slot"/> alone (<see cref="Slots"/>): a writer that cuts its
    /// chunks column by column closes each column's as the column is emitted, in the slots' order, as
    /// <see cref="CloseChunkAsync(int, int, long, long, CancellationToken)"/> closes them all.
    /// </summary>
    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    internal async ValueTask CloseChunkAsync(int slot, int firstBlock, int blocks, long firstRow, long rows, CancellationToken cancellationToken)
    {
        foreach (IndexBuilder builder in _builders[slot])
        {
            await builder.CloseChunkAsync(firstBlock, blocks, firstRow, rows, cancellationToken).ConfigureAwait(false);
            builder.Freeze();
        }
    }

    [AsyncMethodBuilder(typeof(Vorticity.Execution.KeptAsyncMethodBuilder))]
    internal async ValueTask CloseChunkAsync(int firstBlock, int blocks, long firstRow, long rows, CancellationToken cancellationToken)
    {
        foreach (List<IndexBuilder> builders in _builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                await builder.CloseChunkAsync(firstBlock, blocks, firstRow, rows, cancellationToken).ConfigureAwait(false);
                builder.Freeze();
            }
        }
    }

    /// <summary>
    /// `Auto`'s verdict, run before the payloads a chunk closed are written, so a builder given up
    /// on here leaves nothing in the file.
    /// </summary>
    internal void Judge()
    {
        _living = -1;
        for (int field = 0; field < _builders.Length; field++)
        {
            ColumnFacts facts = new ColumnFacts(_columnBytes[field]);
            foreach (IndexBuilder builder in _builders[field])
            {
                builder.Judge(facts);
            }
        }
    }

    /// <summary>
    /// Settles the budget over the whole file, before the last payloads are written.
    /// </summary>
    /// <param name="dataBytes">The file's data bytes, the index regions excluded.</param>
    /// <remarks>
    /// Asking only at <see cref="Close"/> would be one flush too late, since everything it
    /// abandoned would already be written; asking only once a payload has been placed would leave a
    /// file whose indexes all fit between two chunks unjudged while it is being written. Asked
    /// here, over the living bytes rather than the placed ones, the verdict lands before the bytes
    /// do.
    /// </remarks>
    internal void SettleBudget(long dataBytes)
    {
        _living = -1;
        if (LivingBytes > 0 && OverBudget(dataBytes))
        {
            AbandonForBudget(dataBytes);
        }

        // What is left over the budget once every other index has given way is the required ones':
        // they are not kept past it, they fail the write, and dropped here their payloads never go
        // out -- unless the writer was told they are the file's structure, which they then are.
        long required = RequiredBytes;
        if (!BudgetSparesRequired && dataBytes >= BudgetFloor && required * 1000 > dataBytes * _budgetPerMille)
        {
            for (int field = 0; field < _builders.Length; field++)
            {
                if (!_columns[field].Required)
                {
                    continue;
                }

                foreach (IndexBuilder builder in _builders[field])
                {
                    if (builder is ColumnSheetBuilder or ColumnCountsBuilder or LocateBuilder)
                    {
                        continue;
                    }

                    builder.Abandon(
                        $"the required indexes take {required} bytes against {dataBytes} bytes of data, over the budget of " +
                        $"{_budgetPerMille}‰; raise it with IndexPolicy.WithBudgetPerMille");
                }
            }

            _living = -1;
        }
    }

    /// <summary>The bytes of the required indexes still alive.</summary>
    private long RequiredBytes
    {
        get
        {
            long bytes = 0;
            for (int slot = 0; slot < _builders.Length; slot++)
            {
                if (!_columns[slot].Required)
                {
                    continue;
                }

                foreach (IndexBuilder builder in _builders[slot])
                {
                    bytes += builder.Abandoned is null ? builder.Bytes : 0;
                }
            }

            return bytes;
        }
    }

    /// <summary>Closes what the end of the data closes: partial generations, file-level filters, merged runs.</summary>
    internal async ValueTask EndOfDataAsync(CancellationToken cancellationToken)
    {
        foreach (List<IndexBuilder> builders in _builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                await builder.EndOfDataAsync(cancellationToken).ConfigureAwait(false);
                builder.Freeze();
            }
        }
    }

    internal bool HasPending => _ledger.Payloads > 0;

    /// <summary>
    /// Whether the payloads queued so far may be written now, the budget having been asked first.
    /// </summary>
    /// <param name="position">Where the sink stands, so the data written so far can be derived.</param>
    /// <returns><see langword="false"/> when nothing is to be written between chunks this time.</returns>
    /// <remarks>
    /// <para>
    /// Asked before a byte goes out, and the order is the whole difference: asked after, an index
    /// the budget refuses would be abandoned having already written itself, and what it wrote would
    /// stay in the file -- up to a mebibyte of it, because that is how much data has to arrive
    /// before the share of it means anything.
    /// </para>
    /// <para>
    /// Below that threshold the payloads are held rather than judged. Judging them there would
    /// refuse an index that a full file would have afforded, which is what the threshold has always
    /// been for; holding them costs the memory of an index over one mebibyte of data, and costs it
    /// only until the data arrives. At or above it the verdict is the same one
    /// <see cref="Placed"/> reached a moment too late.
    /// </para>
    /// </remarks>
    internal bool TryOpenFlush(long position)
    {
        _living = -1;
        long dataBytes = position - FileBytes;
        if (dataBytes < BudgetFloor)
        {
            return false;
        }

        if (!OverBudget(dataBytes))
        {
            return true;
        }

        AbandonForBudget(dataBytes);

        // A required builder keeps its payloads, and they are still owed their write.
        return HasPending;
    }

    /// <summary>
    /// Serializes the next waiting payload as an array blob, in the caller's
    /// <paramref name="blobs"/>, or reports there is none. The caller disposes
    /// <paramref name="blob"/> and hands <paramref name="payload"/> back to <see cref="Placed"/>
    /// once it is written.
    /// </summary>
    internal bool TryTakePayload(
        ArrayBlobWriter.Workspace blobs, EncodingDictionary encodings, out ArrayBlobWriter.BlobLease blob,
        out PendingPayload? payload)
    {
        if (!_ledger.TryTake(out payload))
        {
            // The flush is over: the builders may take in data again.
            _living = -1;
            blob = default;
            return false;
        }

        blob = Lay(payload!, blobs, encodings);
        return true;
    }

    /// <summary>
    /// <see cref="TryTakePayload"/> for the payloads <paramref name="builder"/> queued alone: what a builder the budget
    /// never gives up writes as it makes them, its payloads past the end of the data, ahead of the others'.
    /// </summary>
    internal bool TryTakePayloadOf(
        IndexBuilder builder, ArrayBlobWriter.Workspace blobs, EncodingDictionary encodings, out ArrayBlobWriter.BlobLease blob,
        out PendingPayload? payload)
    {
        if (!_ledger.TryTakeFrom(builder, out payload))
        {
            blob = default;
            return false;
        }

        blob = Lay(payload!, blobs, encodings);
        return true;
    }

    /// <summary>
    /// The writer's means of writing a builder's payloads now, which a builder the budget never gives up, a required one
    /// or one the caller spared, is given: hashed postings write theirs as each bucket's segments are cut.
    /// </summary>
    internal Func<IndexBuilder, CancellationToken, ValueTask>? Streamer
    {
        set
        {
            for (int slot = 0; slot < _builders.Length; slot++)
            {
                bool kept = slot < _columns.Length && (_columns[slot].Required || Spared?.Contains(_paths[slot]) == true);
                foreach (IndexBuilder builder in _builders[slot])
                {
                    if (builder is KeyIndexBuilder key)
                    {
                        key.Stream = kept ? value : null;
                    }
                }
            }
        }
    }

    private ArrayBlobWriter.BlobLease Lay(PendingPayload payload, ArrayBlobWriter.Workspace blobs, EncodingDictionary encodings)
    {
        if (_payloads is null)
        {
            _payloads = new ScanContext([]);
            _payloadTypes = new DTypeArena();
        }

        CanonicalArena arena = _payloads.Canonical;
        int node = payload.Build(arena, _payloadTypes!);
        payload.DType = DTypeFlatBuffers.Serialize(arena.GetNode(node).DType);
        return ArrayBlobWriter.Write(blobs, arena, node, encodings, payload.Compress);
    }

    /// <summary>Every byte the payloads took in the file, their alignment padding included.</summary>
    internal long FileBytes { get; private set; }

    /// <summary>
    /// Records where a payload landed, and checks the file's index budget. The file bytes include
    /// the write's padding.
    /// </summary>
    internal void Placed(PendingPayload payload, IndexSegment segment, long fileBytes, long position)
    {
        payload.Segment = segment;
        if (payload.Owner is { } owner)
        {
            long before = owner.Bytes;
            owner.Placed(payload, segment.Length);
            if (_living >= 0 && owner.Abandoned is null)
            {
                _living += owner.Bytes - before;
            }
        }

        _payloadBytes += segment.Length;
        FileBytes += fileBytes;
        _payloads!.Canonical.Reset();

        // The budget is a share of the data, and a share of a few kilobytes says nothing: it is
        // enforced once the data passes a mebibyte, and again at the end over the whole file.
        long dataBytes = position - FileBytes;
        if (dataBytes >= BudgetFloor && OverBudget(dataBytes))
        {
            AbandonForBudget(dataBytes);
        }
    }

    /// <summary>
    /// The data a file must hold before its index budget means anything: a share of a few kilobytes
    /// says nothing, and refusing an index on one would refuse it on a file that could afford it.
    /// </summary>
    private const long BudgetFloor = 1L << 20;

    /// <summary>
    /// The bytes of the indexes still alive. What an abandoned builder already wrote is dead weight
    /// the file carries either way, and must not condemn the builders that survived it. Summed over
    /// the builders once per flush; see <see cref="_living"/>.
    /// </summary>
    private long LivingBytes
    {
        get
        {
            if (_living >= 0)
            {
                return _living;
            }

            long bytes = 0;
            foreach (List<IndexBuilder> builders in _builders)
            {
                foreach (IndexBuilder builder in builders)
                {
                    bytes += builder.Abandoned is null ? builder.Bytes : 0;
                }
            }

            _living = bytes;
            return bytes;
        }
    }

    private bool OverBudget(long dataBytes) => LivingBytes * 1000 > dataBytes * _budgetPerMille;

    /// <summary>
    /// Abandons every index the caller did not mark required or spare, and that has not yet written
    /// a byte. One that has is kept: dropping it would leave its payloads in the file as dead weight,
    /// and the verdict that let them out was the budget's own, reached before they were written.
    /// </summary>
    private void AbandonForBudget(long dataBytes)
    {
        long living = LivingBytes;
        for (int field = 0; field < _builders.Length; field++)
        {
            if (_columns[field].Required || Spared?.Contains(_paths[field]) == true)
            {
                continue;
            }

            foreach (IndexBuilder builder in _builders[field])
            {
                // No budget weighs a sheet, a column's counts nor where its values lie: they are what a dataset's object says of every
                // column it holds.
                if (builder.WrittenBytes > 0 || builder is ColumnSheetBuilder or ColumnCountsBuilder or LocateBuilder)
                {
                    continue;
                }

                builder.Abandon(
                    $"the file's indexes reached {living} bytes against {dataBytes} bytes of data, " +
                    $"over the budget of {_budgetPerMille}‰ (IndexPolicy.WithBudgetPerMille)");
            }
        }

        _living = -1;
    }

    /// <summary>
    /// Decides every column's indexes once the data is written. Rows per block is the zone length
    /// the runs are counted in, and the budget is a share of the data bytes.
    /// </summary>
    internal void Close(
        IReadOnlyList<ColumnWriter> columns, IReadOnlyList<long> chunkRows, int blockRows, long dataBytes = 0)
    {
        _living = -1;
        if (_payloadBytes > 0 && OverBudget(dataBytes))
        {
            AbandonForBudget(dataBytes);
        }

        for (int field = 0; field < _columns.Length; field++)
        {
            IndexSpec policy = _columns[field];
            List<IndexBuilder> builders = _builders[field];
            IndexBuilder? only = builders.Count > 0 ? builders[0] : null;
            switch (policy.Kind)
            {
                case IndexPolicyKind.None:
                    break;
                case IndexPolicyKind.Auto when field >= _fieldCount:
                    // An override naming no column, or a nested one, under Auto: said, not skipped.
                    Abandoned(field, "auto", _refusals[field] ?? "Auto chooses among the top-level columns");
                    break;
                case IndexPolicyKind.Auto:
                    DictProbe(field, columns[field], chunkRows, blockRows);
                    foreach (IndexBuilder builder in builders)
                    {
                        if (builder is BloomBuilder bloom)
                        {
                            Bloom(field, bloom.Kind, bloom, blockRows);
                        }
                        else if (builder is KeyIndexBuilder keys)
                        {
                            Locating(field, keys.Kind, keys, blockRows);
                        }
                    }

                    break;
                case IndexPolicyKind.Bloom:
                    Bloom(field, IndexKinds.BloomSbbf, only as BloomBuilder, blockRows);
                    break;
                case IndexPolicyKind.NgramBloom:
                    Bloom(field, IndexKinds.BloomNgram3, only as BloomBuilder, blockRows);
                    break;
                case IndexPolicyKind.Postings:
                    Locating(field, IndexKinds.PostingsBlocks, only as KeyIndexBuilder, blockRows);
                    break;
                case IndexPolicyKind.SortedRuns:
                    Locating(field, IndexKinds.SortedRuns, only as KeyIndexBuilder, blockRows);
                    break;
                case IndexPolicyKind.NgramPostings:
                    Locating(field, IndexKinds.PostingsNgram3, only as KeyIndexBuilder, blockRows);
                    break;
                case IndexPolicyKind.TokenPostings:
                    Locating(field, IndexKinds.PostingsTokens, only as KeyIndexBuilder, blockRows);
                    break;
                case IndexPolicyKind.HashedPostings:
                    Locating(field, IndexKinds.PostingsHashed, only as KeyIndexBuilder, blockRows);
                    break;
                default:
                    throw new InvalidOperationException($"Unhandled index policy {policy.Kind}.");
            }
        }
    }

    private void Abandoned(int field, string kind, string reason) =>
        Report(field, kind, IndexOutcome.Abandoned, reason, 0, 0, 0);

    private void Report(int field, string kind, IndexOutcome outcome, string? reason, long bytes, int generations, int runs) =>
        _reports.Add(new IndexWriteReport(_paths[field], kind, outcome, reason, bytes)
        {
            Generations = generations,
            Runs = runs,
            Required = _columns[field].Required,
        });

    /// <summary>The first index the policy marked required that ended abandoned, or null.</summary>
    internal IndexWriteReport? MissingRequired()
    {
        foreach (IndexWriteReport report in _reports)
        {
            if (report.Required && report.Outcome == IndexOutcome.Abandoned)
            {
                return report;
            }
        }

        return null;
    }

    /// <summary>
    /// A Bloom entry: one per resolution the builder kept, each listing the runs whose payload is
    /// written.
    /// </summary>
    private void Bloom(int field, string kind, BloomBuilder? bloom, int blockRows)
    {
        if (bloom is null || bloom.Abandoned is not null)
        {
            Abandoned(field, kind, bloom?.Abandoned ?? _refusals[field] ?? "no builder ran");
            return;
        }

        IndexSpec policy = bloom.Policy;

        // One entry, one run, one root: the tree names every other region itself.
        if (bloom.Tree is not { Payload: { Segment: { } root, DType: { } dtype } } tree)
        {
            Abandoned(field, kind, "the column wrote no block");
            return;
        }

        if (bloom.Leaves == 0 && tree.Nodes == 0)
        {
            Abandoned(
                field, kind,
                $"no block holds the {policy.MinDistinct} distinct values the policy asks before a filter pays");
            return;
        }

        BloomIndexOptions options = new BloomIndexOptions(
            policy.FalsePositivePpm, policy.Hash, BloomBuilder.MaxBlocksOf(policy), policy.MinDistinct,
            policy.Kind == IndexPolicyKind.NgramBloom && policy.CaseInsensitive,
            policy.Resolutions >= 3 ? BloomBuilder.FileMaxBlocks : BloomBuilder.MaxBlocksOf(policy));
        IndexRun run = new IndexRun(
            (ulong)tree.FirstBlock, checked((uint)tree.Leaves), [root], [dtype], 0, BloomTreeRun.Options(tree.RootWords));
        _entries.Add(EntryOf(new IndexEntry(kind, ColumnPath(field), (ulong)Math.Max(blockRows, 1), options.ToBytes(), [run]) { WrittenBytes = bloom.WrittenBytes }, field));

        string? fileNote = policy.Resolutions >= 3 ? bloom.FileAbandoned : null;
        Report(
            field, kind, IndexOutcome.Built,
            fileNote is null ? null : "built without its file-level filter: " + fileNote,
            bloom.WrittenBytes, tree.Nodes, 1);
    }

    /// <summary>
    /// A locating entry: one entry, one run per chunk, its payloads `stride` per segment.
    /// </summary>
    private void Locating(int field, string kind, KeyIndexBuilder? keys, int blockRows)
    {
        if (keys is null || keys.Abandoned is not null)
        {
            Abandoned(field, kind, keys?.Abandoned ?? _refusals[field] ?? "no builder ran");
            return;
        }

        // Hashes handed to another object, which holds them: nothing in this one.
        if (keys.Taps)
        {
            Report(field, kind, IndexOutcome.Built, "its hashes went to the object that holds them", 0, 0, 0);
            return;
        }

        List<IndexRun> runs = [];
        List<PagedRun>? paged = null;
        int stride = KeyRunOptions.StrideOf(kind);
        long bytes = 0;
        foreach (KeyRun run in keys.Runs)
        {
            List<IndexSegment> segments = [];
            List<byte[]> dtypes = [];
            foreach (PendingPayload payload in run.Payloads)
            {
                if (payload.Segment is not { } segment)
                {
                    // A run whose payloads did not all go out is not listed.
                    segments.Clear();
                    break;
                }

                segments.Add(segment);
                dtypes.Add(payload.DType!);
                bytes += segment.Length;
            }

            if (segments.Count != run.Payloads.Count)
            {
                continue;
            }

            if (Fences.Pages(run.Segments.Count) && Paged(run, stride, segments, dtypes, runs) is { } pages)
            {
                (paged ??= []).Add(pages);
                continue;
            }

            runs.Add(new IndexRun(
                (ulong)run.FirstBlock, checked((uint)run.BlockCount), segments, dtypes,
                (ulong)run.Entries, KeyRunOptions.Run(run.Segments)));
        }

        if (runs.Count == 0)
        {
            Abandoned(field, kind, "the column wrote no chunk");
            return;
        }

        // A hashed builder's places are units of blocks (KeyRunOptions.HashedUnitBlocks): the entry's block is the unit.
        _entries.Add(EntryOf(new IndexEntry(
            kind, ColumnPath(field), (ulong)Math.Max(blockRows, 1) * (ulong)keys.UnitBlocks, ExpectedOptions(field, keys), runs), field));
        Report(field, kind, IndexOutcome.Built, null, bytes, 0, runs.Count);
        foreach (PagedRun pages in paged ?? [])
        {
            pages.Report = _reports.Count - 1;
            (_paged ??= []).Add(pages);
        }
    }

    /// <summary>When a run's table goes to fence pages; lowered only by the tests that page a short run.</summary>
    internal FenceShape Fences { get; init; } = FenceShape.Default;

    /// <summary>Whether the required indexes are written even when they alone are over the budget; see <see cref="VortexWriteOptions.BudgetSparesRequired"/>.</summary>
    internal bool BudgetSparesRequired { get; init; }

    /// <summary>The columns whose indexes the budget never abandons; see <see cref="VortexWriteOptions.BudgetSpares"/>.</summary>
    internal IReadOnlySet<string>? Spared { get; set; }

    /// <summary>The runs whose tables go to pages, in the order the pages are written.</summary>
    private List<PagedRun>? _paged;

    /// <summary>The first of <see cref="_paged"/> whose root is not known yet.</summary>
    private int _pagedNext;

    /// <summary>A run listed once its fence pages are written.</summary>
    private sealed class PagedRun(FenceTreeWriter tree, List<IndexRun> runs, IndexRun placeholder, byte[][] dtypes)
    {
        internal FenceTreeWriter Tree { get; } = tree;

        /// <summary>The entry's runs, where <see cref="Placeholder"/> holds the run's place.</summary>
        internal List<IndexRun> Runs { get; } = runs;

        internal IndexRun Placeholder { get; } = placeholder;

        /// <summary>The dtype of each array of a segment.</summary>
        internal byte[][] DTypes { get; } = dtypes;

        /// <summary>Which report's bytes the pages add to.</summary>
        internal int Report { get; set; }
    }

    /// <summary>
    /// A long run's pages to come, its place held in <paramref name="runs"/>; null when its segments'
    /// arrays do not share one dtype each, and the run keeps its table inline.
    /// </summary>
    private PagedRun? Paged(KeyRun run, int stride, List<IndexSegment> segments, List<byte[]> dtypes, List<IndexRun> runs)
    {
        if (stride == 0 || segments.Count != stride * run.Segments.Count)
        {
            return null;
        }

        for (int i = stride; i < dtypes.Count; i++)
        {
            if (!dtypes[i].AsSpan().SequenceEqual(dtypes[i % stride]))
            {
                return null;
            }
        }

        List<IndexSegment[]> regions = new List<IndexSegment[]>(run.Segments.Count);
        for (int s = 0; s < run.Segments.Count; s++)
        {
            regions.Add(segments.GetRange(s * stride, stride).ToArray());
        }

        // The run holds its place with no payload; the directory refuses to run before the pages
        // are placed, so no such run is ever listed.
        IndexRun placeholder = new IndexRun(
            (ulong)run.FirstBlock, checked((uint)run.BlockCount), [], [], (ulong)run.Entries);
        PagedRun pages = new PagedRun(
            new FenceTreeWriter(Fences, run.Segments, regions), runs, placeholder, dtypes.GetRange(0, stride).ToArray());
        runs.Add(placeholder);
        return pages;
    }

    /// <summary>
    /// Writes every fence page, one level after the other, and lists each paged run once its root
    /// is known. Called after <see cref="Close"/>, before the directory.
    /// </summary>
    internal async ValueTask WriteFencePagesAsync(ISegmentSink sink, CancellationToken cancellationToken)
    {
        while (_paged is not null && _pagedNext < _paged.Count)
        {
            PagedRun pages = _paged[_pagedNext];
            while (pages.Tree.TryTake(out byte[] page))
            {
                long offset = sink.Position;
                await sink.WriteAsync(page, cancellationToken).ConfigureAwait(false);
                pages.Tree.Placed(IndexSegment.Of(offset, page, 0));
            }

            FencePage root = pages.Tree.Root!;
            IndexSegment[] children = new IndexSegment[root.Count];
            for (int i = 0; i < children.Length; i++)
            {
                children[i] = root.FirstRegionOf(i);
            }

            int slot = pages.Runs.FindIndex(r => ReferenceEquals(r, pages.Placeholder));
            pages.Runs[slot] = pages.Placeholder with
            {
                Payload = children,
                Options = KeyRunOptions.PagedRun(root, pages.DTypes),
            };
            IndexWriteReport report = _reports[pages.Report];
            _reports[pages.Report] = report with { Bytes = report.Bytes + pages.Tree.Bytes };
            _pagedNext++;
        }
    }

    /// <summary>
    /// Adds the file's sparse index (<see cref="GranuleKeys"/>): an entry on the root, one run over every block of the file's
    /// <paramref name="rows"/>, the table in its options and the pages, when they do not ride in it, the run's one region.
    /// </summary>
    internal void AddKeyIndex(byte[] table, IndexSegment? pages, long rows, int blockRows)
    {
        int length = Math.Max(blockRows, 1);
        _entries.Add(new IndexEntry(
            IndexKinds.KeyIndex, [], (ulong)length, table, [new IndexRun(0, Blocks(rows, length), pages is { } held ? [held] : [], [])]));
    }

    /// <summary>
    /// Writes where the chunks of each column lie, a region per column from the sink's position, and
    /// adds the entry that names them: on the root, the encodings in its options, one run over every
    /// block of the file's <paramref name="rows"/>, each region checksummed as every payload is. The
    /// columns <paramref name="paged"/> names lay their chunks in pages of <paramref name="pageEntries"/>
    /// behind a table of the pages' checksums (<see cref="SliceChunks.PagedBytes"/>). The regions a table of
    /// contents names: each column's, or a paged column's page table.
    /// </summary>
    internal async ValueTask<IndexSegment[]> AddSliceChunksAsync(
        ISegmentSink sink, SliceChunks chunks, int[] paged, int pageEntries, long rows, int blockRows, CancellationToken cancellationToken)
    {
        IndexSegment[] regions = new IndexSegment[chunks.Columns.Count];
        IndexSegment[] named = new IndexSegment[regions.Length];
        for (int column = 0; column < regions.Length; column++)
        {
            long at = sink.Position;
            if (Array.BinarySearch(paged, column) >= 0)
            {
                byte[] pages = chunks.PagedBytes(column, pageEntries, out int table);
                regions[column] = IndexSegment.Of(at, pages, 0);
                named[column] = IndexSegment.Of(at, pages.AsSpan(0, table), 0);
                await sink.WriteAsync(pages, cancellationToken).ConfigureAwait(false);
                continue;
            }

            byte[] bytes = chunks.ColumnBytes(column);
            regions[column] = named[column] = IndexSegment.Of(at, bytes, 0);
            await sink.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        int length = Math.Max(blockRows, 1);
        _entries.Add(new IndexEntry(
            IndexKinds.SliceChunks, [], (ulong)length, chunks.OptionBytes(),
            [new IndexRun(0, Blocks(rows, length), regions, [])]));
        return named;
    }

    /// <summary>
    /// Writes the geometry of every column's chunks, a region per column from the sink's position, and adds the entry that
    /// names them: on the root, one run over every block of the file's <paramref name="rows"/>; the regions, in column order;
    /// the columns' object <paramref name="dictionaries"/>, which a reader of the directory gathers their codes through, its
    /// options.
    /// </summary>
    internal async ValueTask<IndexSegment[]> AddMarksAsync(
        ISegmentSink sink, IReadOnlyList<ColumnMarks> columns, IReadOnlyList<ColumnDictionary?> dictionaries, long rows, int blockRows,
        CancellationToken cancellationToken)
    {
        IndexSegment[] regions = new IndexSegment[columns.Count];
        for (int column = 0; column < regions.Length; column++)
        {
            byte[] bytes = columns[column].ToBytes();
            regions[column] = IndexSegment.Of(sink.Position, bytes, 0);
            await sink.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        int length = Math.Max(blockRows, 1);
        _entries.Add(new IndexEntry(
            IndexKinds.Marks, [], (ulong)length, ColumnDictionary.ToBytes(dictionaries), [new IndexRun(0, Blocks(rows, length), regions, [])]));
        return regions;
    }

    /// <summary>
    /// Writes where each shredded key of the variant column <paramref name="field"/> lies, a region per
    /// key from the sink's position, and adds the entry that names them: on the column, the encodings
    /// and the keys in its options, one run over every block of the file's <paramref name="rows"/>.
    /// </summary>
    internal async ValueTask AddVariantPathsAsync(
        ISegmentSink sink, int field, VariantPathMap map, long rows, int blockRows, CancellationToken cancellationToken)
    {
        IndexSegment[] regions = new IndexSegment[map.Keys.Count];
        for (int key = 0; key < regions.Length; key++)
        {
            byte[] bytes = map.KeyBytes(key);
            regions[key] = IndexSegment.Of(sink.Position, bytes, 0);
            await sink.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        }

        int length = Math.Max(blockRows, 1);
        _entries.Add(new IndexEntry(
            IndexKinds.VariantPaths, [checked((uint)field)], (ulong)length, map.OptionBytes(),
            [new IndexRun(0, Blocks(rows, length), regions, [])]));
    }

    /// <summary>
    /// Gives every top-level column of <paramref name="schema"/> a sheet can describe its builder, fed as the column's
    /// indexes are, after them, so that no policy's builder moves.
    /// </summary>
    internal void AddSheets(DType schema)
    {
        for (int field = 0; _isTabular && field < _fieldCount; field++)
        {
            if (ColumnSheetBuilder.Supports(schema.GetField(field)))
            {
                _builders[field].Add(new ColumnSheetBuilder());
                _keepsSheets = true;
            }
        }
    }

    /// <summary>The sheet builder of column <paramref name="field"/>, or null when it has none.</summary>
    internal ColumnSheetBuilder? SheetOf(int field)
    {
        foreach (IndexBuilder builder in _builders[field])
        {
            if (builder is ColumnSheetBuilder sheet)
            {
                return sheet;
            }
        }

        return null;
    }

    /// <summary>
    /// Writes a synopsis of <paramref name="kind"/> of the top-level column <paramref name="field"/>, its sheet, its counts
    /// or their sketches, one region from the sink's position, and adds the entry that names it: on the column, one run
    /// over every block of the file's <paramref name="rows"/>; on a shredded key's slot, its variant column, its key and
    /// its class.
    /// </summary>
    internal async ValueTask<IndexSegment> AddColumnRegionAsync(
        ISegmentSink sink, string kind, int field, byte[] bytes, long rows, int blockRows, CancellationToken cancellationToken)
    {
        IndexSegment region = IndexSegment.Of(sink.Position, bytes, 0);
        await sink.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        int length = Math.Max(blockRows, 1);
        _entries.Add(EntryOf(new IndexEntry(
            kind, field < _fieldCount ? [checked((uint)field)] : ColumnPath(field), (ulong)length, [],
            [new IndexRun(0, Blocks(rows, length), [region], [])]), field));
        return region;
    }

    /// <summary>The plan the columns' counts share (<see cref="AddCounts"/>), or null when no column is counted.</summary>
    private CountsPlan? _counts;

    /// <summary>
    /// Gives every top-level column with a sheet its counts, fed right after its sheet, which numbers its rows' values for
    /// them.
    /// </summary>
    internal void AddCounts(CountsPlan plan)
    {
        _counts = plan;

        // The text columns, wide until their first rows say otherwise, before any column's counts are made.
        for (int field = 0; _isTabular && field < _fieldCount; field++)
        {
            if (plan.MeasureOf(field) < 0 && SheetOf(field) is { } sheet)
            {
                sheet.HashRows(plan.Wide.Count);
                plan.Wide.Add(new WideColumn(field, sheet));
            }
        }

        CountsAccount entries = new CountsAccount(_account);
        for (int field = 0; _isTabular && field < _fieldCount; field++)
        {
            if (SheetOf(field) is { } sheet)
            {
                _builders[field].Add(new ColumnCountsBuilder(sheet, plan, field, _account) { Entries = entries });
            }
        }
    }

    /// <summary>
    /// Gives every top-level column with a sheet its statistics over the granules, fed right after its counts, from the values
    /// its sheet numbers and the measures the counts' plan reads; nothing for a file that keeps no counts.
    /// </summary>
    internal void AddGranuleStats(DType schema)
    {
        for (int field = 0; _counts is { } plan && _isTabular && field < _fieldCount; field++)
        {
            if (SheetOf(field) is { } sheet)
            {
                _builders[field].Add(new GranuleStatsBuilder(sheet, plan, field, schema.GetField(field)));
            }
        }
    }

    /// <summary>
    /// Gives every top-level column with a sheet, but a float's, where each of its values lies, granule by granule (spec D,
    /// 3), fed right after its sheet's numbering of its rows' values; and each shredded key read in its class, but a float or
    /// a boolean, a sheet of its own that numbers its values and where each lies (spec E, 3.3), and, in a file that keeps
    /// counts, its statistics over the granules, its values listed as a column's, its nulls kept where none are.
    /// </summary>
    internal void AddLocates(DType schema)
    {
        for (int slot = 0; _variants is { } variants && slot < variants.Length; slot++)
        {
            if (variants[slot] is { } path && path.Path.Read is not (Compute.VariantRead.AsDouble or Compute.VariantRead.AsBool))
            {
                ColumnSheetBuilder sheet = new ColumnSheetBuilder();
                _builders[slot].Add(sheet);
                _builders[slot].Add(new LocateBuilder(sheet));
                if (_counts is { } plan)
                {
                    _builders[slot].Add(new GranuleStatsBuilder(sheet, plan, slot, _pathTypes[slot]) { KeepsNulls = true });
                }
            }
        }

        for (int field = 0; _isTabular && field < _fieldCount; field++)
        {
            DType storage = schema.GetField(field);
            while (storage.Kind == DTypeKind.Extension)
            {
                storage = storage.StorageType;
            }

            if (SheetOf(field) is { } sheet && !(storage.Kind == DTypeKind.Primitive && storage.PType.IsFloat()))
            {
                _builders[field].Add(new LocateBuilder(sheet));
            }
        }

        GroupVariants();
    }

    /// <summary>The slots the writer keeps: the columns, then the composite keys, the nested columns and the shredded keys.</summary>
    internal int Slots => _builders.Length;

    /// <summary>The variant column, key and class of slot <paramref name="slot"/>, a shredded key read in its class; null for another slot.</summary>
    internal (int Field, string Key, Types.Variants.PathClass Class)? VariantOf(int slot) =>
        _variants?[slot] is { } path ? (path.Field, path.Path.KeyName!, ClassOf(path.Path.Read)) : null;

    /// <summary>The builder of where column <paramref name="field"/>'s values lie, or null when it has none.</summary>
    internal LocateBuilder? LocateOf(int field)
    {
        foreach (IndexBuilder builder in _builders[field])
        {
            if (builder is LocateBuilder locate)
            {
                return locate;
            }
        }

        return null;
    }

    /// <summary>The builder of column <paramref name="field"/>'s statistics over the granules, or null when it has none.</summary>
    internal GranuleStatsBuilder? GranuleStatsOf(int field)
    {
        foreach (IndexBuilder builder in _builders[field])
        {
            if (builder is GranuleStatsBuilder granules)
            {
                return granules;
            }
        }

        return null;
    }

    /// <summary>
    /// Once a batch of <paramref name="rows"/> is in, every column's sheet having hashed its rows: the wide columns settled,
    /// and each column of few values's registers of them raised.
    /// </summary>
    internal void AttachCounts(CountedRows? counted, int rows)
    {
        if (_counts is not { Wide.Count: > 0 } plan)
        {
            return;
        }

        plan.SettleWide(end: false);
        foreach (List<IndexBuilder> builders in _builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                if (builder is ColumnCountsBuilder counts)
                {
                    counts.Counted = counted;
                    counts.Attach(rows);
                }
            }
        }
    }

    /// <summary>
    /// Reads a batch's measures once for every column's counts into <paramref name="into"/>, the batch's own, before the
    /// columns are fed.
    /// </summary>
    internal void PrepareCounts(CountedRows? into, CanonicalArena arena, ReadOnlySpan<int> fieldNodes, int rows)
    {
        if (_counts is { } plan && into is not null)
        {
            plan.Prepare(into, arena, fieldNodes, rows);
        }
    }

    /// <summary>What a batch's counts read beside their columns, for a file that keeps counts: new, to be held by the batch's writer; null otherwise.</summary>
    internal CountedRows? NewCountedRows() => _counts is null ? null : new CountedRows(_account);

    /// <summary>What the counted rows of a batch of <paramref name="rows"/> rows take (<see cref="CountsPlan.BytesOf"/>); 0 for a file that keeps no counts.</summary>
    internal long CountedRowsBytes(int rows) => _counts?.BytesOf(rows) ?? 0;

    /// <summary>Whether the file keeps counts, whose batches read counted rows (<see cref="NewCountedRows"/>).</summary>
    internal bool KeepsCounts => _counts is not null;

    /// <summary>
    /// The top-level columns whose distinct values the counts of the others keep (<see cref="CountsPlan.Wide"/>), whose sheets
    /// hash their rows of each batch for them; empty for a file that keeps no counts or no such column.
    /// </summary>
    internal IEnumerable<int> WideFields
    {
        get
        {
            foreach (WideColumn wide in _counts?.Wide ?? [])
            {
                yield return wide.Field;
            }
        }
    }

    /// <summary>Settles whether column <paramref name="field"/> stays wide, from its own sheet, once it took a batch: nothing for a column that is not one.</summary>
    internal void SettleWide(int field)
    {
        foreach (WideColumn wide in _counts?.Wide ?? [])
        {
            if (wide.Field == field)
            {
                CountsPlan.Settle(wide, end: false);
            }
        }
    }

    /// <summary>
    /// Raises the registers of column <paramref name="field"/>'s counts from a batch of <paramref name="rows"/> rows, with
    /// <paramref name="counted"/>, the batch's, once every wide column's sheet took it: what <see cref="AttachCounts"/> does
    /// for every column, here for one, on the lane that feeds it.
    /// </summary>
    internal void Attach(int field, CountedRows counted, int rows)
    {
        foreach (IndexBuilder builder in _builders[field])
        {
            if (builder is ColumnCountsBuilder counts)
            {
                counts.Counted = counted;
                counts.Attach(rows);
            }
        }
    }

    /// <summary>
    /// The share of the data the counts of an object's columns take at most, and their sketches as much: a quarter each. The lightest
    /// are kept first, which are those of the fewest values.
    /// </summary>
    private const int CountsShare = 4;

    /// <summary>The bytes the counts of an object may take whatever its data, and their sketches as much.</summary>
    private const long LeastCounts = 1L << 20;

    /// <summary>
    /// Leaves out of an object of <paramref name="dataBytes"/> bytes of data the counts, and the sketches, of the columns whose own
    /// would pass their share of it (<see cref="CountsShare"/>), once every row is in: a question of those reads the rows.
    /// </summary>
    /// <remarks>
    /// Each value of each column of few values has a sketch of each number: 800,000 rows of 20 texts of a thousand values and 40
    /// numbers, 77 MB of data, were written with 437 MB of them.
    /// </remarks>
    internal void FitCounts(long dataBytes)
    {
        if (_counts is not { } plan)
        {
            return;
        }

        plan.SettleWide(end: true);
        List<(long Weight, int Field, ColumnCountsBuilder Counts)> counted = [];
        List<(long Weight, int Field, ColumnCountsBuilder Counts)> sketched = [];
        for (int field = 0; field < _fieldCount; field++)
        {
            if (CountsOf(field) is { } counts)
            {
                (long own, long sketches) = counts.Weigh();
                counted.Add((own, field, counts));
                sketched.Add((sketches, field, counts));
            }
        }

        long most = Math.Max(LeastCounts, dataBytes / CountsShare);
        Fit(sketched, most, keepsCounts: true);
        Fit(counted, most, keepsCounts: false);

        static void Fit(List<(long Weight, int Field, ColumnCountsBuilder Counts)> columns, long most, bool keepsCounts)
        {
            columns.Sort(static (a, b) => a.Weight != b.Weight ? a.Weight.CompareTo(b.Weight) : a.Field.CompareTo(b.Field));
            long taken = 0;
            foreach ((long weight, _, ColumnCountsBuilder counts) in columns)
            {
                taken += weight;
                if (taken > most)
                {
                    counts.Leave(keepsCounts);
                }
            }
        }
    }

    /// <summary>
    /// Lets go of the counts of the column whose own hold the most, for a writer that has no room left: a question of it reads the
    /// rows. False when none holds any. Between two batches.
    /// </summary>
    internal bool LetCountsGo()
    {
        ColumnCountsBuilder? most = null;
        foreach (List<IndexBuilder> builders in _builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                if (builder is ColumnCountsBuilder { HeldBytes: > 0 } counts && counts.HeldBytes > (most?.HeldBytes ?? 0))
                {
                    most = counts;
                }
            }
        }

        most?.Leave(counts: false);
        return most is not null;
    }

    /// <summary>
    /// The counts builder of column <paramref name="field"/>, or null when it has none; asked once every row is in, it
    /// settles first which number columns are counted and which are carried, so that every column's counts carry the same.
    /// </summary>
    internal ColumnCountsBuilder? CountsOf(int field)
    {
        foreach (List<IndexBuilder> builders in _builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                (builder as ColumnCountsBuilder)?.Settle();
            }
        }

        foreach (IndexBuilder builder in _builders[field])
        {
            if (builder is ColumnCountsBuilder counts)
            {
                return counts;
            }
        }

        return null;
    }

    /// <summary>
    /// Writes the path directory of the variant column <paramref name="field"/>, one region from the
    /// sink's position, within the index budget of the file's <paramref name="dataBytes"/>, and adds the
    /// entry that names it: on the column, one run over every block of the file's <paramref name="rows"/>.
    /// </summary>
    internal async ValueTask<IndexSegment> AddVariantDirectoryAsync(
        ISegmentSink sink, int field, VariantDirectory directory, long rows, int blockRows, long dataBytes, CancellationToken cancellationToken)
    {
        byte[] bytes = directory.Within(VariantBudget(dataBytes)).ToBytes();
        IndexSegment region = IndexSegment.Of(sink.Position, bytes, 0);
        await sink.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        _variantBytes += bytes.Length;
        int length = Math.Max(blockRows, 1);
        _entries.Add(new IndexEntry(
            IndexKinds.VariantDirectory, [checked((uint)field)], (ulong)length, [],
            [new IndexRun(0, Blocks(rows, length), [region], [])]));
        return region;
    }

    /// <summary>
    /// Writes the block statistics of the variant column <paramref name="field"/> that can prune, within
    /// what the index budget of the file's <paramref name="dataBytes"/> leaves the variants' indexes, a
    /// region per key and class from the sink's position, and adds the entry that names them; nothing
    /// when none can.
    /// </summary>
    internal async ValueTask AddVariantBlocksAsync(
        ISegmentSink sink, int field, VariantBlockStats.Builder builder, long rows, int blockRows, long dataBytes, CancellationToken cancellationToken)
    {
        int length = Math.Max(blockRows, 1);
        if (builder.Build(checked((int)Blocks(rows, length)), VariantBudget(dataBytes)) is not { } stats)
        {
            return;
        }

        IndexSegment[] regions = new IndexSegment[stats.Keys.Count];
        for (int key = 0; key < regions.Length; key++)
        {
            byte[] bytes = stats.KeyBytes(key);
            regions[key] = IndexSegment.Of(sink.Position, bytes, 0);
            await sink.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            _variantBytes += bytes.Length;
        }

        _entries.Add(new IndexEntry(
            IndexKinds.VariantBlocks, [checked((uint)field)], (ulong)length, stats.OptionBytes(),
            [new IndexRun(0, Blocks(rows, length), regions, [])]));
    }

    /// <summary>The bytes the index budget of <paramref name="dataBytes"/> leaves the variants' indexes still to write.</summary>
    private long VariantBudget(long dataBytes) => Math.Max(0, (Math.Max(dataBytes, BudgetFloor) * _budgetPerMille / 1000) - _variantBytes);

    // What the variants' path directories and block statistics took of the budget so far.
    private long _variantBytes;

    private static uint Blocks(long rows, int length) => checked((uint)((rows + length - 1) / length));

    /// <summary>
    /// The dictionary probe: no payload, one run per maximal range of consecutive
    /// dictionary-encoded chunks. The run is the claim, so a chunk that is not a dictionary lies
    /// between two runs and the reader gets no claim for it.
    /// </summary>
    private void DictProbe(int field, ColumnWriter column, IReadOnlyList<long> chunkRows, int blockRows)
    {
        List<IndexRun> runs = [];
        long first = -1;
        long end = -1;
        int block = 0;
        for (int chunk = 0; chunk < chunkRows.Count; chunk++)
        {
            int start = block;
            block += VortexFileWriter.ChunkBlocks(chunkRows[chunk], blockRows);
            if (column.SchemeAt(start) != ColumnScheme.Dict)
            {
                Flush(runs, first, end);
                first = -1;
                continue;
            }

            if (first < 0)
            {
                first = start;
            }

            end = block;
        }

        Flush(runs, first, end);
        if (runs.Count == 0)
        {
            Abandoned(field, IndexKinds.DictProbe, "no chunk of this column is dictionary-encoded");
            return;
        }

        _entries.Add(new IndexEntry(
            IndexKinds.DictProbe, ColumnPath(field), (ulong)Math.Max(blockRows, 1), [], runs));
        Report(field, IndexKinds.DictProbe, IndexOutcome.Built, null, 0, 0, runs.Count);

        static void Flush(List<IndexRun> runs, long first, long end)
        {
            if (first >= 0)
            {
                runs.Add(new IndexRun((ulong)first, checked((uint)(end - first)), [], []));
            }
        }
    }

    /// <summary>
    /// A column's path: its field for a top-level column, its fields for a nested one, its variant
    /// column's field for a path; empty for the root and for a composite key, whose columns are in its
    /// options.
    /// </summary>
    private uint[] ColumnPath(int field) =>
        _nested?[field] is { } chain ? Unsigned(chain)
        : _variants?[field] is { } path ? [checked((uint)path.Field)]
        : _isTabular && field < _fieldCount ? [checked((uint)field)]
        : [];

    /// <summary>An entry on slot <paramref name="field"/>, which names its path and class when the slot is a path's.</summary>
    private IndexEntry EntryOf(IndexEntry entry, int field) =>
        _variants?[field] is { } path
            ? entry with { VariantPath = Array.ConvertAll(path.Path.Steps, static step => step.Key!), VariantClass = ClassOf(path.Path.Read) }
            : entry;

    /// <summary>Auto's Bloom filter, which gives itself up past its share of the column's bytes; no refusal.</summary>
    private static string? AutoBloom(List<IndexBuilder> builders, int blockRows)
    {
        builders.Add(new BloomBuilder(IndexSpec.Bloom())
        {
            AutoShare = AutoBloomShare,
            BlockRows = blockRows,
        });
        return null;
    }

    /// <summary>The read of one class that takes the values of <paramref name="class"/>.</summary>
    internal static Compute.VariantRead ReadOf(Types.Variants.PathClass @class) => @class switch
    {
        Types.Variants.PathClass.Integer => Compute.VariantRead.AsInt64,
        Types.Variants.PathClass.Double => Compute.VariantRead.AsDouble,
        Types.Variants.PathClass.Boolean => Compute.VariantRead.AsBool,
        Types.Variants.PathClass.Timestamp => Compute.VariantRead.AsTimestamp,
        _ => Compute.VariantRead.AsString,
    };

    /// <summary>The class a read of one class takes.</summary>
    private static Types.Variants.PathClass ClassOf(Compute.VariantRead read) => read switch
    {
        Compute.VariantRead.AsInt64 => Types.Variants.PathClass.Integer,
        Compute.VariantRead.AsDouble => Types.Variants.PathClass.Double,
        Compute.VariantRead.AsBool => Types.Variants.PathClass.Boolean,
        Compute.VariantRead.AsTimestamp => Types.Variants.PathClass.Timestamp,
        _ => Types.Variants.PathClass.String,
    };

    /// <summary>The dtype a read of <paramref name="class"/> gives, nullable, as a path's builders see it.</summary>
    internal static DType ClassType(DTypeArena types, Types.Variants.PathClass @class) => @class switch
    {
        Types.Variants.PathClass.Integer or Types.Variants.PathClass.Timestamp => types.Primitive(PType.I64, Nullability.Nullable),
        Types.Variants.PathClass.Double => types.Primitive(PType.F64, Nullability.Nullable),
        Types.Variants.PathClass.Boolean => types.Bool(Nullability.Nullable),
        _ => types.Utf8(Nullability.Nullable),
    };

    /// <summary>
    /// Credits key <paramref name="key"/> of the variant column <paramref name="field"/> with the bytes of
    /// a chunk's range of its buffers, toward `Auto`'s share for the slots that read it.
    /// </summary>
    internal void AddVariantKeyBytes(int field, string key, long bytes)
    {
        if (_variants is not { } variants)
        {
            return;
        }

        for (int slot = 0; slot < variants.Length; slot++)
        {
            if (variants[slot] is { } path && path.Field == field && string.Equals(path.Path.Steps[0].Key, key, StringComparison.Ordinal))
            {
                _columnBytes[slot] += bytes;
            }
        }
    }

    /// <summary>
    /// Hands rows <paramref name="start"/> to <paramref name="start"/> + <paramref name="count"/> of the variant column at
    /// <paramref name="nodeIndex"/> to the builders of the keys <paramref name="feed"/> holds, each read in its slot's class:
    /// the rows sliced once and every top-level key read in one pass over them (<see cref="Compute.VariantFieldExpr.ApplyKeys"/>),
    /// where a key at a time read every row's dictionary again; a nested path through its own walk.
    /// </summary>
    private void FeedVariant(VariantFeed feed, CanonicalArena arena, int nodeIndex, int start, int count, CountedRows? counted)
    {
        CanonicalArena rows = feed.Rows;
        try
        {
            int variant = CanonicalSlice.SliceAcross(arena, rows, nodeIndex, start, count);
            int keyed = feed.Slots.Length - feed.Nested.Length;
            if (feed.Reads is { } reads)
            {
                Compute.VariantFieldExpr.ApplyKeys(rows, variant, reads, feed.Nodes);
            }

            for (int n = 0; n < feed.Nested.Length; n++)
            {
                feed.Nodes[keyed + n] = feed.Nested[n].Apply(rows, variant);
            }
            for (int k = 0; k < feed.Slots.Length; k++)
            {
                foreach (IndexBuilder builder in _builders[feed.Slots[k]])
                {
                    builder.Counted = counted;
                    builder.Accumulate(rows, feed.Nodes[k], 0, count);
                }
            }
        }
        finally
        {
            rows.ResetKeepingBlocks();
        }
    }

    /// <summary>Groups the shredded keys that feed builders by the variant column they read, for <see cref="Accumulate"/>.</summary>
    private void GroupVariants()
    {
        if (_variants is not { } variants)
        {
            return;
        }

        foreach (VariantFeed? before in _variantFeeds ?? [])
        {
            before?.Release();
        }

        VariantFeed?[] feeds = new VariantFeed?[_fieldCount];
        List<int> slots = [];
        for (int field = 0; field < _fieldCount; field++)
        {
            slots.Clear();
            foreach (bool nested in (bool[])[false, true])
            {
                for (int slot = 0; slot < variants.Length; slot++)
                {
                    if (variants[slot] is { } path && path.Field == field && _builders[slot].Count > 0 && (path.Path.Steps.Length > 1) == nested)
                    {
                        slots.Add(slot);
                    }
                }
            }

            if (slots.Count > 0)
            {
                int[] held = [.. slots];
                int keyed = Array.FindIndex(held, slot => variants[slot]!.Value.Path.Steps.Length > 1) is int first and >= 0 ? first : held.Length;
                Compute.VariantFieldExpr[] paths = Array.ConvertAll(held, slot => variants[slot]!.Value.Path);
                feeds[field] = new VariantFeed(held, keyed == 0 ? null : new Compute.VariantFieldExpr.KeyReads(paths[..keyed]), paths[keyed..], _account);
                feeds[field]!.Split(_keyLanes);
            }
        }

        _variantFeeds = feeds;
    }

    /// <summary>
    /// The shredded keys of one variant column that feed builders: their slots, their paths made ready to be read together,
    /// and the nodes they read into, in an arena of the column's own, so that each variant column feeds its keys on the
    /// thread that ingests it.
    /// </summary>
    private sealed class VariantFeed(int[] slots, Compute.VariantFieldExpr.KeyReads? reads, Compute.VariantFieldExpr[] nested, MemoryAccount account)
    {
        /// <summary>The most groups a column's keys are dealt into: the item that feeds a group holds its number plus one in ten bits.</summary>
        private const int MostKeyGroups = 1022;

        private CanonicalArena? _rows;

        internal int[] Slots { get; } = slots;

        /// <summary>The top-level keys, read together, the first of <see cref="Slots"/>; null for none.</summary>
        internal Compute.VariantFieldExpr.KeyReads? Reads { get; } = reads;

        /// <summary>The nested paths, each read through its own walk, the last of <see cref="Slots"/>.</summary>
        internal Compute.VariantFieldExpr[] Nested { get; } = nested;

        /// <summary>For each key, the node its values were read into in <see cref="Rows"/>.</summary>
        internal int[] Nodes { get; } = new int[slots.Length];

        /// <summary>Where the keys' values are read into before their builders take them, emptied after each batch.</summary>
        internal CanonicalArena Rows => _rows ??= new CanonicalArena(64, account);

        /// <summary>
        /// The groups the top-level keys are written in apart, a key to each in turn (<see cref="FeedKeys"/>); 0 for keys fed
        /// with their column.
        /// </summary>
        internal int Groups { get; private set; }

        // Each group's arena, which its keys' columns are written into, emptied after each batch.
        private CanonicalArena?[] _groupRows = [];

        /// <summary>Deals the top-level keys into at most <paramref name="lanes"/> groups; none below two keys read together.</summary>
        internal void Split(int lanes)
        {
            // A group is numbered in ten bits of the item that feeds it, past the one a group's number is raised by:
            // 1 022 groups at most, whatever the lanes.
            int keyed = Reads?.Paths.Length ?? 0;
            Groups = lanes > 1 && keyed >= 2 ? Math.Min(Math.Min(lanes, keyed), MostKeyGroups) : 0;
            if (_groupRows.Length < Groups)
            {
                Array.Resize(ref _groupRows, Groups);
            }
        }

        /// <summary>Group <paramref name="group"/>'s arena.</summary>
        internal CanonicalArena GroupRows(int group) => _groupRows[group] ??= new CanonicalArena(64, account);

        internal void Release()
        {
            _rows?.Reset();
            _rows = null;
            Reads?.Release();
            for (int g = 0; g < _groupRows.Length; g++)
            {
                _groupRows[g]?.Reset();
                _groupRows[g] = null;
            }
        }
    }

    /// <summary>A composite key's columns, as the entry options carry them; null for a real column.</summary>
    private List<uint[]>? KeyColumns(int field) =>
        _keyFields[field] is { } fields ? [.. Array.ConvertAll(fields, Unsigned)] : null;

    private static uint[] Unsigned(int[] chain) => Array.ConvertAll(chain, f => checked((uint)f));

    /// <summary>
    /// The directory's bytes, or null when there is nothing to list. A directory with no entry is
    /// still written when the policy was the caller's own, since it carries that policy and an
    /// append reads it to index its new blocks the same way; under the default policy it would say
    /// nothing an append would not assume from its absence.
    /// A fragment passes what binds it to the indexed file, along with the payloads' encoding table. Where the entry of
    /// each locating index lies in the bytes goes to <paramref name="located"/> when it is given.
    /// </summary>
    internal byte[]? Directory(long rowCount, FragmentBinding? fragment = null, List<(IndexEntry Entry, int Start, int Length)>? located = null)
    {
        // A file's key index, its variant paths and its columns' sheets and counts ride in the directory whatever the policy
        // asks; a fragment has one whatever it lists.
        if (fragment is null && !Enabled && _preserved is not { Count: > 0 }
            && !_entries.Exists(static entry => entry.Kind is IndexKinds.KeyIndex or IndexKinds.Marks or IndexKinds.VariantPaths or IndexKinds.VariantDirectory
                or IndexKinds.VariantBlocks or IndexKinds.ColumnSheet or IndexKinds.ColumnCounts or IndexKinds.ColumnSketches or IndexKinds.PathCounts))
        {
            return null;
        }

        if (_paged is not null && _pagedNext < _paged.Count)
        {
            throw new InvalidOperationException("The fence pages are written before the directory that names them.");
        }

        bool defaultPolicy = _policy.Default == IndexSpec.Auto && _policy.Columns.Count == 0;
        List<IndexEntry> entries = Merged();
        return entries.Count == 0 && defaultPolicy && _previousEof == 0 && fragment is null
            ? null
            : new IndexDirectory((ulong)rowCount, _previousEof, _policy, entries)
            {
                BudgetPerMille = _budgetPerMille,
                FileLength = (ulong)(fragment?.Length ?? 0),
                FileIdentity = fragment?.Identity,
                FileToken = fragment?.Token,
                FileHash = fragment?.Hash,
                ArrayEncodings = fragment?.Encodings,
            }.ToBytes(located);
    }

    /// <summary>What became of every index the policy asked for.</summary>
    internal IReadOnlyList<IndexWriteReport> Reports => _reports;

    public void Dispose()
    {
        foreach (List<IndexBuilder> builders in _builders)
        {
            foreach (IndexBuilder builder in builders)
            {
                builder.Dispose();
            }
        }

        _payloads?.Dispose();
        _payloads = null;
        _keySlices?.Reset();
        _keySlices = null;
        foreach (VariantFeed? feed in _variantFeeds ?? [])
        {
            feed?.Release();
        }
        _scratch?.Dispose();
        _adopted?.Dispose();
        _adopted = null;
    }
}
