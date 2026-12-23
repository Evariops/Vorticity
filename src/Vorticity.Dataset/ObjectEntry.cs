using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Serialization.Protobuf;

namespace Vorticity.Dataset;

/// <summary>
/// One data object, as its leaf entry describes it. Its encoding is canonical, since an entry lies
/// inside a content-addressed page and two encodings of one entry would be two trees.
/// </summary>
/// <remarks>
/// Immutable but for what is learned of its deletion vector: its bytes, read from where they lie,
/// and the vector they decode to. That state is shared by every entry made from this one that names
/// the same vector, a fragment attached or the vector moved out of line, so the first read or decode
/// serves them all.
/// </remarks>
internal sealed class ObjectEntry : IEquatable<ObjectEntry>
{
    /// <summary>The vector as far as it is known; null when no row is deleted.</summary>
    private readonly Vector? _vector;

    /// <summary>Where the vector lies when it is out of line, in the commit object that wrote it; none when it is in the entry.</summary>
    private readonly PageReference _vectorAt;

    /// <summary>
    /// The entry's tagged fields, as it carries them, so that a field a later library adds is carried
    /// through as it was read: a slice of the page it was read from, or bytes of its own.
    /// <see cref="TableOfContents"/> and <see cref="LastKey"/> are slices of them. Empty when the entry has none.
    /// </summary>
    private readonly ReadOnlyMemory<byte> _fields;

    /// <summary>The counts of the deleted rows as far as they are known (<see cref="DeletedCounts"/>); null when the entry has none.</summary>
    private readonly Negatives? _negatives;

    /// <summary>An entry with no fragment yet; null summaries means none.</summary>
    public ObjectEntry(
        string key, UInt128 uid, long rows, long bytes, UInt128 hash, ObjectSummaries? summaries = null)
        : this(key, uid, rows, bytes, hash, [], summaries ?? ObjectSummaries.Empty)
    {
    }

    /// <summary>An entry with fragments and no summaries.</summary>
    public ObjectEntry(
        string key, UInt128 uid, long rows, long bytes, UInt128 hash, IReadOnlyList<PageReference> fragments)
        : this(key, uid, rows, bytes, hash, fragments, ObjectSummaries.Empty)
    {
    }

    /// <summary>An entry whose rows are all live.</summary>
    /// <param name="key">Its object key in the store, e.g. <c>data/&lt;uid&gt;.vortex</c>.</param>
    /// <param name="uid">
    /// The identity its postscript carries: a version of the bytes, not of the file. An append mints a
    /// new one, which is how a stale fragment is refused before any length is compared.
    /// </param>
    /// <param name="rows">Its rows.</param>
    /// <param name="bytes">Its bytes in the store.</param>
    /// <param name="hash">The XXH3-128 its writer computed while writing.</param>
    /// <param name="fragments">The index fragments attached to it, in the order they were attached.</param>
    /// <param name="summaries">
    /// Its bounded summaries: per summarised column, <c>min</c>, <c>max</c> and <c>null_count</c>, over
    /// a bounded number of columns so that the entry has a bounded size whatever the schema.
    /// </param>
    public ObjectEntry(
        string key, UInt128 uid, long rows, long bytes, UInt128 hash, IReadOnlyList<PageReference> fragments, ObjectSummaries summaries)
        : this(key, uid, rows, bytes, hash, fragments, summaries, 0, PageReference.None, null, default, null)
    {
    }

    private ObjectEntry(
        string key,
        UInt128 uid,
        long rows,
        long bytes,
        UInt128 hash,
        IReadOnlyList<PageReference> fragments,
        ObjectSummaries summaries,
        long deletedRows,
        PageReference vectorAt,
        Vector? vector,
        ReadOnlyMemory<byte> fields,
        Negatives? negatives)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(fragments);
        ArgumentNullException.ThrowIfNull(summaries);
        Key = key;
        Uid = uid;
        Rows = rows;
        Bytes = bytes;
        Hash = hash;
        Fragments = fragments;
        Summaries = summaries;
        DeletedRows = deletedRows;
        _vectorAt = vectorAt;
        _vector = vector;
        _fields = fields;
        ReadFields(fields);

