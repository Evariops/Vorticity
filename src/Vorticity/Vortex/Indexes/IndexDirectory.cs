using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO.Hashing;
using System.Text;
using Vorticity.IO;
using Vorticity.Serialization;
using Vorticity.Serialization.Protobuf;

namespace Vorticity.Indexes;

/// <summary>One payload region of a run.</summary>
/// <param name="Offset">Absolute file offset.</param>
/// <param name="Length">Length in bytes.</param>
/// <param name="AlignmentExponent">The region's alignment is <c>1 &lt;&lt; AlignmentExponent</c>.</param>
/// <param name="Checksum">
/// The XXH3-64 of the region's bytes, or null when the directory listed the region without one.
/// </param>
internal readonly record struct IndexSegment(ulong Offset, uint Length, byte AlignmentExponent, ulong? Checksum = null)
{
    /// <summary>A region of <paramref name="bytes"/>, checksummed.</summary>
    /// <param name="offset">Where the bytes were written.</param>
    /// <param name="bytes">The bytes.</param>
    /// <param name="alignmentExponent">Their alignment.</param>
    /// <returns>The region.</returns>
    internal static IndexSegment Of(long offset, ReadOnlySpan<byte> bytes, byte alignmentExponent) =>
        new IndexSegment((ulong)offset, (uint)bytes.Length, alignmentExponent, XxHash3.HashToUInt64(bytes));

    /// <summary>
    /// Whether <paramref name="bytes"/> are the region's: the right length and, when the region is
    /// checksummed, the right hash.
    /// </summary>
    /// <param name="bytes">What a read returned for the region.</param>
    /// <returns><see langword="false"/> for a torn or corrupt region.</returns>
    public bool Holds(ReadOnlySpan<byte> bytes) =>
        bytes.Length == Length && (Checksum is not { } expected || XxHash3.HashToUInt64(bytes) == expected);
}

/// <summary>One immutable run: the filters or keys that cover a contiguous range of blocks.</summary>
/// <param name="FirstBlock">The first block covered.</param>
/// <param name="BlockCount">How many consecutive blocks.</param>
/// <param name="Payload">The file regions, in kind-defined order.</param>
/// <param name="PayloadDTypes">
/// The FlatBuffers-serialized <c>DType</c> of each payload array, parallel to
/// <paramref name="Payload"/>; empty for a kind whose payload is not an array.
/// </param>
/// <param name="EntryCount">
/// The entries of a locating run, so that a cursor's <c>EntryCount</c> and <c>Explain</c> cost no
/// payload read; <c>0</c> for a skipping kind.
/// </param>
/// <param name="Options">
/// Kind-defined bytes for this run alone: the per-segment bounds of a locating run's blocked
/// payload; empty otherwise.
/// </param>
internal sealed record IndexRun(
    ulong FirstBlock,
    uint BlockCount,
    IReadOnlyList<IndexSegment> Payload,
    IReadOnlyList<byte[]> PayloadDTypes,
    ulong EntryCount = 0,
    byte[]? Options = null)
{
    /// <summary>The run's options, never null.</summary>
    public ReadOnlySpan<byte> OptionBytes => Options ?? [];

    /// <summary>One past the last block covered.</summary>
    public ulong EndBlock => FirstBlock + BlockCount;

    /// <summary>
    /// Where the run's bytes are read: 0 for the file's own directory, then one per fragment
    /// attached at the open, in the order they were given.
    /// </summary>
    /// <remarks>
    /// Every offset a run holds counts from the start of its origin: its payload regions, and the
    /// fence pages and filter-tree children its payload points at. That is what makes a fragment the
    /// same bytes wherever it is stored, and why a reader keeps the origin rather than rebasing the
    /// run: the offsets inside a payload cannot be moved without rewriting it.
    /// </remarks>
    internal int Origin { get; init; }
}

/// <summary>One index over one column.</summary>
/// <param name="Kind">The kind name (<see cref="IndexKinds"/>).</param>
/// <param name="ColumnPath">Field indices from the root struct; empty for the root column.</param>
/// <param name="BlockLength">Rows per block: the zone length.</param>
/// <param name="Options">Kind-defined, self-versioned bytes.</param>
/// <param name="Runs">In block order, disjoint.</param>
internal sealed record IndexEntry(
    string Kind,
    IReadOnlyList<uint> ColumnPath,
    ulong BlockLength,
    byte[] Options,
    IReadOnlyList<IndexRun> Runs)
{
    /// <summary>
    /// The keys of the path into the variant column <see cref="ColumnPath"/> names that the entry
    /// indexes, its values read as <see cref="VariantClass"/>; null for an entry on a column. A reader
    /// older than paths skips both fields, and sees an entry on a variant column, which no kind
    /// supports, so it uses none.
    /// </summary>
    internal IReadOnlyList<string>? VariantPath { get; init; }

    /// <summary>The class the path's values are read as, one entry per class; null for an entry on a column.</summary>
    internal Types.Variants.PathClass? VariantClass { get; init; }

    /// <summary>
    /// The bytes the index wrote, every region its runs name, a Bloom filter's tree whole, as its writer counted them; 0 where
    /// they are its runs' payloads alone, or unknown. Not in the directory: the table of contents says it.
    /// </summary>
    internal long WrittenBytes { get; init; }
}