        _negatives = negatives ?? (NegativesAt.Exists ? new Negatives() : null);
    }

    /// <summary>Its object key in the store, e.g. <c>data/&lt;uid&gt;.vortex</c>.</summary>
    public string Key { get; }

    /// <summary>The identity its postscript carries: a version of the bytes, not of the file.</summary>
    public UInt128 Uid { get; }

    /// <summary>Its rows, those <see cref="Deletions"/> names left out.</summary>
    public long Rows { get; }

    /// <summary>Its bytes in the store.</summary>
    public long Bytes { get; }

    /// <summary>The XXH3-128 its writer computed while writing.</summary>
    public UInt128 Hash { get; }

    /// <summary>The index fragments attached to it, in the order they were attached.</summary>
    public IReadOnlyList<PageReference> Fragments { get; }

    /// <summary>
    /// What the handle's cache of open objects keeps it under, made at its first rent (<see cref="ObjectCache"/>): its key,
    /// followed by its fragments' hashes. A rent of an object with fragments built that string again at every rent.
    /// </summary>
    internal string? OpenHandle { get; set; }

    /// <summary>Its bounded summaries.</summary>
    public ObjectSummaries Summaries { get; }

    /// <summary>
    /// Its summaries with what its keys prove, as the last schema and the last key that asked bound them under its tree key
    /// (<see cref="PositionedObject.Summaries(DatasetSchema)"/>): a question asks them of each object a dozen times as it
    /// plans, and each was a sorted copy, two fifths of what a warm question of S1 answered from the synopses allocated.
    /// Not a part of the entry: its equality leaves them out.
    /// </summary>
    internal KeyBounded? BySchema { get; set; }

    /// <inheritdoc cref="BySchema"/>
    internal KeyBounded? ByKey { get; set; }

    /// <summary>
    /// The bytes an open of the object reads from its end, its statistics, index directory and footer,
    /// when they pass what an open reads first: an open that asks for that many reads them in one
    /// request instead of two. 0 when the entry does not say, as for an object whose footer the first
    /// read holds.
    /// </summary>
    public long FooterBytes { get; private set; }

    /// <summary>
    /// When the oldest mark the entry still holds was made, in seconds since the Unix epoch, for a
    /// dataset that erases deleted rows within a delay; 0 when the entry does not say.
    /// </summary>
    public long MarkedAt { get; private set; }

    /// <summary>
    /// The rows a delete took out of the object without rewriting it, by their positions in the
    /// object; empty for an object whose rows are all live, which every object is until then.
    /// </summary>
    /// <remarks>
    /// An entry read from a page holds the vector's bytes and decodes them the first time they are
    /// asked for, which is when the object is read: a walk over a page parses every entry it
    /// passes, and needs of a vector only the count the entry carries beside it.
    /// </remarks>
    /// <exception cref="CommitFormatException">The vector's bytes are not a vector of the object's rows.</exception>
    /// <exception cref="InvalidOperationException">The vector lies out of line and was not read yet: see <see cref="ResolveAsync"/>.</exception>
    public DeletionVector Deletions => _vector is null ? DeletionVector.Empty : _vector.Decoded ?? Decode(_vector);

    /// <summary>
    /// Where the vector lies when it is out of line: in the commit object that wrote it, as an index
    /// fragment does, rather than in the entry and so in every page that holds the entry. None when
    /// the vector is in the entry, or there is none.
    /// </summary>
    public PageReference VectorAt => _vectorAt;

    /// <summary>Whether <see cref="Deletions"/> can be read without a request: the vector is in the entry, or was read from where it lies.</summary>
    public bool IsResolved => _vector is null || _vector.InHand;

    /// <summary>How many rows <see cref="Deletions"/> names, known without decoding it.</summary>
    public long DeletedRows { get; }

    /// <summary>The rows the object's file holds, the deleted ones included.</summary>
    public long PhysicalRows => Rows + DeletedRows;

    /// <summary>Whether a delete took rows out of the object without rewriting it.</summary>
    public bool HasDeletions => DeletedRows > 0;

    /// <summary>The bytes <see cref="Deletions"/> takes encoded, in the entry or where it lies, known without decoding it.</summary>
    public int VectorBytes => _vector is null ? 0 : _vectorAt.Exists ? _vectorAt.Length : _vector.Length;

    /// <summary>The bytes the vector takes inside the entry: 0 when it lies out of line, or there is none.</summary>
    public int InlineVectorBytes => _vectorAt.Exists ? 0 : VectorBytes;

    /// <summary>
    /// Whether two entries take the same rows out: one vector has one encoding, so the same length
    /// and hash of its bytes, wherever they lie, and without reading one that lies out of line.
    /// </summary>
    public bool SameDeletions(ObjectEntry other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (DeletedRows != other.DeletedRows)
        {
            return false;
        }

        if (_vector is null || ReferenceEquals(_vector, other._vector))
        {
            return true;
        }

        // Two vectors in hand compare as runs, which encodes neither.
        if (_vector.Decoded is { } mine && other._vector!.Decoded is { } theirs)
        {
            return mine.Equals(theirs);
        }

        return VectorIdentity() == other.VectorIdentity();
    }

    /// <summary>The length and the XXH3-128 of the vector's bytes, which a reference to them carries.</summary>
    private (int Length, UInt128 Hash) VectorIdentity() =>
        _vectorAt.Exists ? (_vectorAt.Length, _vectorAt.Hash) : _vector!.Encoded()!.Identity;

    /// <summary>The vector's bytes, encoded as the entry or where it lies holds them.</summary>
    /// <exception cref="InvalidOperationException">The vector lies out of line and was not read yet.</exception>
    public ReadOnlyMemory<byte> EncodedDeletions => _vector is null ? default : (_vector.Encoded() ?? throw Unresolved()).Bytes;

    /// <summary>
    /// The entry with its vector out of line, at <paramref name="at"/>, where the commit writing it put
    /// the vector's bytes; the vector itself, decoded or not, stays at hand.
    /// </summary>
    /// <exception cref="InvalidOperationException">The vector lies out of line and was not read yet.</exception>
    public ObjectEntry WithVectorAt(PageReference at)
    {
        if (_vector?.Encoded() is null)
        {
            throw _vector is null
                ? new InvalidOperationException("An entry with no deleted row has no vector to place.")
                : Unresolved();
        }

        return new ObjectEntry(Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, at, _vector, _fields, _negatives);
    }

    /// <summary>
    /// Reads the vector from where it lies, when it lies out of line and was not read yet, through the
    /// version's pages: in the region the read opening its commit holds, in the handle's cache, or one
    /// ranged read. The reference checks the bytes; every entry sharing the vector keeps them.
    /// </summary>
    internal async ValueTask ResolveAsync(IPageSource pages, CancellationToken cancellationToken)
    {
        if (IsResolved)
        {
            return;
        }

        _vector!.Fetched(await pages.ReadPageAsync(_vectorAt, cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Whether two entries describe the same object in the same state. Fragments compare as the
    /// references they are, so two entries read out of two pages with the same fragments are equal.
    /// </summary>
    public bool Equals(ObjectEntry? other)
    {
        if (ReferenceEquals(this, other))
        {
            return true;
        }

        if (other is null
            || !string.Equals(Key, other.Key, StringComparison.Ordinal)
            || Uid != other.Uid
            || Rows != other.Rows
            || Bytes != other.Bytes
            || Hash != other.Hash
            || Fragments.Count != other.Fragments.Count
            || !Summaries.Equals(other.Summaries)
            || !SameDeletions(other)
            || !_fields.Span.SequenceEqual(other._fields.Span))
        {
            return false;
        }

        for (int i = 0; i < Fragments.Count; i++)
        {
            if (Fragments[i] != other.Fragments[i])
            {
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as ObjectEntry);

    /// <inheritdoc/>
    public override int GetHashCode()
    {
        HashCode hash = default;
        hash.Add(Key, StringComparer.Ordinal);
        hash.Add(Uid);
        hash.Add(Rows);
        hash.Add(Bytes);
        hash.Add(Hash);
        hash.Add(Fragments.Count);
        foreach (PageReference fragment in Fragments)
        {
            hash.Add(fragment);
        }

        hash.Add(Summaries);
        hash.Add(DeletedRows);
        hash.Add(FooterBytes);
        hash.Add(MarkedAt);
        return hash.ToHashCode();
    }

    /// <summary>What the entry says of its object, without reading or decoding its vector.</summary>
    public override string ToString() => FormattableString.Invariant(
        $"{Key} (rows {Rows}, deleted {DeletedRows}{(_vectorAt.Exists ? " out of line" : string.Empty)}, bytes {Bytes}, fragments {Fragments.Count})");

    /// <summary>
    /// The entry of the same object with <paramref name="deletions"/> as its deleted rows: its live
    /// rows counted again, and its summaries loosened into bounds, since a minimum, a maximum or a
    /// count of nulls taken over every row of the file may describe a row that is gone. The counts of
    /// the rows deleted before are dropped, since they count other rows: see <see cref="WithNegatives"/>.
    /// </summary>
    public ObjectEntry WithDeletions(DeletionVector deletions)
    {
        ArgumentNullException.ThrowIfNull(deletions);
        return new ObjectEntry(
            Key,
            Uid,
            PhysicalRows - deletions.Count,
            Bytes,
            Hash,
            Fragments,
            Summaries.Loosened(),
            deletions.Count,
            PageReference.None,
            deletions.IsEmpty ? null : new Vector(deletions),
            NegativesAt.Exists ? Fields(FooterBytes, MarkedAt, TableOfContents.Span, LastKey.Span, PageReference.None, Arrival) : _fields,
            null);
    }

    /// <summary>
    /// Where the counts of the deleted rows lie (<see cref="DeletedCounts"/>), in the commit object that wrote them; none
    /// when the entry has none, or they wait for the commit that places them (<see cref="NegativesPending"/>).
    /// </summary>
    public PageReference NegativesAt { get; private set; }

    /// <summary>Whether the entry holds counts of its deleted rows that no commit placed yet: the commit writing it places them.</summary>
    public bool NegativesPending => _negatives is not null && !NegativesAt.Exists;

    /// <summary>Whether the entry has counts of its deleted rows, placed or not.</summary>
    public bool HasNegatives => _negatives is not null;

    /// <summary>
    /// The entry with <paramref name="counts"/> as the counts of its deleted rows, which a question subtracts from the
    /// object's own; the commit writing the entry places them, as a fragment of its commit object.
    /// </summary>
    /// <param name="counts">The counts of every row <see cref="Deletions"/> names.</param>
    /// <exception cref="ArgumentException">The counts count other rows than the entry deletes.</exception>
    public ObjectEntry WithNegatives(DeletedCounts counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        if (!HasDeletions || counts.Rows != DeletedRows)
        {
            throw new ArgumentException(
                FormattableString.Invariant($"Counts of {counts.Rows} deleted rows are not those of an entry deleting {DeletedRows}."), nameof(counts));
        }

        return new ObjectEntry(
            Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, _vectorAt, _vector,
            Fields(FooterBytes, MarkedAt, TableOfContents.Span, LastKey.Span, PageReference.None, Arrival), new Negatives(counts));
    }

    /// <summary>The entry with its counts of deleted rows at <paramref name="at"/>, where the commit writing it put their bytes; the counts stay at hand.</summary>
    /// <exception cref="InvalidOperationException">The entry has no counts in hand.</exception>
    public ObjectEntry WithNegativesAt(PageReference at)
    {
        if (_negatives?.Bytes is null)
        {
            throw new InvalidOperationException("An entry with no counts of deleted rows in hand has none to place.");
        }

        return new ObjectEntry(
            Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, _vectorAt, _vector,
            Fields(FooterBytes, MarkedAt, TableOfContents.Span, LastKey.Span, at, Arrival), _negatives);
    }

    /// <summary>The bytes of the counts of the deleted rows, as their fragment holds them.</summary>
    /// <exception cref="InvalidOperationException">They lie in a commit object and were not read yet.</exception>
    public ReadOnlyMemory<byte> EncodedNegatives =>
        _negatives is null ? default : _negatives.Bytes ?? throw new InvalidOperationException("The entry's counts of deleted rows were not read.");

    /// <summary>
    /// The counts of the deleted rows, read the first time from where they lie through the version's pages, as the vector
    /// is (<see cref="ResolveAsync"/>), and decoded once for every entry that shares them; null when the entry has none.
    /// </summary>
    /// <exception cref="CommitFormatException">Their bytes are not counts of the entry's deleted rows.</exception>
    internal async ValueTask<DeletedCounts?> NegativesAsync(IPageSource pages, CancellationToken cancellationToken)
    {
        if (_negatives is null)
        {
            return null;
        }

        if (_negatives.Counts is { } known)
        {
            return known;
        }

        await ResolveNegativesAsync(pages, cancellationToken).ConfigureAwait(false);
        DeletedCounts counts;
        try
        {
            counts = DeletedCounts.From(_negatives.Bytes);
        }
        catch (VortexFormatException cause)
        {
            throw new CommitFormatException($"An object entry's counts of deleted rows do not decode: {cause.Message}", cause);
        }

        if (counts.Rows != DeletedRows)
        {
            throw new CommitFormatException(
                FormattableString.Invariant($"An object entry deleting {DeletedRows} rows holds counts of {counts.Rows}."));
        }

        return _negatives.Counts = counts;
    }

    /// <summary>Reads the bytes of the counts of the deleted rows from where they lie, when they were not read yet, without decoding them.</summary>
    internal async ValueTask ResolveNegativesAsync(IPageSource pages, CancellationToken cancellationToken)
    {
        if (_negatives is { Bytes: null })
        {
            _negatives.Fetched(await pages.ReadPageAsync(NegativesAt, cancellationToken).ConfigureAwait(false));
        }
    }

    private static InvalidOperationException Unresolved() =>
        new InvalidOperationException(
            "The entry's deletion vector lies in a commit object and was not read: resolve it before asking for its rows.");

    /// <summary>The entry with <paramref name="fragment"/> attached.</summary>
    public ObjectEntry With(PageReference fragment) => WithFragments([.. Fragments, fragment]);

    /// <summary>The entry with <paramref name="fragments"/> attached in place of its own.</summary>
    public ObjectEntry WithFragments(IReadOnlyList<PageReference> fragments) =>
        new ObjectEntry(Key, Uid, Rows, Bytes, Hash, fragments, Summaries, DeletedRows, _vectorAt, _vector, _fields, _negatives);

    /// <summary>
    /// The entry with <paramref name="footerBytes"/> as the bytes an open of its object reads from the
    /// end, which it then reads in one request. Recorded only past what an open reads first, so that
    /// the entry of an object whose footer that read holds carries no tagged field for it.
    /// </summary>
    /// <param name="footerBytes">The bytes from the object's first footer structure to its end.</param>
    public ObjectEntry WithFooterBytes(long footerBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(footerBytes);
        if (footerBytes <= FirstReadBytes || footerBytes == FooterBytes)
        {
            return this;
        }

        return new ObjectEntry(Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, _vectorAt, _vector, Fields(footerBytes, MarkedAt, TableOfContents.Span, LastKey.Span, NegativesAt, Arrival), _negatives);
    }

    /// <summary>
    /// The object's largest key on the dataset's sort key, row-encoded as the key orders it: with its smallest, which
    /// its tree key leads with, the bounds of its keys whatever their type, where its summaries bound a number and not a
    /// text. At or above every key it holds, a delete leaving it as it was. Empty when the entry does not say.
    /// </summary>
    public ReadOnlyMemory<byte> LastKey { get; private set; }

    /// <summary>The entry with <paramref name="key"/> as its largest key; itself when the key is empty or already the one.</summary>
    /// <param name="key">The object's largest key, row-encoded.</param>
    public ObjectEntry WithLastKey(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty || key.SequenceEqual(LastKey.Span))
        {
            return this;
        }

        return new ObjectEntry(Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, _vectorAt, _vector, Fields(FooterBytes, MarkedAt, TableOfContents.Span, key, NegativesAt, Arrival), _negatives);
    }

    /// <summary>
    /// The object's table of contents, as its writer gave it (<see cref="Indexes.ObjectContents"/>):
    /// what a reader of a few granules, of a key of a variant column or of a value by its locating indexes needs
    /// with no open of the object. Empty when the entry carries none.
    /// </summary>
    public ReadOnlyMemory<byte> TableOfContents { get; private set; }

    /// <summary>What <see cref="Contents"/> parsed, <see cref="NoContents"/> for none; null until it is asked.</summary>
    private object? _contents;

    private static readonly object NoContents = new object();

    /// <summary>
    /// <see cref="TableOfContents"/> parsed, the first time it is asked for and never again: an entry is immutable, and a
    /// handle's walks share their entries, so a question asked again parses no table of contents. Null when the
    /// entry carries none, or none this library reads.
    /// </summary>
    internal Indexes.ObjectContents? Contents
    {
        get
        {
            object? known = Volatile.Read(ref _contents);
            if (known is null)
            {
                known = (object?)Indexes.ObjectContents.From(TableOfContents) ?? NoContents;
                known = Interlocked.CompareExchange(ref _contents, known, null) ?? known;
            }

            return known as Indexes.ObjectContents;
        }
    }

    /// <summary>
    /// Takes <paramref name="contents"/>, the whole table the object's own file holds, in place of the lean one the entry
    /// carries (<see cref="Indexes.ObjectContents.InFile"/>): from the object's open on, the entry answers as one that
    /// carried the table. Its bytes do not change, so a page that holds it is written again as it was read.
    /// </summary>
    internal void Adopt(Indexes.ObjectContents contents)
    {
        Volatile.Write(ref _adopted, true);
        Volatile.Write(ref _contents, contents);
    }

    // Whether the entry took its object's own table in place of its lean one (Adopt).
    private bool _adopted;

    /// <summary>
    /// Whether the table the entry carries is a lean one, its object's own file holding the whole
    /// (<see cref="Indexes.ObjectContents.InFile"/>), adopted yet or not. Such an object is small: a read of its regions
    /// goes through its open, which brings it whole (<see cref="LeasedReader"/>).
    /// </summary>
    internal bool TableInFile => Volatile.Read(ref _adopted) || Contents is { InFile: true };

    /// <summary>The entry with <paramref name="contents"/> as its table of contents; itself when there are none.</summary>
    /// <param name="contents">The writer's table of contents, or null.</param>
    public ObjectEntry WithTableOfContents(byte[]? contents)
    {
        if (contents is null || contents.Length == 0 || contents.AsSpan().SequenceEqual(TableOfContents.Span))
        {
            return this;
        }

        return new ObjectEntry(Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, _vectorAt, _vector, Fields(FooterBytes, MarkedAt, contents, LastKey.Span, NegativesAt, Arrival), _negatives);
    }

    /// <summary>
    /// The entry with <paramref name="seconds"/>, a time in seconds since the Unix epoch, as when its
    /// oldest mark was made, for a dataset that erases deleted rows within a delay: the planner purges
    /// the object before the delay passes. An entry that says so already keeps its own, the older.
    /// </summary>
    /// <param name="seconds">When the marks were made, positive.</param>
    public ObjectEntry WithMarkedAt(long seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        return MarkedAt > 0
            ? this
            : new ObjectEntry(Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, _vectorAt, _vector, Fields(FooterBytes, seconds, TableOfContents.Span, LastKey.Span, NegativesAt, Arrival), _negatives);
    }

    /// <summary>
    /// When the object's rows arrived, in seconds since the Unix epoch: when an append put them, or the latest of a merge's
    /// inputs. The clock of the commits, not of any column: what tells a partition that still receives rows from a calm
    /// one. 0 when the entry does not say.
    /// </summary>
    public long Arrival { get; private set; }

    /// <summary>The entry with <paramref name="seconds"/> as when its rows arrived; itself when it says so already.</summary>
    /// <param name="seconds">A time in seconds since the Unix epoch, positive.</param>
    public ObjectEntry WithArrival(long seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        return seconds == Arrival
            ? this
            : new ObjectEntry(Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, _vectorAt, _vector, Fields(FooterBytes, MarkedAt, TableOfContents.Span, LastKey.Span, NegativesAt, seconds), _negatives);
    }

    /// <summary>
    /// What a reader holds of the object while it reads its rows in their order, besides its batches, at most, as its
    /// writer counted it: for each column its two heaviest neighbouring chunks, which a reader crossing from one to the
    /// next holds at once, each the chunk's bytes and what a read of a part of it decodes whole, a dictionary's values,
    /// runs, patches; and each object dictionary. What a merge counts the object at as one of its inputs open
    /// (<see cref="DatasetCompactor"/>). 0 when the entry does not say, an object written before entries said it.
    /// </summary>
    public long OpenBytes { get; private set; }

    /// <summary>
    /// What a reader's batches of the object's rows weigh decoded, all its rows together, as its writer counted them:
    /// their canonical bytes, less the texts a column written against a dictionary or in runs keeps once, which a batch
    /// names by views into what the reader holds open (<see cref="OpenBytes"/>). 0 when the entry does not say.
    /// </summary>
    public long DecodedBytes { get; private set; }

    /// <summary>
    /// The entry with what a reader holds of its object open, <paramref name="openBytes"/>, and what its rows weigh
    /// decoded, <paramref name="decodedBytes"/>, as its writer counted them; itself when it says so already, or when the
    /// writer counted neither.
    /// </summary>
    /// <param name="openBytes">What a reader holds of the object open besides its batches; 0 for unknown.</param>
    /// <param name="decodedBytes">The canonical bytes of its rows; 0 for unknown.</param>
    public ObjectEntry WithWeights(long openBytes, long decodedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(openBytes);
        ArgumentOutOfRangeException.ThrowIfNegative(decodedBytes);
        return openBytes == OpenBytes && decodedBytes == DecodedBytes
            ? this
            : new ObjectEntry(Key, Uid, Rows, Bytes, Hash, Fragments, Summaries, DeletedRows, _vectorAt, _vector, Fields(FooterBytes, MarkedAt, TableOfContents.Span, LastKey.Span, NegativesAt, Arrival, openBytes, decodedBytes), _negatives);
    }

    /// <summary>What an open reads of an object's end before it knows its footer: past it, a second request.</summary>
    internal const long FirstReadBytes = 65_536;

    /// <summary>
    /// The tagged fields, in the order of their tags, those this library knows written
    /// afresh and those it does not carried as they were read, in an array of their own; empty when there are none. The
    /// object's weights are the entry's own unless <paramref name="openBytes"/> and <paramref name="decodedBytes"/> give them.
    /// </summary>
    private byte[] Fields(
        long footerBytes, long markedAt, ReadOnlySpan<byte> contents, ReadOnlySpan<byte> lastKey, PageReference negativesAt, long arrival,
        long openBytes = -1, long decodedBytes = -1)
    {
        openBytes = openBytes < 0 ? OpenBytes : openBytes;
        decodedBytes = decodedBytes < 0 ? DecodedBytes : decodedBytes;
        ReadOnlySpan<byte> unknown = UnknownFields(_fields.Span);
        if (footerBytes == 0 && markedAt == 0 && contents.IsEmpty && lastKey.IsEmpty && !negativesAt.Exists && arrival == 0
            && openBytes == 0 && decodedBytes == 0 && unknown.IsEmpty)
        {
            return [];
        }

        ProtoWriter writer = new ProtoWriter();
        try
        {
            if (footerBytes > 0)
            {
                writer.WriteUInt64(FieldTag.FooterBytes, (ulong)footerBytes);
            }

            if (markedAt > 0)
            {
                writer.WriteUInt64(FieldTag.MarkedAt, (ulong)markedAt);
            }

            if (!contents.IsEmpty)
            {
                writer.WriteBytes(FieldTag.Contents, contents);
            }

            if (!lastKey.IsEmpty)
            {
                writer.WriteBytes(FieldTag.LastKey, lastKey);
            }

            if (negativesAt.Exists)
            {
                Span<byte> reference = stackalloc byte[PageReference.Bytes];
                negativesAt.Write(reference);
                writer.WriteBytes(FieldTag.Negatives, reference);
            }

            if (arrival > 0)
            {
                writer.WriteUInt64(FieldTag.Arrival, (ulong)arrival);
            }

            if (openBytes > 0)
            {
                writer.WriteUInt64(FieldTag.OpenBytes, (ulong)openBytes);
            }

            if (decodedBytes > 0)
            {
                writer.WriteUInt64(FieldTag.DecodedBytes, (ulong)decodedBytes);
            }

            byte[] fields = new byte[writer.WrittenSpan.Length + unknown.Length];
            writer.WrittenSpan.CopyTo(fields);
            unknown.CopyTo(fields.AsSpan(writer.WrittenSpan.Length));
            return fields;
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>Reads the tagged fields this library knows, the table of contents and the last key as slices of <paramref name="fields"/>.</summary>
    private void ReadFields(ReadOnlyMemory<byte> fields)
    {
        try
        {
            ProtoReader reader = new ProtoReader(fields.Span);
            while (reader.TryReadTag(out int field, out ProtoWireType wire))
            {
                switch (field, wire)
                {
                    case (FieldTag.FooterBytes, ProtoWireType.Varint):
                        FooterBytes = Count(reader.ReadVarint());
                        break;
                    case (FieldTag.MarkedAt, ProtoWireType.Varint):
                        MarkedAt = Count(reader.ReadVarint());
                        break;
                    case (FieldTag.Contents, ProtoWireType.LengthDelimited):
                        int contents = reader.ReadLengthDelimited().Length;
                        TableOfContents = fields.Slice(reader.Position - contents, contents);
                        break;
                    case (FieldTag.LastKey, ProtoWireType.LengthDelimited):
                        int key = reader.ReadLengthDelimited().Length;
                        LastKey = fields.Slice(reader.Position - key, key);
                        break;
                    case (FieldTag.Negatives, ProtoWireType.LengthDelimited):
                        NegativesAt = NegativesReference(reader.ReadLengthDelimited());
                        break;
                    case (FieldTag.Arrival, ProtoWireType.Varint):
                        Arrival = Count(reader.ReadVarint());
                        break;
                    case (FieldTag.OpenBytes, ProtoWireType.Varint):
                        OpenBytes = Count(reader.ReadVarint());
                        break;
                    case (FieldTag.DecodedBytes, ProtoWireType.Varint):
                        DecodedBytes = Count(reader.ReadVarint());
                        break;
                    default:
                        reader.SkipField(wire);
                        break;
                }
            }
        }
        catch (VortexFormatException cause)
        {
            throw new CommitFormatException($"An object entry's tagged fields do not decode: {cause.Message}", cause);
        }
    }

    /// <summary>The fields a later library wrote that this one does not know, as they were read, in their order.</summary>
    private static ReadOnlySpan<byte> UnknownFields(ReadOnlySpan<byte> fields)
    {
        ProtoReader reader = new ProtoReader(fields);
        int start = -1;
        while (true)
        {
            int at = reader.Position;
            if (!reader.TryReadTag(out int field, out ProtoWireType wire))
            {
                return start < 0 ? default : fields[start..];
            }

            reader.SkipField(wire);
            if (start < 0 && field is not (FieldTag.FooterBytes or FieldTag.MarkedAt or FieldTag.Contents or FieldTag.LastKey or FieldTag.Negatives or FieldTag.Arrival
                or FieldTag.OpenBytes or FieldTag.DecodedBytes))
            {
                // Known fields come first, in the order of their tags, and a later library's after them.
                start = at;
            }
        }
    }

    /// <summary>The tags of the entry's fields.</summary>
    private static class FieldTag
    {
        internal const int FooterBytes = 1;
        internal const int MarkedAt = 2;
        internal const int Contents = 3;
        internal const int LastKey = 4;
        internal const int Negatives = 5;
        internal const int Arrival = 6;
        internal const int OpenBytes = 7;
        internal const int DecodedBytes = 8;
    }

    /// <summary>
    /// The version of the commit object the counts of the deleted rows lie in, read in place from the tagged fields,
    /// <paramref name="fields"/> from their leading zero to their end; null when they name none.
    /// </summary>
    private static ulong? NegativesVersion(ReadOnlySpan<byte> fields)
    {
        int at = 1;
        int length = Length(Read(fields, ref at), "fields");
        try
        {
            ProtoReader reader = new ProtoReader(fields.Slice(at, length));
            while (reader.TryReadTag(out int field, out ProtoWireType wire))
            {
                if (field == FieldTag.Negatives && wire == ProtoWireType.LengthDelimited)
                {
                    return NegativesReference(reader.ReadLengthDelimited()).Version;
                }

                reader.SkipField(wire);
            }
        }
        catch (VortexFormatException cause)
        {
            throw new CommitFormatException($"An object entry's tagged fields do not decode: {cause.Message}", cause);
        }

        return null;
    }

    /// <summary>The reference field 5 holds, to bytes there are: counts of no row are not written.</summary>
    private static PageReference NegativesReference(ReadOnlySpan<byte> bytes)
    {
        PageReference at = bytes.Length == PageReference.Bytes
            ? PageReference.Read(bytes)
            : throw new CommitFormatException("An object entry's counts of deleted rows are not one reference.");
        return at.Exists && at.Length > 0 ? at : throw new CommitFormatException("An object entry's counts of deleted rows name no bytes.");
    }

    /// <summary>
    /// Whether a fragment of the same content as this reference's is attached. A fragment is its
    /// content: the same index bytes written by two commits are one fragment, and an entry never
    /// holds them twice.
    /// </summary>
    public bool Holds(PageReference fragment)
    {
        foreach (PageReference held in Fragments)
        {
            if (SameContent(held, fragment))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The entry without the fragment of this reference's content.</summary>
    public ObjectEntry Without(PageReference fragment)
    {
        List<PageReference> kept = new List<PageReference>(Fragments.Count);
        foreach (PageReference held in Fragments)
        {
            if (!SameContent(held, fragment))
            {
                kept.Add(held);
            }
        }

        return WithFragments(kept);
    }

    private static bool SameContent(PageReference left, PageReference right) =>
        left.Length == right.Length && left.Hash == right.Hash;

    /// <summary>Whether a fragment attached to this entry lies in one of <paramref name="versions"/>.</summary>
    public bool NamesAny(HashSet<ulong> versions)
    {
        for (int i = 0; i < Fragments.Count; i++)
        {
            if (versions.Contains(Fragments[i].Version))
            {
                return true;
            }
        }

        return (_vectorAt.Exists && versions.Contains(_vectorAt.Version)) || (NegativesAt.Exists && versions.Contains(NegativesAt.Version));
    }

    /// <summary>
    /// Whether an entry's bytes name a fragment that lies in one of <paramref name="versions"/>,
    /// read in place: the fields before the fragments are skipped as <see cref="SummaryOf"/> skips
    /// them, and each reference's version is its first eight bytes, so nothing is allocated.
    /// </summary>
    /// <exception cref="CommitFormatException">The bytes are not an entry.</exception>
    public static bool NamesAny(ReadOnlySpan<byte> value, HashSet<ulong> versions)
    {
        int at = 0;
        Skip(value, ref at, (long)Read(value, ref at));
        Skip(value, ref at, 16);
        Read(value, ref at);
        Read(value, ref at);
        Skip(value, ref at, 16);
        ulong fragments = Read(value, ref at);
        if (fragments > (ulong)((value.Length - at) / PageReference.Bytes))
        {
            throw new CommitFormatException("An object entry's fragment list is cut short.");
        }

        ReadOnlySpan<byte> references = value.Slice(at, (int)fragments * PageReference.Bytes);
        for (int i = 0; i < references.Length; i += PageReference.Bytes)
        {
            if (versions.Contains(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(references[i..])))
            {
                return true;
            }
        }

        // Past the fragments and the summaries, the tagged fields may name the counts of the deleted
        // rows; past them, a vector out of line ends the entry: its reference's version is its first eight bytes.
        Skip(value, ref at, references.Length);
        Skip(value, ref at, (long)Read(value, ref at));
        int fields = at;
        if (SkipFields(value, ref at) && NegativesVersion(value[fields..at]) is { } negatives && versions.Contains(negatives))
        {
            return true;
        }

        if (at < value.Length)
        {
            Read(value, ref at);
            if (Read(value, ref at) == 0 && value.Length - at == PageReference.Bytes)
            {
                return versions.Contains(System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(value[at..]));
            }
        }

        return false;
    }

    /// <summary>
    /// Whether a fragment of exactly these bytes is already attached, wherever it lies. By content,
    /// because an uncommitted fragment has no reference to compare.
    /// </summary>
    public bool Holds(ReadOnlySpan<byte> fragment)
    {
        UInt128 hash = System.IO.Hashing.XxHash128.HashToUInt128(fragment);
        foreach (PageReference held in Fragments)
        {
            if (held.Length == fragment.Length && held.Hash == hash)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The entry's canonical bytes, as a leaf page carries them.</summary>
    /// <exception cref="InvalidOperationException">The entry holds counts of deleted rows no commit placed: they would be lost.</exception>
    public byte[] ToBytes()
    {
        if (NegativesPending)
        {
            throw new InvalidOperationException("An entry's counts of deleted rows are placed by the commit writing it, before its bytes are taken.");
        }

        int keyBytes = Encoding.UTF8.GetByteCount(Key);
        byte[] summaries = Summaries.ToBytes();

        // Out of line, the vector's place stands where its bytes would: a length of zero, which no
        // vector in the entry has, then the reference.
        bool outOfLine = HasDeletions && _vectorAt.Exists;
        ReadOnlyMemory<byte> deletions = !HasDeletions || outOfLine ? default : _vector!.Encoded()!.Bytes;
        int bytes = TreePage.VarintBytes((ulong)keyBytes) + keyBytes
            + 16 + TreePage.VarintBytes((ulong)Rows) + TreePage.VarintBytes((ulong)Bytes) + 16
            + TreePage.VarintBytes((ulong)Fragments.Count) + (Fragments.Count * PageReference.Bytes)
            + TreePage.VarintBytes((ulong)summaries.Length) + summaries.Length
            + (_fields.IsEmpty ? 0 : 1 + TreePage.VarintBytes((ulong)_fields.Length) + _fields.Length)
            + (outOfLine
                ? TreePage.VarintBytes((ulong)DeletedRows) + 1 + PageReference.Bytes
                : HasDeletions
                    ? TreePage.VarintBytes((ulong)DeletedRows) + TreePage.VarintBytes((ulong)deletions.Length) + deletions.Length
                    : 0);
        byte[] value = new byte[bytes];
        Span<byte> at = value;
        at = Write(at, (ulong)keyBytes);
        at = at[Encoding.UTF8.GetBytes(Key, at)..];
        at = WriteHash(at, Uid);
        at = Write(at, (ulong)Rows);
        at = Write(at, (ulong)Bytes);
        at = WriteHash(at, Hash);
        at = Write(at, (ulong)Fragments.Count);
        foreach (PageReference fragment in Fragments)
        {
            fragment.Write(at);
            at = at[PageReference.Bytes..];
        }

        at = Write(at, (ulong)summaries.Length);
        summaries.CopyTo(at);
        at = at[summaries.Length..];

        // The tagged fields, when there are any: a zero where a count of deleted rows would stand,
        // which no count is, then their length and their bytes.
        if (!_fields.IsEmpty)
        {
            at = Write(at, 0);
            at = Write(at, (ulong)_fields.Length);
            _fields.Span.CopyTo(at);
            at = at[_fields.Length..];
        }

        // Last, and only when there are any, so that the entry of an object whose rows are all
        // live is the bytes it always was, and a reader that knows no deletions refuses one that has.
        // Their count comes first, so that a walk knows the object's rows without the vector.
        if (outOfLine)
        {
            at = Write(at, (ulong)DeletedRows);
            at = Write(at, 0);
            _vectorAt.Write(at);
            at = at[PageReference.Bytes..];
        }
        else if (HasDeletions)
        {
            at = Write(at, (ulong)DeletedRows);
            at = Write(at, (ulong)deletions.Length);
            deletions.Span.CopyTo(at);
            at = at[deletions.Length..];
        }

        return at.IsEmpty ? value : throw new CommitFormatException("An object entry was mis-sized.");
    }

    /// <summary>
    /// The summaries an entry's bytes carry, as a slice of <paramref name="value"/>: the fields
    /// before them are varints and fixed-width hashes, so reaching them is a skip rather than a
    /// parse, and nothing is allocated.
    /// </summary>
    /// <exception cref="CommitFormatException">The bytes are not an entry.</exception>
    public static ReadOnlyMemory<byte> SummaryOf(ReadOnlyMemory<byte> value)
    {
        ReadOnlySpan<byte> span = value.Span;
        int at = 0;
        Skip(span, ref at, (long)Read(span, ref at));
        Skip(span, ref at, 16);
        Read(span, ref at);
        Read(span, ref at);
        Skip(span, ref at, 16);
        SkipEach(span, ref at, Read(span, ref at), PageReference.Bytes);
        int length = (int)Math.Min(Read(span, ref at), int.MaxValue);
        Skip(span, ref at, length);
        return value.Slice(at - length, length);
    }

    /// <summary>
    /// The largest key an entry's bytes carry (<see cref="LastKey"/>), as a slice of <paramref name="value"/>, read in place
    /// as <see cref="SummaryOf"/> reads the summaries; empty when the entry does not say.
    /// </summary>
    /// <exception cref="CommitFormatException">The bytes are not an entry.</exception>
    public static ReadOnlyMemory<byte> LastKeyOf(ReadOnlyMemory<byte> value)
    {
        ReadOnlySpan<byte> span = value.Span;
        int at = 0;
        Skip(span, ref at, (long)Read(span, ref at));
        Skip(span, ref at, 16);
        Read(span, ref at);
        Read(span, ref at);
        Skip(span, ref at, 16);
        SkipEach(span, ref at, Read(span, ref at), PageReference.Bytes);
        Skip(span, ref at, (long)Read(span, ref at));

        // The tagged fields stand behind a zero, where a count of deleted rows would.
        int start = at;
        if (!SkipFields(span, ref at))
        {
            return default;
        }

        at = start + 1;
        int length = Length(Read(span, ref at), "fields");
        try
        {
            ProtoReader reader = new ProtoReader(span.Slice(at, length));
            while (reader.TryReadTag(out int field, out ProtoWireType wire))
            {
                if (field == FieldTag.LastKey && wire == ProtoWireType.LengthDelimited)
                {
                    int bytes = reader.ReadLengthDelimited().Length;
                    return value.Slice(at + reader.Position - bytes, bytes);
                }

                reader.SkipField(wire);
            }
        }
        catch (VortexFormatException cause)
        {
            throw new CommitFormatException($"An object entry's tagged fields do not decode: {cause.Message}", cause);
        }

        return default;
    }

    /// <summary>
    /// The bytes, the live and the deleted rows, the fragment count and the deletion vector's size an
    /// entry's bytes carry, read in place as <see cref="SummaryOf"/> reads the summaries: what a page's
    /// tally folds, without an allocation.
    /// </summary>
    /// <exception cref="CommitFormatException">The bytes are not an entry.</exception>
    public static (long Bytes, long Rows, long DeletedRows, long Fragments, long VectorBytes, long Arrival) TallyOf(ReadOnlySpan<byte> value)
    {
        int at = 0;
        Skip(value, ref at, (long)Read(value, ref at));
        Skip(value, ref at, 16);
        long rows = (long)Read(value, ref at);
        long bytes = (long)Read(value, ref at);
        Skip(value, ref at, 16);
        ulong listed = Read(value, ref at);
        if (listed > (ulong)((value.Length - at) / PageReference.Bytes))
        {
            throw new CommitFormatException("An object entry's fragment list is cut short.");
        }

        long fragments = (long)listed;
        Skip(value, ref at, fragments * PageReference.Bytes);
        Skip(value, ref at, (long)Read(value, ref at));
        int fields = at;
        long arrival = SkipFields(value, ref at) ? ArrivalOf(value[fields..at]) : 0;
        long deleted = at < value.Length ? (long)Read(value, ref at) : 0;
        long vector = at < value.Length ? (long)Read(value, ref at) : 0;
        if (deleted > 0 && vector == 0 && value.Length - at == PageReference.Bytes)
        {
            // Out of line: the vector's bytes are what its reference says it holds.
            vector = PageReference.Read(value[at..]).Length;
        }

        return bytes < 0 || rows < 0 || deleted < 0 || vector < 0 || arrival < 0
            ? throw new CommitFormatException("An object entry counts its bytes or its rows past a long.")
            : (bytes, rows, deleted, fragments, vector, arrival);
    }

    /// <summary>
    /// When the object's rows arrived, read in place from the tagged fields, <paramref name="fields"/> from their leading
    /// zero to their end; 0 when they do not say.
    /// </summary>
    private static long ArrivalOf(ReadOnlySpan<byte> fields)
    {
        int at = 1;
        int length = Length(Read(fields, ref at), "fields");
        try
        {
            ProtoReader reader = new ProtoReader(fields.Slice(at, length));
            while (reader.TryReadTag(out int field, out ProtoWireType wire))
            {
                if (field == FieldTag.Arrival && wire == ProtoWireType.Varint)
                {
                    return Count(reader.ReadVarint());
                }

                reader.SkipField(wire);
            }
        }
        catch (VortexFormatException cause)
        {
            throw new CommitFormatException($"An object entry's tagged fields do not decode: {cause.Message}", cause);
        }

        return 0;
    }

    /// <summary>
    /// Moves past <paramref name="bytes"/> bytes, or says the entry is not one. The count is a long
    /// because it comes from a varint this code did not write, and an int would wrap to a small
    /// positive number that skips somewhere plausible.
    /// </summary>
    private static void Skip(ReadOnlySpan<byte> value, ref int at, long bytes)
    {
        // Against what is left, where a sum past a long wrapped under the length.
        if (bytes < 0 || bytes > value.Length - at)
        {
            throw new CommitFormatException("An object entry is cut short.");
        }

        at += (int)bytes;
    }

    /// <summary>Skips <paramref name="count"/> elements of <paramref name="width"/> bytes, the count held to what is left before it is multiplied.</summary>
    private static void SkipEach(ReadOnlySpan<byte> value, ref int at, ulong count, int width)
    {
        if (count > (ulong)((value.Length - at) / width))
        {
            throw new CommitFormatException("An object entry's fragment list is cut short.");
        }

        at += (int)count * width;
    }

    /// <summary>
    /// Reads an entry written by <see cref="ToBytes"/>, its table of contents, its last key and its deletion vector
    /// slices of <paramref name="value"/>, which a page never changes: a table takes kilobytes, and the entries a page
    /// holds live as long as it does (<see cref="EntryMemo"/>). One kept past that keeps its page.
    /// </summary>
    /// <exception cref="CommitFormatException">The bytes are not an entry.</exception>
    public static ObjectEntry FromBytes(ReadOnlyMemory<byte> value) => Parse(value.Span, value, copy: false);

    /// <summary>Reads an entry written by <see cref="ToBytes"/>, copying what it keeps of <paramref name="value"/>.</summary>
    /// <exception cref="CommitFormatException">The bytes are not an entry.</exception>
    public static ObjectEntry FromBytes(ReadOnlySpan<byte> value) => Parse(value, default, copy: true);

    /// <summary>
    /// The vector <paramref name="vector"/>'s bytes hold, checked against the rows it names: each is
    /// one of the object's own, and as many as the entry says. Kept for every entry sharing it.
    /// </summary>
    private DeletionVector Decode(Vector vector)
    {
        DeletionVector deletions = DeletionVector.FromBytes((vector.Encoded() ?? throw Unresolved()).Bytes.Span);
        if (deletions.Count != DeletedRows || deletions.EndOf(deletions.Runs - 1) > PhysicalRows)
        {
            throw new CommitFormatException("An object entry deletes other rows than it counts, or a row past the object's own.");
        }

        return vector.Decoded = deletions;
    }

    /// <summary>
    /// The entry <paramref name="value"/> holds, its tagged fields and its vector's bytes slices of
    /// <paramref name="memory"/>, the same bytes, or with <paramref name="copy"/> copies of them.
    /// </summary>
    private static ObjectEntry Parse(ReadOnlySpan<byte> value, ReadOnlyMemory<byte> memory, bool copy)
    {
        int at = 0;
        // Each length against what is left, where a sum past an int wrapped under the length and a slice threw.
        int length = Length(Read(value, ref at), "key");
        if (length > value.Length - at)
        {
            throw new CommitFormatException("An object entry's key runs past its bytes.");
        }

        string key = Encoding.UTF8.GetString(value.Slice(at, length));
        at += length;
        UInt128 uid = ReadHash(value, ref at);
        long rows = Count(Read(value, ref at));
        long bytes = Count(Read(value, ref at));
        UInt128 hash = ReadHash(value, ref at);
        ulong listed = Read(value, ref at);
        if (listed > (ulong)((value.Length - at) / PageReference.Bytes))
        {
            throw new CommitFormatException("An object entry's fragment list is cut short.");
        }

        PageReference[] references = listed == 0 ? [] : new PageReference[(int)listed];
        for (int i = 0; i < references.Length; i++)
        {
            references[i] = PageReference.Read(value[at..]);
            at += PageReference.Bytes;
        }

        int summaries = Length(Read(value, ref at), "summaries");
        if (summaries > value.Length - at)
        {
            throw new CommitFormatException("An object entry's summaries run past its bytes.");
        }

        ObjectSummaries bounds = ObjectSummaries.FromBytes(value.Slice(at, summaries));
        at += summaries;
        Range tagged = FieldsAt(value, ref at);
        ReadOnlyMemory<byte> fields = copy ? value[tagged].ToArray() : memory[tagged];
        if (at == value.Length)
        {
            return new ObjectEntry(key, uid, rows, bytes, hash, references, bounds, 0, PageReference.None, null, fields, null);
        }

        long deleted = Count(Read(value, ref at));
        int encoded = Length(Read(value, ref at), "deletion vector");
        if (deleted <= 0 || deleted > long.MaxValue - rows)
        {
            throw new CommitFormatException("An object entry's deleted rows are none, or more than a long holds.");
        }

        if (encoded == 0)
        {
            // A vector out of line: its reference, to the entry's end.
            if (value.Length - at != PageReference.Bytes)
            {
                throw new CommitFormatException("An object entry's vector out of line is not one reference to its end.");
            }

            PageReference lies = PageReference.Read(value[at..]);
            if (!lies.Exists || lies.Length == 0)
            {
                throw new CommitFormatException("An object entry's vector out of line names no bytes.");
            }

            return new ObjectEntry(key, uid, rows, bytes, hash, references, bounds, deleted, lies, new Vector(), fields, null);
        }

        if (at + encoded != value.Length)
        {
            throw new CommitFormatException("An object entry's deleted rows do not end where it does.");
        }

        ReadOnlyMemory<byte> vector = copy ? value.Slice(at, encoded).ToArray() : memory.Slice(at, encoded);
        return new ObjectEntry(key, uid, rows, bytes, hash, references, bounds, deleted, PageReference.None, new Vector(vector), fields, null);
    }

    /// <summary>
    /// Where the tagged fields that start at <paramref name="at"/>, past the summaries, lie, moved past; empty
    /// when the entry has none. They start with a zero, which no count of deleted rows is.
    /// </summary>
    private static Range FieldsAt(ReadOnlySpan<byte> value, ref int at)
    {
        if (at >= value.Length || value[at] != 0)
        {
            return at..at;
        }

        at++;
        int length = Length(Read(value, ref at), "fields");
        if (length > value.Length - at)
        {
            throw new CommitFormatException("An object entry's tagged fields run past its bytes.");
        }

        if (length == 0)
        {
            throw new CommitFormatException("An object entry's tagged fields are empty, which no writer writes.");
        }

        int start = at;
        at += length;
        return start..at;
    }

    /// <summary>
    /// Moves past the tagged fields that start at <paramref name="at"/>, if there are any: an entry
    /// read in place reaches its deleted rows past them.
    /// </summary>
    /// <returns>Whether there were fields.</returns>
    private static bool SkipFields(ReadOnlySpan<byte> value, ref int at)
    {
        if (at >= value.Length || value[at] != 0)
        {
            return false;
        }

        at++;
        int length = Length(Read(value, ref at), "fields");
        Skip(value, ref at, length);
        return true;
    }

    /// <summary>A length a varint states, which is not one past an int on a format this code wrote.</summary>
    private static int Length(ulong value, string what) =>
        value > int.MaxValue ? throw new CommitFormatException($"An object entry's {what} is longer than an entry can be.") : (int)value;

    /// <summary>A count a varint states, which is not one past a long on a format this code wrote.</summary>
    private static long Count(ulong value) =>
        value > long.MaxValue ? throw new CommitFormatException("An object entry counts its rows or its bytes past a long.") : (long)value;

    /// <summary>
    /// An entry's deletion vector as far as it is known: its bytes once in hand, the vector they
    /// decode to once asked for, and their identity once compared. Either may be learned by any
    /// entry that shares it, on any thread: each is published whole, and two threads that learn one
    /// at once learn the same.
    /// </summary>
    private sealed class Vector
    {
        private DeletionVector? _decoded;
        private EncodedVector? _encoded;

        /// <summary>A vector given whole, encoded when its bytes are first asked for.</summary>
        internal Vector(DeletionVector decoded) => _decoded = decoded;

        /// <summary>A vector whose bytes are in hand, decoded when it is first asked for.</summary>
        internal Vector(ReadOnlyMemory<byte> bytes) => _encoded = new EncodedVector(bytes);

        /// <summary>A vector that lies out of line and was not read yet.</summary>
        internal Vector()
        {
        }

        /// <summary>Whether its bytes or the vector itself are in hand.</summary>
        internal bool InHand => Volatile.Read(ref _encoded) is not null || Volatile.Read(ref _decoded) is not null;

        /// <summary>The vector, once decoded or given.</summary>
        internal DeletionVector? Decoded
        {
            get => Volatile.Read(ref _decoded);
            set => Volatile.Write(ref _decoded, value);
        }

        /// <summary>Its encoded length, known without encoding it; 0 while neither its bytes nor the vector are in hand.</summary>
        internal int Length => Volatile.Read(ref _encoded) is { } encoded ? encoded.Bytes.Length : Volatile.Read(ref _decoded)?.EncodedBytes ?? 0;

        /// <summary>Its bytes: those in hand, or the vector's encoding, made once; null while neither is in hand.</summary>
        internal EncodedVector? Encoded()
        {
            if (Volatile.Read(ref _encoded) is { } encoded)
            {
                return encoded;
            }

            if (Volatile.Read(ref _decoded) is not { } decoded)
            {
                return null;
            }

            encoded = new EncodedVector(decoded.ToBytes());
            return Interlocked.CompareExchange(ref _encoded, encoded, null) ?? encoded;
        }

        /// <summary>Takes the bytes read from where the vector lies.</summary>
        internal void Fetched(ReadOnlyMemory<byte> bytes) => Interlocked.CompareExchange(ref _encoded, new EncodedVector(bytes), null);
    }

    /// <summary>
    /// An entry's counts of its deleted rows as far as they are known: their bytes once in hand, the counts they decode to
    /// once asked for; learned by any entry that shares them, on any thread, each published whole.
    /// </summary>
    private sealed class Negatives
    {
        private byte[]? _bytes;
        private DeletedCounts? _counts;

        /// <summary>Counts given whole, a delete's, their bytes made at once for the commit that places them.</summary>
        internal Negatives(DeletedCounts counts)
        {
            _counts = counts;
            _bytes = counts.ToBytes();
        }

        /// <summary>Counts that lie in a commit object and were not read yet.</summary>
        internal Negatives()
        {
        }

        /// <summary>Their bytes; null while they were not read.</summary>
        internal byte[]? Bytes => Volatile.Read(ref _bytes);

        /// <summary>The counts, once decoded or given.</summary>
        internal DeletedCounts? Counts
        {
            get => Volatile.Read(ref _counts);
            set => Volatile.Write(ref _counts, value);
        }

        /// <summary>Takes the bytes read from where the counts lie.</summary>
        internal void Fetched(ReadOnlyMemory<byte> bytes) => Interlocked.CompareExchange(ref _bytes, bytes.ToArray(), null);
    }

    /// <summary>A vector's bytes, and their length and hash once asked for, which is what a reference to them carries.</summary>
    private sealed class EncodedVector(ReadOnlyMemory<byte> bytes)
    {
        private UInt128 _hash;
        private bool _hashed;

        internal ReadOnlyMemory<byte> Bytes { get; } = bytes;

        internal (int Length, UInt128 Hash) Identity
        {
            get
            {
                if (!Volatile.Read(ref _hashed))
                {
                    _hash = System.IO.Hashing.XxHash128.HashToUInt128(Bytes.Span);
                    Volatile.Write(ref _hashed, true);
                }

                return (Bytes.Length, _hash);
            }
        }
    }

    private static Span<byte> Write(Span<byte> destination, ulong value)
    {
        int at = 0;
        while (value >= 0x80)
        {
            destination[at++] = (byte)(value | 0x80);
            value >>= 7;
        }

        destination[at++] = (byte)value;
        return destination[at..];
    }

    private static Span<byte> WriteHash(Span<byte> destination, UInt128 value)
    {
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(destination, (ulong)(value >> 64));
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(destination[8..], (ulong)value);
        return destination[16..];
    }

    private static ulong Read(ReadOnlySpan<byte> value, ref int at)
    {
        ulong result = 0;
        int shift = 0;
        while (true)
        {
            if (at >= value.Length)
            {
                throw new CommitFormatException("An object entry ends inside a varint.");
            }

            byte b = value[at++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                return result;
            }

            shift += 7;
            if (shift > 63)
            {
                throw new CommitFormatException("A varint of more than ten bytes is not a varint.");
            }
        }
    }

    private static UInt128 ReadHash(ReadOnlySpan<byte> value, ref int at)
    {
        if (at + 16 > value.Length)
        {
            throw new CommitFormatException("An object entry's hash is cut short.");
        }

        UInt128 hash = ((UInt128)System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(value[at..]) << 64)
            | System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(value[(at + 8)..]);
        at += 16;
        return hash;
    }
}