/// <summary>
/// The index directory of one file: a single postscript metadata entry whose segment is this
/// message behind one version byte, pointing at runs that are file regions no layout references and
/// no footer lists.
/// </summary>
/// <remarks>
/// It rides in a metadata entry because that is the one place a strict reader tolerates something it
/// does not know -- an unknown aggregate or layout id would fail its open -- so a reader that never
/// asks for the key never touches a byte of an index. An index is only a hint, and the read rules
/// say so in code: a directory whose row count disagrees with the file, or whose trailing checksum
/// does not match its bytes, is ignored whole; an entry whose kind is unknown, whose options do not
/// parse, or whose runs overlap or leave the file is ignored alone. Nothing here ever fails the
/// open, so the worst a lying index can cost is pruning. Every payload region carries the hash of
/// its bytes as well, since a filter read back as zeroes would be well formed and would drop rows.
/// </remarks>
/// <param name="RowCount">The file's row count when the directory was written.</param>
/// <param name="PreviousEof">The file length before the append that wrote it; 0 for a first write.</param>
/// <param name="Policy">The policy the file was written under, so an append needs no options.</param>
/// <param name="Entries">The indexes that survived their reader-side checks.</param>
internal sealed record IndexDirectory(
    ulong RowCount,
    ulong PreviousEof,
    WritePolicy Policy,
    IReadOnlyList<IndexEntry> Entries)
{
    /// <summary>The postscript metadata key the directory is stored under.</summary>
    public const string MetadataKey = "vorticity.index";

    /// <summary>A file row count a reader that opens no footer does not know: the directory's own stands.</summary>
    internal const ulong UnknownRows = ulong.MaxValue;

    /// <summary>The version this library writes and reads: checksummed.</summary>
    internal const byte FormatVersion = 2;

    /// <summary>The trailer of a version 2 directory: the XXH3-64 of the bytes before it.</summary>
    private const int ChecksumSize = sizeof(ulong);

    /// <summary>The default index budget, which is not written.</summary>
    internal const int DefaultBudgetPerMille = 100;

    /// <summary>
    /// The share of the data bytes the file's indexes were allowed, in parts per thousand, so that
    /// an append without options builds under the same budget (field 6; absent means the default).
    /// </summary>
    public int BudgetPerMille { get; init; } = DefaultBudgetPerMille;

    /// <summary>For a fragment: the length of the file it indexes (field 7); 0 in a file's own directory.</summary>
    public ulong FileLength { get; init; }

    /// <summary>
    /// For a fragment: the identity of the version of the file it indexes (field 10), the binding a
    /// reader checks without reading the file; null for a file written without one.
    /// </summary>
    public Guid? FileIdentity { get; init; }

    /// <summary>
    /// For a fragment: the store's token for the file when it was indexed (field 11), an opaque
    /// string -- on a file system, its length and modification time. The binding of a file without
    /// an identity, and a heuristic there.
    /// </summary>
    public string? FileToken { get; init; }

    /// <summary>
    /// For a fragment: the XXH3-128 of the file's bytes, when the indexer knew it (field 12). No
    /// reader computes it; <c>vxdump --verify</c> does.
    /// </summary>
    public UInt128? FileHash { get; init; }

    /// <summary>
    /// For a fragment: the array encodings its payloads name, by index (field 9) -- a fragment's
    /// payloads cannot use the data file's footer, which it does not rewrite.
    /// </summary>
    public IReadOnlyList<string>? ArrayEncodings { get; init; }

    // Field numbers, spelled once.
    private const int DirVersion = 1;
    private const int DirRowCount = 2;
    private const int DirPreviousEof = 3;
    private const int DirPolicy = 4;
    private const int DirEntries = 5;
    private const int DirBudget = 6;
    private const int DirFileLength = 7;

    // Field 8 is retired and never reused; a reader skips it like any unknown field.
    private const int DirArrayEncodings = 9;
    private const int DirFileIdentity = 10;
    private const int DirFileToken = 11;
    private const int DirFileHash = 12;
    private const int EntryKind = 1;
    private const int EntryColumnPath = 2;
    private const int EntryBlockLen = 3;
    private const int EntryOptions = 4;
    private const int EntryRuns = 5;
    private const int EntryVariantPath = 6;
    private const int EntryVariantClass = 7;
    private const int RunFirstBlock = 1;
    private const int RunBlockCount = 2;
    private const int RunPayload = 3;
    private const int RunPayloadDType = 4;
    private const int RunEntryCount = 5;
    private const int RunOptions = 6;
    private const int SegOffset = 1;
    private const int SegLength = 2;
    private const int SegAlignment = 3;
    private const int SegChecksum = 4;
    private const int PolicyDefault = 1;
    private const int PolicyColumns = 2;
    private const int PolicyKeys = 3;
    private const int ColumnKeyPaths = 10;
    private const int ColumnPath = 1;
    private const int ColumnKind = 2;
    private const int ColumnFpp = 3;
    private const int ColumnResolutions = 4;
    private const int ColumnMaxBlocks = 5;
    private const int ColumnMinDistinct = 6;
    private const int ColumnHash = 7;
    private const int ColumnCaseInsensitive = 8;
    private const int ColumnSegmentEntries = 9;

    /// <summary>
    /// Whether the budget may abandon this index (<c>IndexPolicy.AsRequired</c>). It is stored
    /// because an append reuses the directory's policy rather than being told one again: a
    /// requirement that did not survive the round trip would hold for the first write and quietly
    /// stop holding for every one after it.
    /// </summary>
    private const int ColumnRequired = 11;

    /// <summary>The key as UTF-8, for <c>VortexFile.TryGetMetadataIndex</c>.</summary>
    internal static ReadOnlySpan<byte> MetadataKeyUtf8 => "vorticity.index"u8;

    /// <summary>Serializes the directory: the version byte, then the message.</summary>
    /// <returns>The segment's bytes.</returns>
    public byte[] ToBytes() => ToBytes(null);

    /// <summary>
    /// <see cref="ToBytes()"/>, noting in <paramref name="located"/>, when it is given, where the message of each entry of a
    /// locating index lies in the bytes (<see cref="IndexKinds.Locates"/>): what a table of contents names, so that a lookup
    /// reads the entries on its columns alone (<see cref="TryParseEntry"/>), where the whole directory of a day's object held
    /// every chunk of the synopsis tables it carried then.
    /// </summary>
    /// <param name="located">Where each such entry's message lies: its start in the bytes, and its length.</param>
    /// <returns>The segment's bytes, the same with or without <paramref name="located"/>.</returns>
    internal byte[] ToBytes(List<(IndexEntry Entry, int Start, int Length)>? located)
    {
        ProtoWriter writer = new ProtoWriter();
        try
        {
            writer.WriteRawBytes([FormatVersion]);
            writer.WriteUInt32Always(DirVersion, FormatVersion);
            writer.WriteUInt64Always(DirRowCount, RowCount);
            writer.WriteUInt64(DirPreviousEof, PreviousEof);
            using (ProtoWriter.MessageScope policy = writer.BeginMessage(DirPolicy))
            {
                WritePolicyBody(ref writer, Policy);
            }

            foreach (IndexEntry entry in Entries)
            {
                // A locating index's entry written whole first, its place then known: no message is open, so none of the
                // bytes written moves after.
                if (located is not null && IndexKinds.Locates(entry.Kind))
                {
                    byte[] message = EntryBytes(entry);
                    writer.WriteBytesAlways(DirEntries, message);
                    located.Add((entry, writer.WrittenSpan.Length - message.Length, message.Length));
                    continue;
                }

                using ProtoWriter.MessageScope scope = writer.BeginMessage(DirEntries);
                WriteEntry(ref writer, entry);
            }

            if (BudgetPerMille != DefaultBudgetPerMille)
            {
                writer.WriteUInt32Always(DirBudget, (uint)Math.Max(BudgetPerMille, 0));
            }

            writer.WriteUInt64(DirFileLength, FileLength);
            foreach (string id in ArrayEncodings ?? [])
            {
                writer.WriteStringAlways(DirArrayEncodings, id);
            }

            Span<byte> sixteen = stackalloc byte[16];
            if (FileIdentity is { } identity)
            {
                identity.TryWriteBytes(sixteen);
                writer.WriteBytesAlways(DirFileIdentity, sixteen);
            }

            if (FileToken is { } token)
            {
                writer.WriteStringAlways(DirFileToken, token);
            }

            if (FileHash is { } hash)
            {
                BinaryPrimitives.WriteUInt128LittleEndian(sixteen, hash);
                writer.WriteBytesAlways(DirFileHash, sixteen);
            }

            ReadOnlySpan<byte> body = writer.WrittenSpan;
            byte[] bytes = new byte[body.Length + ChecksumSize];
            body.CopyTo(bytes);
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(body.Length), XxHash3.HashToUInt64(body));
            return bytes;
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// A policy on its own, in the bytes a directory stores it in: what a dataset records in its
    /// commits, so that every writer of the dataset builds the indexes it was given.
    /// </summary>
    /// <param name="policy">The policy.</param>
    /// <returns>The bytes, the same for the same policy.</returns>
    internal static byte[] PolicyBytes(WritePolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ProtoWriter writer = new ProtoWriter();
        try
        {
            WritePolicyBody(ref writer, policy);
            return writer.WrittenSpan.ToArray();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>
    /// The policy <see cref="PolicyBytes"/> wrote, or <see cref="WritePolicy.None"/> for no bytes or
    /// bytes that do not read: a policy only asks for indexes, so one that does not read costs them,
    /// never the commit that carries it.
    /// </summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The policy.</returns>
    internal static WritePolicy PolicyOf(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
        {
            return WritePolicy.None;
        }

        try
        {
            return ReadPolicy(new ProtoReader(bytes));
        }
        catch (VortexFormatException)
        {
            return WritePolicy.None;
        }
    }

    private static void WritePolicyBody(ref ProtoWriter writer, WritePolicy policy)
    {
        using (ProtoWriter.MessageScope fallback = writer.BeginMessage(PolicyDefault))
        {
            WriteColumnPolicy(ref writer, string.Empty, policy.Default);
        }

        // Ordinal order, so that the same policy always serializes to the same bytes.
        List<string> paths = [.. policy.Columns.Keys];
        paths.Sort(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            using ProtoWriter.MessageScope column = writer.BeginMessage(PolicyColumns);
            WriteColumnPolicy(ref writer, path, policy.Columns[path]);
        }

        // Composite keys in the order they were declared: the order is part of the policy.
        foreach (CompositeKeyPolicy key in policy.Keys)
        {
            using ProtoWriter.MessageScope scope = writer.BeginMessage(PolicyKeys);
            WriteColumnPolicy(ref writer, string.Empty, key.Policy);
            foreach (string path in key.Paths)
            {
                writer.WriteStringAlways(ColumnKeyPaths, path);
            }
        }
    }

    /// <remarks>
    /// An option at its default is not written: the defaults are the reader's as much as the
    /// writer's, so an absent field reads back as the default. `min_distinct` is the one option
    /// whose zero is a request rather than an absence, so it goes out whenever it differs from its
    /// default.
    /// </remarks>
    private static void WriteColumnPolicy(ref ProtoWriter writer, string path, IndexSpec policy)
    {
        writer.WriteString(ColumnPath, path);
        writer.WriteUInt32(ColumnKind, (uint)policy.Kind);
        WriteIfNot(ref writer, ColumnFpp, policy.FalsePositivePpm, IndexSpec.DefaultFalsePositivePpm);
        WriteIfNot(ref writer, ColumnResolutions, policy.Resolutions, IndexSpec.DefaultResolutions);
        WriteIfNot(ref writer, ColumnMaxBlocks, policy.MaxBlocks, IndexSpec.DefaultMaxBlocks);
        if (policy.MinDistinct != IndexSpec.DefaultMinDistinct)
        {
            writer.WriteUInt32Always(ColumnMinDistinct, (uint)policy.MinDistinct);
        }

        writer.WriteUInt32(ColumnHash, (uint)policy.Hash);
        writer.WriteBool(ColumnCaseInsensitive, policy.CaseInsensitive);
        WriteIfNot(ref writer, ColumnSegmentEntries, policy.SegmentEntries, IndexSpec.DefaultSegmentEntries);
        writer.WriteBool(ColumnRequired, policy.Required);
    }

    private static void WriteIfNot(ref ProtoWriter writer, int field, int value, int fallback)
    {
        if (value != fallback)
        {
            writer.WriteUInt32Always(field, (uint)value);
        }
    }

    /// <summary>The message of <paramref name="entry"/> alone, as a directory holds it.</summary>
    private static byte[] EntryBytes(IndexEntry entry)
    {
        ProtoWriter writer = new ProtoWriter();
        try
        {
            WriteEntry(ref writer, entry);
            return writer.WrittenSpan.ToArray();
        }
        finally
        {
            writer.Dispose();
        }
    }

    private static void WriteEntry(ref ProtoWriter writer, IndexEntry entry)
    {
        writer.WriteString(EntryKind, entry.Kind);
        foreach (uint field in entry.ColumnPath)
        {
            writer.WriteUInt32Always(EntryColumnPath, field);
        }

        writer.WriteUInt64Always(EntryBlockLen, entry.BlockLength);
        writer.WriteBytes(EntryOptions, entry.Options);
        foreach (string key in entry.VariantPath ?? [])
        {
            writer.WriteBytesAlways(EntryVariantPath, Encoding.UTF8.GetBytes(key));
        }

        if (entry.VariantClass is { } @class)
        {
            writer.WriteUInt32Always(EntryVariantClass, (uint)@class);
        }

        foreach (IndexRun run in entry.Runs)
        {
            using ProtoWriter.MessageScope scope = writer.BeginMessage(EntryRuns);
            writer.WriteUInt64Always(RunFirstBlock, run.FirstBlock);
            writer.WriteUInt32Always(RunBlockCount, run.BlockCount);
            foreach (IndexSegment segment in run.Payload)
            {
                WriteSegment(ref writer, RunPayload, segment);
            }

            foreach (byte[] dtype in run.PayloadDTypes)
            {
                writer.WriteBytesAlways(RunPayloadDType, dtype);
            }

            writer.WriteUInt64(RunEntryCount, run.EntryCount);
            writer.WriteBytes(RunOptions, run.OptionBytes);
        }
    }

    /// <summary>
    /// Parses a directory, keeping only what checks out: a stale or torn directory is refused whole,
    /// and an entry that does not hold up is dropped on its own.
    /// </summary>
    /// <param name="bytes">The metadata segment.</param>
    /// <param name="fileRowCount">
    /// The file's own row count, or <see cref="UnknownRows"/> for a reader that opens no footer and
    /// reads an object no one appends to, whose directory's own count then stands.
    /// </param>
    /// <param name="dataEnd">
    /// The first byte a run may not reach: the footer's start. A run segment lies inside the file
    /// and before the footer, or its entry is ignored.
    /// </param>
    /// <param name="directory">The directory, holding only the entries that passed.</param>
    /// <param name="reason">Why the whole directory was refused, when it was.</param>
    /// <returns>
    /// Whether the directory is usable. <see langword="false"/> is never an error: the file reads
    /// exactly as if it carried no index.
    /// </returns>
    public static bool TryParse(
        ReadOnlySpan<byte> bytes, ulong fileRowCount, ulong dataEnd,
        out IndexDirectory? directory, out string? reason) =>
        TryParse(bytes, fileRowCount, dataEnd, null, out directory, out reason);

    /// <summary>
    /// <see cref="TryParse(ReadOnlySpan{byte}, ulong, ulong, out IndexDirectory?, out string?)"/>, keeping only the entries on
    /// the columns <paramref name="columns"/> says yes of, by the first field of their path from the root, those on the root
    /// itself by <see cref="RootColumn"/>, every one when it is null: an entry on another column is passed over before its
    /// runs are read.
    /// </summary>
    /// <param name="bytes">The metadata segment.</param>
    /// <param name="fileRowCount">The file's own row count, or <see cref="UnknownRows"/>.</param>
    /// <param name="dataEnd">The first byte a run may not reach: the footer's start.</param>
    /// <param name="columns">Whether an entry on the column of this field of the root, or on the root, is kept; null for every entry.</param>
    /// <param name="directory">The directory, holding only the entries that passed.</param>
    /// <param name="reason">Why the whole directory was refused, when it was.</param>
    /// <returns>Whether the directory is usable.</returns>
    public static bool TryParse(
        ReadOnlySpan<byte> bytes, ulong fileRowCount, ulong dataEnd, Func<uint, bool>? columns,
        out IndexDirectory? directory, out string? reason)
    {
        directory = null;
        if (bytes.IsEmpty || bytes[0] != FormatVersion)
        {
            reason = bytes.IsEmpty
                ? "the directory segment is empty"
                : $"directory format version {bytes[0]} is not the {FormatVersion} this reader knows";
            return false;
        }

        // The trailer first, so that a torn or corrupt directory is refused before a byte of it is
        // believed: the row count alone cannot tell one apart from a sound directory.
        if (bytes.Length < 1 + ChecksumSize
            || XxHash3.HashToUInt64(bytes[..^ChecksumSize]) != BinaryPrimitives.ReadUInt64LittleEndian(bytes[^ChecksumSize..]))
        {
            reason = "the directory's checksum does not match its bytes: it is torn or corrupt";
            return false;
        }

        try
        {
            return TryParseBody(bytes[1..^ChecksumSize], FormatVersion, fileRowCount, dataEnd, columns, out directory, out reason);
        }
        catch (VortexFormatException e)
        {
            // A malformed message is only a malformed hint: the directory is ignored and the file
            // is read without it. The reason carries the parser's words.
            reason = "the directory does not parse: " + e.Message;
            directory = null;
            return false;
        }
    }

    private static bool TryParseBody(
        ReadOnlySpan<byte> body, byte expectedVersion, ulong fileRowCount, ulong dataEnd, Func<uint, bool>? columns,
        out IndexDirectory? directory, out string? reason)
    {
        directory = null;
        ProtoReader reader = new ProtoReader(body);
        uint version = 0;
        ulong rowCount = 0;
        ulong previousEof = 0;
        WritePolicy policy = WritePolicy.None;
        List<IndexEntry> entries = [];
        uint budget = DefaultBudgetPerMille;
        ulong fileLength = 0;
        Guid? identity = null;
        string? token = null;
        UInt128? hash = null;
        List<string>? encodings = null;
        while (reader.TryReadTag(out int field, out ProtoWireType wire))
        {
            switch (field)
            {
                case DirBudget when wire == ProtoWireType.Varint:
                    budget = reader.ReadVarint32();
                    break;
                case DirFileLength when wire == ProtoWireType.Varint:
                    fileLength = reader.ReadVarint();
                    break;
                case DirArrayEncodings when wire == ProtoWireType.LengthDelimited:
                    (encodings ??= []).Add(Encoding.UTF8.GetString(reader.ReadLengthDelimited()));
                    break;
                case DirFileIdentity when wire == ProtoWireType.LengthDelimited:
                    ReadOnlySpan<byte> value = reader.ReadLengthDelimited();
                    identity = value.Length == 16 ? new Guid(value) : null;
                    break;
                case DirFileToken when wire == ProtoWireType.LengthDelimited:
                    token = Encoding.UTF8.GetString(reader.ReadLengthDelimited());
                    break;
                case DirFileHash when wire == ProtoWireType.LengthDelimited:
                    ReadOnlySpan<byte> digest = reader.ReadLengthDelimited();
                    hash = digest.Length == 16 ? BinaryPrimitives.ReadUInt128LittleEndian(digest) : null;
                    break;
                case DirVersion when wire == ProtoWireType.Varint:
                    version = reader.ReadVarint32();
                    break;
                case DirRowCount when wire == ProtoWireType.Varint:
                    rowCount = reader.ReadVarint();
                    break;
                case DirPreviousEof when wire == ProtoWireType.Varint:
                    previousEof = reader.ReadVarint();
                    break;
                case DirPolicy when wire == ProtoWireType.LengthDelimited:
                    policy = ReadPolicy(reader.ReadMessage());
                    break;
                case DirEntries when wire == ProtoWireType.LengthDelimited:
                    if (TryReadEntry(reader.ReadMessage(), columns, out IndexEntry? entry))
                    {
                        entries.Add(entry!);
                    }

                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        if (version != expectedVersion)
        {
            reason = $"the directory declares version {version}, not the {expectedVersion} of its first byte";
            return false;
        }

        if (fileRowCount != UnknownRows && rowCount != fileRowCount)
        {
            reason = $"the directory was written for {rowCount} rows and the file has {fileRowCount}: " +
                "a stale directory after a failed append proves nothing";
            return false;
        }

        List<IndexEntry> kept = new List<IndexEntry>(entries.Count);
        foreach (IndexEntry entry in entries)
        {
            if (RunsAreSound(entry, dataEnd))
            {
                kept.Add(entry);
            }
        }

        directory = new IndexDirectory(rowCount, previousEof, policy, kept)
        {
            BudgetPerMille = (int)Math.Min(budget, int.MaxValue),
            FileLength = fileLength,
            FileIdentity = identity,
            FileToken = token,
            FileHash = hash,
            ArrayEncodings = encodings,
        };
        reason = null;
        return true;
    }

    /// <summary>
    /// Runs disjoint and in order, each segment inside the file, before the footer and no longer
    /// than one read takes, and a payload wherever the kind needs one. A failure costs that one
    /// entry, never the file.
    /// </summary>
    /// <remarks>
    /// A run's blocks name rows that every reader counts in a <see langword="long"/>: a run whose last
    /// block wraps, or whose rows pass a long, names rows no file holds, and is refused here so that
    /// no reader multiplies its way to an overflow.
    /// </remarks>
    private static bool RunsAreSound(IndexEntry entry, ulong dataEnd)
    {
        bool needsPayload = IndexKinds.HasPayload(entry.Kind);
        ulong mostBlocks = entry.BlockLength == 0 ? ulong.MaxValue : (ulong)long.MaxValue / entry.BlockLength;
        ulong nextBlock = 0;
        foreach (IndexRun run in entry.Runs)
        {
            if (run.BlockCount == 0 || run.FirstBlock < nextBlock
                || run.EndBlock < run.FirstBlock || run.EndBlock > mostBlocks)
            {
                return false;
            }

            if (needsPayload && run.Payload.Count == 0)
            {
                return false;
            }

            if (run.PayloadDTypes.Count != 0 && run.PayloadDTypes.Count != run.Payload.Count)
            {
                return false;
            }

            foreach (IndexSegment segment in run.Payload)
            {
                ulong end = segment.Offset + segment.Length;
                if (end < segment.Offset || end > dataEnd || segment.AlignmentExponent > 16
                    || segment.Length > SegmentIo.MaxSegmentLength)
                {
                    return false;
                }
            }

            nextBlock = run.EndBlock;
        }

        return true;
    }

    /// <summary>
    /// The entry the message <paramref name="bytes"/> holds, as a directory read whole keeps it (<see cref="ToBytes(List{ValueTuple{IndexEntry, int, int}}?)"/>):
    /// false when it does not parse, is of a kind this library does not know, or has runs that are not sound before
    /// <paramref name="dataEnd"/>, which costs the entry alone, never the file.
    /// </summary>
    internal static bool TryParseEntry(ReadOnlySpan<byte> bytes, ulong dataEnd, [NotNullWhen(true)] out IndexEntry? entry)
    {
        try
        {
            if (TryReadEntry(new ProtoReader(bytes), null, out IndexEntry? read) && read is not null && RunsAreSound(read, dataEnd))
            {
                entry = read;
                return true;
            }
        }
        catch (VortexFormatException)
        {
            // A message the protobuf reader refuses deep in its fields: the entry, never the file.
            entry = null;
            return false;
        }

        entry = null;
        return false;
    }

    private static bool TryReadEntry(ProtoReader reader, Func<uint, bool>? columns, out IndexEntry? entry)
    {
        entry = null;

        // An entry on a column its reader asks nothing of is passed over before its runs are read: a lookup of one
        // column's values parsed every index of the object, a list of segments a run, the most a question that leaves
        // an identifier out allocated.
        if (columns is not null && !OnColumn(reader, columns))
        {
            return false;
        }

        string? kind = null;
        List<uint> path = [];
        ulong blockLength = 0;
        byte[] options = [];
        List<IndexRun> runs = [];
        List<string>? variantPath = null;
        uint? variantClass = null;
        while (reader.TryReadTag(out int field, out ProtoWireType wire))
        {
            switch (field)
            {
                case EntryKind when wire == ProtoWireType.LengthDelimited:
                    kind = Encoding.UTF8.GetString(reader.ReadLengthDelimited());
                    break;
                case EntryVariantPath when wire == ProtoWireType.LengthDelimited:
                    (variantPath ??= []).Add(Encoding.UTF8.GetString(reader.ReadLengthDelimited()));
                    break;
                case EntryVariantClass when wire == ProtoWireType.Varint:
                    variantClass = reader.ReadVarint32();
                    break;
                case EntryColumnPath when wire == ProtoWireType.Varint:
                    path.Add(reader.ReadVarint32());
                    break;
                case EntryColumnPath when wire == ProtoWireType.LengthDelimited:
                    // A packed repeated field: protobuf readers must accept both forms.
                    ProtoReader packed = reader.ReadMessage();
                    while (!packed.End)
                    {
                        path.Add(packed.ReadVarint32());
                    }

                    break;
                case EntryBlockLen when wire == ProtoWireType.Varint:
                    blockLength = reader.ReadVarint();
                    break;
                case EntryOptions when wire == ProtoWireType.LengthDelimited:
                    options = reader.ReadLengthDelimited().ToArray();
                    break;
                case EntryRuns when wire == ProtoWireType.LengthDelimited:
                    runs.Add(ReadRun(reader.ReadMessage()));
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        // An unknown kind is ignored, not rejected: a newer writer's index costs an older reader
        // nothing but the bytes it does not read.
        if (kind is null || !IndexKinds.IsKnown(kind) || blockLength == 0)
        {
            return false;
        }

        // A path names its class, and a class its path: one without the other is no entry this library wrote.
        if ((variantPath is null) != (variantClass is null) || variantClass > (uint)Types.Variants.PathClass.Other)
        {
            return false;
        }

        entry = new IndexEntry(kind, path, blockLength, options, runs)
        {
            VariantPath = variantPath,
            VariantClass = (Types.Variants.PathClass?)variantClass,
        };
        return true;
    }

    /// <summary>
    /// The column <c>TryParse</c> asks its predicate of for an entry on the root itself, a table of a synopsis or the
    /// chunks' directory: a reader that asks only of some columns says whether it wants them too.
    /// </summary>
    internal const uint RootColumn = uint.MaxValue;

    /// <summary>Whether the entry the message holds lies on a column <paramref name="columns"/> keeps, by the first field of its path, or on the root.</summary>
    private static bool OnColumn(ProtoReader reader, Func<uint, bool> columns)
    {
        while (reader.TryReadTag(out int field, out ProtoWireType wire))
        {
            switch (field)
            {
                case EntryColumnPath when wire == ProtoWireType.Varint:
                    return columns(reader.ReadVarint32());
                case EntryColumnPath when wire == ProtoWireType.LengthDelimited:
                    ProtoReader packed = reader.ReadMessage();
                    return columns(packed.End ? RootColumn : packed.ReadVarint32());
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        return columns(RootColumn);
    }

    private static IndexRun ReadRun(ProtoReader reader)
    {
        ulong first = 0;
        uint count = 0;
        ulong entries = 0;
        byte[]? options = null;
        List<IndexSegment> payload = [];
        List<byte[]> dtypes = [];
        while (reader.TryReadTag(out int field, out ProtoWireType wire))
        {
            switch (field)
            {
                case RunFirstBlock when wire == ProtoWireType.Varint:
                    first = reader.ReadVarint();
                    break;
                case RunBlockCount when wire == ProtoWireType.Varint:
                    count = reader.ReadVarint32();
                    break;
                case RunPayload when wire == ProtoWireType.LengthDelimited:
                    payload.Add(ReadSegment(reader.ReadMessage()));
                    break;
                case RunPayloadDType when wire == ProtoWireType.LengthDelimited:
                    dtypes.Add(reader.ReadLengthDelimited().ToArray());
                    break;
                case RunEntryCount when wire == ProtoWireType.Varint:
                    entries = reader.ReadVarint();
                    break;
                case RunOptions when wire == ProtoWireType.LengthDelimited:
                    options = reader.ReadLengthDelimited().ToArray();
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        return new IndexRun(first, count, payload, dtypes, entries, options);
    }

    /// <summary>The bytes <see cref="WriteSegment"/> writes for <paramref name="segment"/>, its tag and length included.</summary>
    /// <param name="segment">The region.</param>
    internal static int SegmentBytes(IndexSegment segment)
    {
        int body = 1 + Varint.Size(segment.Offset)
            + 1 + Varint.Size(segment.Length)
            + (segment.AlignmentExponent == 0 ? 0 : 1 + Varint.Size(segment.AlignmentExponent))
            + (segment.Checksum is null ? 0 : 1 + sizeof(ulong));
        return 1 + Varint.Size((ulong)body) + body;
    }

    /// <summary>Writes a region as a <c>Segment</c> message in field <paramref name="field"/>.</summary>
    /// <param name="writer">The writer.</param>
    /// <param name="field">The enclosing message's field.</param>
    /// <param name="segment">The region.</param>
    internal static void WriteSegment(ref ProtoWriter writer, int field, IndexSegment segment)
    {
        using ProtoWriter.MessageScope payload = writer.BeginMessage(field);
        writer.WriteUInt64Always(SegOffset, segment.Offset);
        writer.WriteUInt32Always(SegLength, segment.Length);
        writer.WriteUInt32(SegAlignment, segment.AlignmentExponent);
        if (segment.Checksum is { } checksum)
        {
            writer.WriteFixed64Always(SegChecksum, checksum);
        }
    }

    /// <summary>Reads a <c>Segment</c> message.</summary>
    /// <param name="reader">The message's reader.</param>
    internal static IndexSegment ReadSegment(ProtoReader reader)
    {
        ulong offset = 0;
        uint length = 0;
        uint alignment = 0;
        ulong? checksum = null;
        while (reader.TryReadTag(out int field, out ProtoWireType wire))
        {
            switch (field)
            {
                case SegOffset when wire == ProtoWireType.Varint:
                    offset = reader.ReadVarint();
                    break;
                case SegLength when wire == ProtoWireType.Varint:
                    length = reader.ReadVarint32();
                    break;
                case SegAlignment when wire == ProtoWireType.Varint:
                    alignment = reader.ReadVarint32();
                    break;
                case SegChecksum when wire == ProtoWireType.Fixed64:
                    checksum = reader.ReadFixed64();
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        // An exponent past a byte is out of range; RunsAreSound refuses anything above 16, so
        // saturating here cannot turn a bad value into an accepted one.
        return new IndexSegment(offset, length, (byte)Math.Min(alignment, byte.MaxValue), checksum);
    }

    private static WritePolicy ReadPolicy(ProtoReader reader)
    {
        IndexSpec fallback = IndexSpec.None;
        Dictionary<string, IndexSpec> columns = new Dictionary<string, IndexSpec>(StringComparer.Ordinal);
        List<CompositeKeyPolicy> keys = [];
        while (reader.TryReadTag(out int field, out ProtoWireType wire))
        {
            switch (field)
            {
                case PolicyDefault when wire == ProtoWireType.LengthDelimited:
                    fallback = ReadColumnPolicy(reader.ReadMessage(), out _, out _);
                    break;
                case PolicyColumns when wire == ProtoWireType.LengthDelimited:
                    IndexSpec column = ReadColumnPolicy(reader.ReadMessage(), out string path, out _);
                    if (path.Length > 0)
                    {
                        columns[path] = column;
                    }

                    break;
                case PolicyKeys when wire == ProtoWireType.LengthDelimited:
                    IndexSpec key = ReadColumnPolicy(reader.ReadMessage(), out _, out List<string> paths);
                    if (paths.Count >= 2 && key.Kind == IndexPolicyKind.SortedRuns)
                    {
                        keys.Add(new CompositeKeyPolicy(paths, key));
                    }

                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        return WritePolicy.FromStored(fallback, columns, keys);
    }

    private static IndexSpec ReadColumnPolicy(ProtoReader reader, out string path, out List<string> keyPaths)
    {
        path = string.Empty;
        keyPaths = [];
        uint kind = 0;
        uint fpp = 0;
        uint resolutions = 0;
        uint maxBlocks = 0;
        long minDistinct = -1;
        uint hash = 0;
        uint segmentEntries = 0;
        bool caseInsensitive = false;
        bool required = false;
        while (reader.TryReadTag(out int field, out ProtoWireType wire))
        {
            switch (field)
            {
                case ColumnPath when wire == ProtoWireType.LengthDelimited:
                    path = Encoding.UTF8.GetString(reader.ReadLengthDelimited());
                    break;
                case ColumnKind when wire == ProtoWireType.Varint:
                    kind = reader.ReadVarint32();
                    break;
                case ColumnFpp when wire == ProtoWireType.Varint:
                    fpp = reader.ReadVarint32();
                    break;
                case ColumnResolutions when wire == ProtoWireType.Varint:
                    resolutions = reader.ReadVarint32();
                    break;
                case ColumnMaxBlocks when wire == ProtoWireType.Varint:
                    maxBlocks = reader.ReadVarint32();
                    break;
                case ColumnMinDistinct when wire == ProtoWireType.Varint:
                    minDistinct = reader.ReadVarint32();
                    break;
                case ColumnHash when wire == ProtoWireType.Varint:
                    hash = reader.ReadVarint32();
                    break;
                case ColumnCaseInsensitive when wire == ProtoWireType.Varint:
                    caseInsensitive = reader.ReadBool();
                    break;
                case ColumnSegmentEntries when wire == ProtoWireType.Varint:
                    segmentEntries = reader.ReadVarint32();
                    break;
                case ColumnRequired when wire == ProtoWireType.Varint:
                    required = reader.ReadBool();
                    break;
                case ColumnKeyPaths when wire == ProtoWireType.LengthDelimited:
                    keyPaths.Add(Encoding.UTF8.GetString(reader.ReadLengthDelimited()));
                    break;
                default:
                    reader.SkipField(wire);
                    break;
            }
        }

        return IndexSpec.FromStored(
            (int)Math.Min(kind, int.MaxValue),
            (int)Math.Min(fpp, int.MaxValue),
            (int)Math.Min(resolutions, int.MaxValue),
            (int)Math.Min(maxBlocks, int.MaxValue),
            (int)Math.Min(minDistinct, int.MaxValue),
            (int)Math.Min(hash, int.MaxValue),
            caseInsensitive,
            (int)Math.Min(segmentEntries, int.MaxValue),
            required);
    }
}
