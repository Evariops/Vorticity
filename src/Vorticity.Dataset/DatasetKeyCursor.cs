using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Expressions;
using Vorticity.Keys;
using Vorticity.RowEncoding;
using Vorticity.Scanning;

namespace Vorticity.Dataset;

/// <summary>
/// A cursor over the keys of one column across every object of one version, in key order: the
/// objects' own cursors merged, the open ones in a heap by their key, so that a step costs the
/// logarithm of the cursors open rather than a pass over every object.
/// </summary>
/// <remarks>
/// <para>
/// On the sort key an object's cursor opens only once it could hold the next key. Walking
/// up, its tree key is an exact lower bound on its keys. Walking down, its entry bounds them from above, by the last key
/// it states or the greatest value its statistics give a number (<see cref="LastOf"/>); the levels above 0 are key-disjoint,
/// so the tree key of the next object of its level is a strict upper bound on them besides; an object nothing bounds opens
/// at the seek. A seek past an object's last key leaves it closed, a rank below one counts its rows, and the objects a walk
/// is sure to open are opened side by side (<see cref="OpenTogetherAsync"/>). On any other column every
/// object's cursor opens at the first seek. The heap is a min-heap walking up and a max-heap
/// walking down, and a step against its direction re-seeks every object at the current entry, as
/// the core's merge of runs does: the entries are ordered by key, then by the dataset's row, so the
/// entry just past the current one is known whatever the objects' cursors did before.
/// </para>
/// <para>
/// The objects are found in their levels' trees as the walk reaches them: a seek goes down one path
/// of each level, and a step reads a page only when it crosses into one, so that a seek costs the
/// depth of the trees whatever the number of objects. The pages and the objects' entries are parsed
/// once per version and shared by its walks; an object's state in a walk is the cursor's own, made
/// once the walk reaches it.
/// </para>
/// </remarks>
internal sealed partial class DatasetKeyCursor : IKeyWalker
{
    private readonly DatasetSnapshot _version;
    private readonly DatasetKey _key;
    private readonly bool _bounded;
    private readonly bool _distinct;
    private readonly bool _indexes;

    // Per level, where the walk stands among its objects; per leaf the walk read, the state of its
    // objects, each made once the walk reaches it; and the objects reached, whose state a new walk
    // resets.
    private readonly LevelWalk[] _levels;
    private readonly Dictionary<ParsedPage, Slot?[]> _leaves = [];
    private readonly List<Slot> _reached = [];

    // The objects whose cursor is on an entry, a binary heap by key in the walk's direction, a tie
    // going to the earlier object walking up and to the later one walking down, so that the
    // walk's entry is the top's.
    private Slot[] _heap = [];
    private int _live;

    // +1 while the walk goes up and the heap is a min-heap, -1 while it goes down and is a max-heap.
    private int _direction = 1;

    // The objects a distinct step moves past the current key, gathered before any of them moves: at
    // most the heap, whose length it keeps.
    private Slot[] _moved = [];

    // The top's key, row-encoded, which the bounds of the objects still waiting are compared with.
    private byte[] _topKey = [];

    // The key the walk was sought at, row-encoded; null for a walk from an end.
    private byte[]? _sought;

    // Walking down, the objects taken from their levels and not opened, by their last key, the greatest last: one opens once
    // the walk's next key may lie at or below it. Walking up, the objects taken to be opened together.
    private readonly List<Slot> _taken = [];

    // The bound the objects taken together reach up to, kept from one taking to the next.
    private byte[] _reach = [];
    private int _reachLength;

    // The objects the key ranked last cut.
    private readonly List<Slot> _cut = [];

    // How the walk positions an object it opens: on its first or last entry, or relative to the
    // target, the objects before the pivot by one operator and the others by another. The pivot is
    // the object a step against the heap's direction starts from; it steps rather than seeks. In a selection, which positions
    // none so, it is the object whose entry the round bounds in the others.
    private Anchor _anchor;
    private FilterLiteral _target;
    private SeekMode _beforePivot;
    private SeekMode _fromPivot;
    private Slot? _pivot;
    private Slot? _current;
    private bool _disposed;

    // Under a partition, the tree's keys lead with it: a bounded walk keeps to each level's partitions one by one, a walk
    // of each in the order of the key, which knows its partition's first object for a walk down.
    private readonly bool _partitioned;

    // Whether the key holds fewer values than the tree's keys past the partition: an object's bound is the leading part of
    // its tree key, which its keys reach rather than pass, and a key's encoding seeks the tree's keys as a prefix of them.
    private readonly bool _truncated;

    // The walks of the levels a walk stands in: every level's own, or under a partition upward one of each partition of each.
    private readonly List<LevelWalk> _walks = [];

    // Counted each time a walk's next object moves or the walks change (Waiting), and the answer kept at that count.
    private long _walksMoved;
    private long _waitingAt = -1;
    private int _waitingDirection;
    private LevelWalk? _waiting;

    private DatasetKeyCursor(DatasetSnapshot version, DatasetKey key, bool bounded, bool distinct, bool indexes)
    {
        // A read of the version from its opening to its disposal: the objects a later commit retires stay open for it.
        version.BeginRead();
        _version = version;
        _key = key;
        _bounded = bounded;
        _distinct = distinct;
        _indexes = indexes;
        _partitioned = version.Schema.Partitioned;
        _truncated = bounded && version.Schema.Tree is { } tree && key.Paths.Count < tree.Count - (_partitioned ? 1 : 0);
        _levels = new LevelWalk[version.Levels.Count];
        for (int level = 0; level < _levels.Length; level++)
        {
            _levels[level] = new LevelWalk(this, level, version.Levels[level]);
        }
    }

    /// <summary>
    /// The bytes of <paramref name="key"/>, a tree key past its partition without its uid, that bound an object of it: the
    /// values of the walk's key, all of them unless <see cref="_truncated"/>; the whole key when its values do not walk.
    /// </summary>
    internal int BoundLength(ReadOnlySpan<byte> key)
    {
        if (!_truncated || key.IsEmpty)
        {
            return key.Length;
        }

        int length = _version.Schema.Tree!.PrefixLength(key, _key.Paths.Count, from: _partitioned ? 1 : 0);
        return length < 0 ? key.Length : length;
    }

    /// <summary>Where the objects a walk opens are positioned.</summary>
    private enum Anchor : byte
    {
        /// <summary>On their first entry.</summary>
        First,

        /// <summary>On their last entry.</summary>
        Last,

        /// <summary>Relative to the walk's target key.</summary>
        Target,
    }

    /// <summary>What the walk does with an object once its cursor is open (<see cref="OpenAsync(List{Slot}, Then, FilterLiteral, CancellationToken)"/>).</summary>
    private enum Then : byte
    {
        /// <summary>Nothing more.</summary>
        Nothing,

        /// <summary>Positions it as the walk's anchor says.</summary>
        Position,

        /// <summary>Counts its entries before a key, into <see cref="Slot.Cut"/>.</summary>
        Rank,

        /// <summary>Puts it on the first of its candidates (<see cref="Slot.Low"/>), when it has any.</summary>
        ToLow,

        /// <summary>Puts it on <see cref="Slot.Cut"/>, when it has candidates.</summary>
        ToCut,

        /// <summary>Counts its entries before the round's pivot (<see cref="_pivot"/>), into <see cref="Slot.Cut"/>.</summary>
        Bound,

        /// <summary>Puts it where the selection leaves it, when it holds an entry there.</summary>
        Place,
    }

    /// <summary>
    /// How many objects' cursors the walk has opened. A seek on the sort key opens at most
    /// level 0's objects and one per level above it; a walk opens the rest as it reaches them.
    /// </summary>
    public int Cursors => Volatile.Read(ref _cursors);

    // Counted as each object's cursor opens, the walk opening several at once (OpenAsync).
    private int _cursors;

    /// <summary>Whether the cursor is positioned on an entry.</summary>
    public bool IsValid => !_disposed && _current is not null;

    /// <summary>Whether the entries carry rows, which every object's cursor does: the merge opens them over sources with rows.</summary>
    public bool HasRows => _current is null || _current.Cursor!.HasRows;

    /// <summary>The current entry's key.</summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned.</exception>
    public FilterLiteral Key => Positioned().Cursor!.Key;

    /// <summary>The current entry's key as bytes, empty for a key whose values are not bytes.</summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned.</exception>
    public ReadOnlySpan<byte> KeyBytes => Positioned().Cursor!.KeyBytes;

    /// <summary>The current entry's row among the dataset's, counted as a scan of the version counts them.</summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned.</exception>
    public long Row
    {
        get
        {
            Slot slot = Positioned();
            return slot.FirstRow + slot.Entry.Deletions.Logical(slot.Cursor!.Row);
        }
    }

    /// <summary>The object the current entry lives in.</summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned.</exception>
    public ObjectEntry Object => Positioned().Entry;

    /// <summary>
    /// Prepares a walk of the sort key over the objects of the dataset's current version. The
    /// cursor comes back unpositioned, with no object opened; seek it first.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="dataset"/> is null.</exception>
    /// <remarks>
    /// The key walked is the columns every object's rows lie in the order of (<see cref="DatasetSchema.ObjectOrder"/>): the
    /// sort key's own under a partition, the service then the sequence under <c>(Service, Bucket(Sequence), Sequence)</c>.
    /// Under a partition, a walk keeps to each partition of each level, either way, and opens an object of each partition,
    /// as a walk with none opens an object of each level.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The dataset declares no sort key, or one whose first component orders no column.</exception>
    public static ValueTask<DatasetKeyCursor> OpenAsync(
        VortexDataset dataset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataset);
        DatasetSnapshot version = dataset.Snapshot;
        if (version.Schema.Key is { } key)
        {
            return OpenAsync(version, key, bounded: true, distinct: false, indexes: true, cancellationToken);
        }

        ColumnOrder order = version.Schema.ObjectOrder ?? throw new InvalidOperationException(version.Schema.Keyed
            ? "A key-ordered walk walks the columns the sort key orders; this dataset's first component, a variant key's read or a function its column does not follow, orders none. Walk a column with a key source instead."
            : "A key-ordered walk needs a sort key; this dataset declares none, and a scan delivers its rows in the order they were written.");
        return OpenAsync(
            version, DatasetKey.OfLayout(order.Paths, version.Schema.DType)!, Leads(order, order.Paths.Length), distinct: false, indexes: true, cancellationToken);
    }

    /// <summary>
    /// Prepares a walk of one column over the objects of <paramref name="version"/>: the sort
    /// key's own walk when the column is that key, a walk that opens every object otherwise. The
    /// layout's first key column is walked in each object's own order, whatever else it is, and as
    /// the key's own walk when it is the first component as it is, each object bounded by its tree
    /// key's first value.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="path"/> names no column of the dataset.</exception>
    internal static ValueTask<DatasetKeyCursor> OpenAsync(
        DatasetSnapshot version, string path, bool distinct, bool indexes, CancellationToken cancellationToken)
    {
        DatasetKey? key = version.Schema.Key;
        bool keyed = key is { IsComposite: false } && string.Equals(key.Paths[0], path, StringComparison.Ordinal);
        ColumnOrder? order = version.Schema.ObjectOrder;
        bool leading = order is not null && string.Equals(order.Paths[0], path, StringComparison.Ordinal);
        DatasetKey walked = keyed ? key!
            : leading ? DatasetKey.OfLayout([path], version.Schema.DType)!
            : DatasetKey.For([path], version.Schema.DType)!;
        return OpenAsync(version, walked, keyed || (leading && Leads(order!, 1)), distinct, indexes, cancellationToken);
    }

    /// <summary>Whether the first <paramref name="count"/> columns of <paramref name="order"/> are the key's first components as they are, the tree's keys holding their values first past the partition.</summary>
    private static bool Leads(ColumnOrder order, int count)
    {
        for (int i = 0; i < count; i++)
        {
            if (order.Positions[i] != i)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Which key source a walk of <paramref name="path"/> would use, summed over the objects: each
    /// one is opened for its tail, and the first that has no source ends the answer, since the walk
    /// would refuse it.
    /// </summary>
    internal static async ValueTask<KeyPlan> ExplainAsync(
        DatasetSnapshot version, string path, bool indexes, CancellationToken cancellationToken)
    {
        KeySourceKind? source = null;
        int runs = 0;
        long? entries = 0;
        bool hasRows = true;
        List<KeySourceRejection> rejected = [];
        await foreach (PositionedObject held in version
            .WalkAsync(null, 0, long.MaxValue, null, cancellationToken).ConfigureAwait(false))
        {
            KeyPlan? plan = null;
            ObjectLease lease = await version.RentAsync(held.Entry, cancellationToken).ConfigureAwait(false);
            await using (lease.ConfigureAwait(false))
            {
                // An object of an earlier schema holds the column under the name it had then, and
                // one that lacks the column holds only nulls, which are no entries.
                string? named = version.Schema.ColumnsOf(lease.File.DType, held.Entry.Key) is { } columns
                    ? columns.SourcePath(path)
                    : path;
                if (named is not null)
                {
                    KeyCursorBuilder keys = lease.File.Keys(named);
                    plan = await (indexes ? keys : keys.WithSource(KeySourceKind.SortedColumn))
                        .ExplainAsync(cancellationToken).ConfigureAwait(false);
                }
            }

            if (plan is null)
            {
                continue;
            }

            foreach (KeySourceRejection rejection in plan.Rejected)
            {
                KeySourceRejection named = rejection with { Reason = $"'{held.Entry.Key}': {rejection.Reason}" };
                if (plan.Source == KeySourceKind.None || !rejected.Exists(known => known.Source == rejection.Source))
                {
                    rejected.Add(named);
                }
            }

            if (plan.Source == KeySourceKind.None)
            {
                return new KeyPlan(path, KeySourceKind.None, runs, null, false, rejected);
            }

            // Objects served by different sources report the more general one, which sorted runs are.
            source = source is null || source == plan.Source ? plan.Source : KeySourceKind.SortedRuns;
            runs += plan.Runs;
            entries = entries is { } known && plan.EntryCount is { } count ? known + count : null;
            hasRows &= plan.HasRows;
        }

        return new KeyPlan(path, source ?? KeySourceKind.None, runs, entries, hasRows, rejected);
    }

    /// <summary>Positions on the smallest key.</summary>
    public async ValueTask<bool> SeekFirstAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await BeginAsync(1, Anchor.First, null, inclusive: true, cancellationToken).ConfigureAwait(false);
        await ResolveAsync(cancellationToken).ConfigureAwait(false);
        return Choose();
    }

    /// <summary>
    /// Positions on the largest key's last entry, walking down from it; on a distinct walk, on that
    /// key's first entry.
    /// </summary>
    public async ValueTask<bool> SeekLastAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await BeginAsync(-1, Anchor.Last, null, inclusive: true, cancellationToken).ConfigureAwait(false);
        await ResolveAsync(cancellationToken).ConfigureAwait(false);
        return Choose() && (!_distinct || await FirstOfKeyAsync(cancellationToken).ConfigureAwait(false));
    }

    /// <summary>
    /// Positions relative to a key, given in the key's domain: the row encoding of the tuple for a
    /// composite key. <see cref="SeekMode.AtOrBefore"/> and <see cref="SeekMode.Before"/> walk down from
    /// where they land, and on a distinct walk land on that key's first entry.
    /// </summary>
    public async ValueTask<bool> SeekAsync(
        FilterLiteral key, SeekMode op = SeekMode.AtOrAfter, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (op is SeekMode.AtOrBefore or SeekMode.Before)
        {
            return await SeekDownAsync(key, op, cancellationToken).ConfigureAwait(false)
                && (!_distinct || await FirstOfKeyAsync(cancellationToken).ConfigureAwait(false));
        }

        // Every cursor goes to the lower bound even for an exact seek, exactness being decided on
        // the winner afterwards: seeking each one exactly would invalidate the cursors whose object
        // does not hold the key, and truncate their rows out of the rest of the merge.
        if (!await SeekUpAsync(key, op == SeekMode.Exact ? SeekMode.AtOrAfter : op, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        if (op == SeekMode.Exact && KeyCursor.Compare(Key, key) != 0)
        {
            _current = null;
            return false;
        }

        return true;
    }

    /// <summary>
    /// Positions on the entry of rank <paramref name="rank"/> in key order: a near one by walking
    /// to it from the first, a far one by a selection over the objects' cursors.
    /// </summary>
    /// <remarks>
    /// A walk costs a step per entry before the rank; the selection, which opens the objects a walk
    /// would open, a few rounds of a bound in each of them. Below one entry per object the walk is
    /// the cheaper, whether the objects interleave or not.
    /// </remarks>
    public async ValueTask<bool> SeekRankAsync(long rank, CancellationToken cancellationToken = default)
    {
        if (rank < 0)
        {
            _current = null;
            return false;
        }

        if (rank >= _version.Levels.Entries)
        {
            return await SelectAsync(rank, cancellationToken).ConfigureAwait(false);
        }

        if (!await SeekFirstAsync(cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        for (long step = 0; step < rank; step++)
        {
            if (!await StepAsync(cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The entry of rank <paramref name="rank"/>, selected over the objects' cursors, each keeping
    /// the window of its own ranks still candidates.
    /// </summary>
    /// <remarks>
    /// On the sort key the objects take part in the order of their bounds, until they hold
    /// more entries than the rank, but those whose last key lies below the last one's bound, which hold only entries before
    /// the rank and count as their rows; the ones left waiting hold only keys at or above their bounds.
    /// Once the entry is found, the waiting objects whose bounds are at or below its key take part
    /// and the selection runs again, which can only find a smaller key, so none is left that could
    /// come before it. An object whose keys all come after the entry is not opened, as a walk
    /// would not open it. On any other column every object takes part. The walk goes up from the
    /// entry it lands on.
    /// </remarks>
    internal async ValueTask<bool> SelectAsync(long rank, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await BeginAsync(1, Anchor.First, null, inclusive: true, cancellationToken).ConfigureAwait(false);

        // The objects taken in the order of their bounds until their rows pass the rank: fewer entries than the rank asks for
        // lie below the last one's bound, so the entry lies at or past it, and an object whose last key is below it holds
        // only entries before the rank, counted by its rows and left closed.
        long rows = 0;
        while ((rows <= rank || !_bounded) && Waiting() is { } level)
        {
            if (_bounded)
            {
                Reach(Bound(level));
            }

            Slot slot = await level.TakeNextAsync(cancellationToken).ConfigureAwait(false);
            rows += slot.Entry.Rows;
            _taken.Add(slot);
        }

        long below = 0;
        int joining = 0;
        for (int i = 0; i < _taken.Count; i++)
        {
            Slot slot = _taken[i];
            if (_bounded && CountsBelow(slot, Reached))
            {
                below += slot.Entry.Rows;
            }
            else
            {
                _taken[joining++] = slot;
            }
        }

        _taken.RemoveRange(joining, _taken.Count - joining);
        await OpenAsync(_taken, Then.Nothing, default, cancellationToken).ConfigureAwait(false);
        rank -= below;
        long held = 0;
        foreach (Slot slot in _taken)
        {
            slot.Walked = true;
            slot.Count = slot.Cursor?.EntryCount ?? 0;
            held += slot.Count;
        }

        _taken.Clear();
        while (held <= rank && Waiting() is { } first)
        {
            // As many as may hold the entries still short, by their rows: none that one after another would not take.
            long most = held;
            for (LevelWalk? level = first; level is not null && most <= rank; level = Waiting())
            {
                Slot slot = await level.TakeNextAsync(cancellationToken).ConfigureAwait(false);
                most += slot.Entry.Rows;
                _taken.Add(slot);
            }

            held += await JoinAsync(cancellationToken).ConfigureAwait(false);
        }

        while (await RoundsAsync(rank, cancellationToken).ConfigureAwait(false))
        {
            await PlaceAsync(cancellationToken).ConfigureAwait(false);
            while (Waiting() is { } level && MayHoldNext(level))
            {
                _taken.Add(await level.TakeNextAsync(cancellationToken).ConfigureAwait(false));
            }

            if (_taken.Count > 0)
            {
                await JoinAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                if (_live > 0 && _heap[0].FirstRow < 0)
                {
                    _heap[0].FirstRow = await FirstRowAsync(_heap[0], cancellationToken).ConfigureAwait(false);
                }

                return Choose();
            }
        }

        Restart();
        return false;
    }

    /// <summary>The objects taken take part in a selection: opened side by side, and their entries counted.</summary>
    private async ValueTask<long> JoinAsync(CancellationToken cancellationToken)
    {
        await OpenAsync(_taken, Then.Nothing, default, cancellationToken).ConfigureAwait(false);
        long held = 0;
        foreach (Slot joined in _taken)
        {
            joined.Walked = true;
            joined.Count = joined.Cursor?.EntryCount ?? 0;
            held += joined.Count;
        }

        _taken.Clear();
        return held;
    }

    /// <summary>
    /// The rounds of a selection over the objects taking part, which leave each one's bound for the
    /// entry of rank <paramref name="rank"/> in its <see cref="Slot.Cut"/>.
    /// </summary>
    /// <remarks>
    /// A round takes a pivot among the candidates and bounds it in every object, in the merge's
    /// order: an earlier object counts the pivot's key's entries as before it, a later one as after
    /// it. Its rank rules out the candidates on its wrong side. The pivot is taken three ways in
    /// turn.
    /// <list type="bullet">
    /// <item>Where the rank would fall in the widest window, were its candidates spread like the
    /// others': over objects whose keys interleave, a few rounds close in on the entry.</item>
    /// <item>Where it would fall were the windows laid end to end in the order of their first keys:
    /// over objects that do not overlap, as a compacted level's, that is the entry itself.</item>
    /// <item>The middle below which half the candidates lie, each object standing on its own middle
    /// and counting for its window: a quarter of them at least are ruled out, whatever the keys,
    /// so the rounds are O(log N).</item>
    /// </list>
    /// </remarks>
    private async ValueTask<bool> RoundsAsync(long rank, CancellationToken cancellationToken)
    {
        List<Slot> slots = _reached;
        for (int s = 0; s < slots.Count; s++)
        {
            Slot slot = slots[s];
            slot.Low = 0;
            slot.High = slot.Walked ? slot.Count : 0;
            slot.Cut = 0;
        }

        for (int round = 0; ; round++)
        {
            _live = 0;
            long ruledOut = 0;
            long candidates = 0;
            Slot? widest = null;
            for (int s = 0; s < slots.Count; s++)
            {
                Slot slot = slots[s];
                long width = slot.Width;
                ruledOut += slot.Low;
                candidates += width;
                widest = width > 0 && (widest is null || width > widest.Width) ? slot : widest;
            }

            if (widest is null || rank < ruledOut || rank >= ruledOut + candidates)
            {
                return false;
            }

            Slot pivot = widest;
            if (round % 3 == 0)
            {
                long width = widest.Width;
                long offset = Math.Clamp((long)((double)(rank - ruledOut) * width / candidates), 0, width - 1);
                widest.Cut = widest.Low + offset;
                await widest.Cursor!.SeekRankAsync(widest.Cut, cancellationToken).ConfigureAwait(false);
            }
            else if (round % 3 == 1)
            {
                // The merge's heap orders the windows by their first keys, and gives them back until
                // their widths pass the rank.
                await OpenAsync(slots, Then.ToLow, default, cancellationToken).ConfigureAwait(false);
                PushCandidates();

                long counted = 0;
                while (_live > 0)
                {
                    pivot = PopTop();
                    if (counted + pivot.Width > rank - ruledOut)
                    {
                        break;
                    }

                    counted += pivot.Width;
                }

                pivot.Cut = pivot.Low + Math.Clamp(rank - ruledOut - counted, 0, pivot.Width - 1);
                await pivot.Cursor!.SeekRankAsync(pivot.Cut, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // The merge's heap orders the middles, and gives them back smallest first until half
                // the candidates are counted.
                for (int s = 0; s < slots.Count; s++)
                {
                    slots[s].Cut = slots[s].Low + (slots[s].Width >> 1);
                }

                await OpenAsync(slots, Then.ToCut, default, cancellationToken).ConfigureAwait(false);
                PushCandidates();

                long counted = 0;
                while (_live > 0 && 2 * counted < candidates)
                {
                    pivot = PopTop();
                    counted += pivot.Width;
                }
            }

            _pivot = pivot;
            await OpenAsync(slots, Then.Bound, default, cancellationToken).ConfigureAwait(false);
            long before = 0;
            for (int s = 0; s < slots.Count; s++)
            {
                before += slots[s].Cut;
            }

            if (before == rank)
            {
                return true;
            }

            for (int s = 0; s < slots.Count; s++)
            {
                Slot slot = slots[s];
                if (before < rank)
                {
                    slot.Low = Math.Max(slot.Low, slot.Cut);
                }
                else
                {
                    slot.High = Math.Min(slot.High, slot.Cut);
                }
            }

            if (before < rank)
            {
                pivot.Low = pivot.Cut + 1;
            }
        }
    }

    /// <summary>The objects a round put on one of their candidates, in the heap.</summary>
    private void PushCandidates()
    {
        foreach (Slot slot in _reached)
        {
            if (slot.Width > 0 && slot.Live)
            {
                Push(slot);
            }
        }
    }

    /// <summary>
    /// Every object taking part on its bound, in the heap, and the merge resumed from there: a
    /// waiting object opens on its first entry once the walk reaches its bound.
    /// </summary>
    private async ValueTask PlaceAsync(CancellationToken cancellationToken)
    {
        _live = 0;
        _anchor = Anchor.First;
        await OpenAsync(_reached, Then.Place, default, cancellationToken).ConfigureAwait(false);
        foreach (Slot slot in _reached)
        {
            if (slot.Live)
            {
                Push(slot);
            }
        }
    }

    /// <summary>Moves to the next entry in key order; on a distinct walk, to the next key.</summary>
    public ValueTask<bool> NextAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_current is null)
        {
            return new ValueTask<bool>(false);
        }

        if (_distinct)
        {
            return NextKeyAsync(cancellationToken);
        }

        return _direction > 0 ? StepAsync(cancellationToken) : TurnAsync(cancellationToken);
    }

    /// <summary>
    /// Moves to the previous entry in key order; on a distinct walk, to the previous key's first
    /// entry.
    /// </summary>
    public ValueTask<bool> PreviousAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_current is null)
        {
            return new ValueTask<bool>(false);
        }

        if (_distinct)
        {
            return PrevDistinctAsync(cancellationToken);
        }

        return _direction < 0 ? StepAsync(cancellationToken) : TurnAsync(cancellationToken);
    }

    /// <summary>
    /// Moves to the first entry of the next distinct key: walking up, every object positioned on
    /// the current key steps past it, and the others stay where they are; walking down, the walk
    /// turns and seeks past it.
    /// </summary>
    public ValueTask<bool> NextKeyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_current is null)
        {
            return new ValueTask<bool>(false);
        }

        return _direction > 0 ? PastKeyAsync(cancellationToken) : SeekUpAsync(Key, SeekMode.After, cancellationToken);
    }

    /// <summary>
    /// Moves to the last entry of the previous distinct key: walking down, every object positioned
    /// on the current key steps past it; walking up, the walk turns and seeks before it.
    /// </summary>
    public ValueTask<bool> PreviousKeyAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_current is null)
        {
            return new ValueTask<bool>(false);
        }

        return _direction < 0 ? PastKeyAsync(cancellationToken) : SeekDownAsync(Key, SeekMode.Before, cancellationToken);
    }

    /// <summary>
    /// How many entries across the objects have a key below <paramref name="key"/>. On the sort key only the objects the key
    /// may cut are opened, side by side: one whose lower bound is at or above it counts none, one whose last key is below it
    /// its rows, and so do, of a key-disjoint level, the objects before the last whose bound is below it, by their pages' sums.
    /// </summary>
    public async ValueTask<long> RankAsync(FilterLiteral key, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        byte[]? sought = _bounded ? Encoded(key) : null;
        _cut.Clear();
        long rank = 0;
        foreach (LevelWalk level in _levels)
        {
            if (await level.RootAsync(cancellationToken).ConfigureAwait(false) is { } root)
            {
                rank += await CountUnderAsync(root, level.Disjoint && !_partitioned, sought, cancellationToken).ConfigureAwait(false);
            }
        }

        await OpenAsync(_cut, Then.Rank, key, cancellationToken).ConfigureAwait(false);
        foreach (Slot slot in _cut)
        {
            rank += slot.Cut;
        }

        return rank;
    }

    /// <summary>
    /// How many entries across the objects share the current key. An object positioned on it counts
    /// its own. Walking up, one that has stepped past it counts the entries between it and its
    /// position, which are all that key; walking down, one that is not on it counts the entries at
    /// or below the key that are not below it. One the walk has not positioned holds none, since it
    /// would have opened before the walk reached a key it could hold.
    /// </summary>
    /// <exception cref="InvalidOperationException">The cursor is not positioned.</exception>
    public async ValueTask<long> CountAtKeyAsync(CancellationToken cancellationToken = default)
    {
        FilterLiteral key = Key;
        long count = 0;
        foreach (Slot slot in _reached)
        {
            if (slot.Cursor is not { } cursor || !slot.Walked)
            {
                continue;
            }

            if (slot.Live && KeyCursor.Compare(cursor.Key, key) == 0)
            {
                count += await cursor.CountAtKeyAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (_direction < 0)
            {
                count += await cursor.UpperRankAsync(key, cancellationToken).ConfigureAwait(false)
                    - await cursor.RankAsync(key, cancellationToken).ConfigureAwait(false);
            }
            else if (slot.Live)
            {
                count += KeyCursor.Compare(cursor.Key, key) > 0
                    ? await cursor.RankAsync(cursor.Key, cancellationToken).ConfigureAwait(false)
                        - await cursor.RankAsync(key, cancellationToken).ConfigureAwait(false)
                    : 0;
            }
            else if (cursor.EntryCount is { } total)
            {
                count += total - await cursor.RankAsync(key, cancellationToken).ConfigureAwait(false);
            }
        }

        return count;
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _current = null;
        try
        {
            foreach (Slot slot in _reached)
            {
                if (slot.Cursor is not null)
                {
                    await slot.Cursor.DisposeAsync().ConfigureAwait(false);
                }

                if (slot.Lease is not null)
                {
                    await slot.Lease.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            // A cursor or a lease that failed to close ends the read all the same: counted for life, it would keep every
            // view a later commit retires open.
            _version.EndRead();
        }
    }

    /// <summary>
    /// A walk over the version's objects, which reads nothing of its trees until a seek: each level's
    /// pages are read as the walk first needs them.
    /// </summary>
    private static ValueTask<DatasetKeyCursor> OpenAsync(
        DatasetSnapshot version, DatasetKey key, bool bounded, bool distinct, bool indexes, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new ValueTask<DatasetKeyCursor>(new DatasetKeyCursor(version, key, bounded, distinct, indexes));
    }

    /// <summary>
    /// The entries below <paramref name="sought"/> that the entries under <paramref name="page"/> count with no object opened,
    /// the objects the key may cut added to <see cref="_cut"/>: every object when there is no key to seek. A level's
    /// objects come in the order of their bounds, so the first at or past the key ends the count; in a
    /// <paramref name="disjoint"/> level those before the last such one hold only smaller keys, whole pages of them.
    /// </summary>
    private async ValueTask<long> CountUnderAsync(ParsedPage page, bool disjoint, byte[]? sought, CancellationToken cancellationToken)
    {
        Slot?[]? slots = page.IsLeaf ? SlotsOf(page) : null;
        int below = sought is null || _partitioned ? page.Count : page.Below(sought, inclusive: false);

        // In a level disjoint by key, only the last of them may hold a key past it.
        int first = disjoint && sought is not null && EntriesAreRows ? Math.Max(below - 1, 0) : 0;
        long rank = page.RowsBefore(first);
        for (int i = first; i < below; i++)
        {
            if (slots is null)
            {
                ParsedPage child = await page.ChildAsync(i, _version.Pages, cancellationToken).ConfigureAwait(false);
                rank += await CountUnderAsync(child, disjoint, sought, cancellationToken).ConfigureAwait(false);
                continue;
            }

            Slot slot = SlotOf(page, slots, i);
            if (sought is not null && _partitioned && BoundOf(slot.TreeKey).Span.SequenceCompareTo(sought) >= 0)
            {
                continue;
            }

            if (sought is not null && CountsBelow(slot, sought))
            {
                rank += slot.Entry.Rows;
            }
            else
            {
                _cut.Add(slot);
            }
        }

        return rank;
    }

    /// <summary>
    /// The values an object's tree key leads with past its partition and before its uid, on which its rows are ordered; empty
    /// when the partition does not walk.
    /// </summary>
    private ReadOnlyMemory<byte> BoundOf(ReadOnlyMemory<byte> treeKey) => PastPartition(VortexDataset.OrderOf(treeKey));

    /// <summary><paramref name="key"/>, a key of the version's tree, past its partition; empty when the partition does not walk.</summary>
    private ReadOnlyMemory<byte> PastPartition(ReadOnlyMemory<byte> key)
    {
        if (!_partitioned)
        {
            return key;
        }

        int length = _version.Schema.Tree!.PrefixLength(key.Span, 1);
        return length < 0 ? default : key[length..];
    }

    /// <summary>
    /// A bound at or above every entry of an object of a walk of the sort key, as the walk's keys are encoded, worked out once
    /// a walk: the last key its entry states, past the partition, or the greatest value its statistics give the key's one
    /// column, which bounds a number's keys where the entry states none or a null, its nulls last and no entries. Empty when
    /// neither says.
    /// </summary>
    private ReadOnlyMemory<byte> LastOf(Slot slot)
    {
        if (slot.Last is { } known)
        {
            return known;
        }

        ReadOnlyMemory<byte> last = slot.Entry.LastKey.IsEmpty ? default : PastPartition(slot.Entry.LastKey);
        bool nulls = _key.MayHoldNull;
        if (!last.IsEmpty)
        {
            nulls = _key.MayHoldNull && RowEncoder.ReadFirstValue(last.Span, _key.LeadingType).Kind == FilterLiteralKind.Null;
        }

        if ((last.IsEmpty || nulls) && !_key.IsComposite)
        {
            last = DatasetScanBuilder.HasKeyOrderBounds(_key.LeadingType) && slot.Entry.Summaries.TryGet(_key.LeadingPath, out ColumnSummary column)
                && column.HasMax && column.Max.Kind != FilterLiteralKind.Null
                ? _key.Encode([column.Max])
                : default;
        }

        slot.Last = last;
        slot.HoldsNull = nulls;
        return last;
    }

    /// <summary>
    /// Whether an object's entries are its rows but those whose key is null, which come last in it: a composite key's entries
    /// leave out the tuples a null is in, wherever they lie.
    /// </summary>
    private bool EntriesAreRows => !_key.IsComposite || !_key.MayHoldNull;

    /// <summary>
    /// Whether every entry of an object lies below <paramref name="key"/>, encoded as the walk's keys are and no null, and its
    /// rows count them, none with a null key among them: such an object is counted without it open.
    /// </summary>
    private bool CountsBelow(Slot slot, ReadOnlySpan<byte> key) =>
        LastOf(slot) is { IsEmpty: false } last && last.Span.SequenceCompareTo(key) < 0 && EntriesAreRows && !slot.HoldsNull;

    /// <summary>The walk's state of a leaf's objects: an array made the first time the walk reads the leaf.</summary>
    private Slot?[] SlotsOf(ParsedPage leaf)
    {
        if (!_leaves.TryGetValue(leaf, out Slot?[]? slots))
        {
            slots = new Slot?[leaf.Count];
            _leaves.Add(leaf, slots);
        }

        return slots;
    }

    /// <summary>The walk's state of entry <paramref name="index"/> of a leaf, made the first time the walk reaches it.</summary>
    private Slot SlotOf(ParsedPage leaf, Slot?[] slots, int index)
    {
        if (slots[index] is { } slot)
        {
            return slot;
        }

        slot = new Slot(leaf.ObjectAt(index), leaf.Key(index));
        slots[index] = slot;
        _reached.Add(slot);
        return slot;
    }

    /// <summary>The encoded minimum of the object past the place of <paramref name="level"/>; empty off the sort key, where none is known.</summary>
    private ReadOnlySpan<byte> Bound(LevelWalk level) => _bounded ? level.NextBound : default;

    /// <summary>
    /// One step of the merge in the heap's direction: the object that was chosen moves on, the
    /// others keep their entry.
    /// </summary>
    private async ValueTask<bool> StepAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_current is not { } slot)
        {
            return false;
        }

        // The current entry is the top's: its cursor moves on and sinks to its place, or leaves.
        slot.Live = _direction > 0
            ? await slot.Cursor!.NextAsync(cancellationToken).ConfigureAwait(false)
            : await slot.Cursor!.PreviousAsync(cancellationToken).ConfigureAwait(false);
        if (slot.Live)
        {
            SiftDown(0);
        }
        else
        {
            PopTop();
        }

        await ResolveAsync(cancellationToken).ConfigureAwait(false);
        return Choose();
    }

    /// <summary>
    /// Steps against the heap's direction: every object is sought again just past the current
    /// entry, the other way. Entries are ordered by key, then by object, so an earlier object's
    /// entries of the current key lie below it and a later one's above it, and the current object
    /// steps from where it is.
    /// </summary>
    private async ValueTask<bool> TurnAsync(CancellationToken cancellationToken)
    {
        FilterLiteral key = Key;
        _pivot = _current;
        _target = key;
        byte[]? sought = _bounded ? Encoded(key) : null;
        if (_direction > 0)
        {
            _beforePivot = SeekMode.AtOrBefore;
            _fromPivot = SeekMode.Before;
            await BeginAsync(-1, Anchor.Target, sought, inclusive: true, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _beforePivot = SeekMode.After;
            _fromPivot = SeekMode.AtOrAfter;
            await BeginAsync(1, Anchor.Target, sought, inclusive: true, cancellationToken).ConfigureAwait(false);
        }

        await ResolveAsync(cancellationToken).ConfigureAwait(false);
        return Choose();
    }

    /// <summary>Positions every object at or after <paramref name="key"/> by <paramref name="op"/>, walking up.</summary>
    private async ValueTask<bool> SeekUpAsync(FilterLiteral key, SeekMode op, CancellationToken cancellationToken)
    {
        _target = key;
        _fromPivot = op;
        _pivot = null;
        await BeginAsync(1, Anchor.Target, _bounded ? Encoded(key) : null, inclusive: true, cancellationToken).ConfigureAwait(false);
        await ResolveAsync(cancellationToken).ConfigureAwait(false);
        return Choose();
    }

    /// <summary>Positions every object at or before <paramref name="key"/> by <paramref name="op"/>, walking down.</summary>
    private async ValueTask<bool> SeekDownAsync(FilterLiteral key, SeekMode op, CancellationToken cancellationToken)
    {
        _target = key;
        _fromPivot = op;
        _pivot = null;
        await BeginAsync(-1, Anchor.Target, _bounded ? Encoded(key) : null, inclusive: op != SeekMode.Before, cancellationToken).ConfigureAwait(false);
        await ResolveAsync(cancellationToken).ConfigureAwait(false);
        return Choose();
    }

    /// <summary>A distinct walk's step down: the previous key's last entry, then that key's first.</summary>
    private async ValueTask<bool> PrevDistinctAsync(CancellationToken cancellationToken) =>
        await PreviousKeyAsync(cancellationToken).ConfigureAwait(false)
        && await FirstOfKeyAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// A distinct walk's landing below a key, moved to that key's first entry: a walk down lands on
    /// a key's last entry, and a distinct entry is the key's first.
    /// </summary>
    private ValueTask<bool> FirstOfKeyAsync(CancellationToken cancellationToken) =>
        SeekUpAsync(Key, SeekMode.AtOrAfter, cancellationToken);

    /// <summary>
    /// Moves every object on the current key past it in the heap's direction: each leaves the heap
    /// before any of them moves, the first one's key standing for the current key until then, and
    /// the others stay where they are.
    /// </summary>
    private async ValueTask<bool> PastKeyAsync(CancellationToken cancellationToken)
    {
        int moved = 0;
        while (_live > 0 && (moved == 0 || CompareKeys(_heap[0], _moved[0]) == 0))
        {
            _moved[moved++] = PopTop();
        }

        for (int i = 0; i < moved; i++)
        {
            Slot slot = _moved[i];
            slot.Live = _direction > 0
                ? await slot.Cursor!.NextKeyAsync(cancellationToken).ConfigureAwait(false)
                : await slot.Cursor!.PreviousKeyAsync(cancellationToken).ConfigureAwait(false);
            if (slot.Live)
            {
                Push(slot);
            }
        }

        await ResolveAsync(cancellationToken).ConfigureAwait(false);
        return Choose();
    }

    /// <summary>The key as the bounds encode it: the tuple's row encoding for a composite key.</summary>
    private byte[] Encoded(FilterLiteral key) => _key.IsComposite ? key.BytesValue.ToArray() : _key.Encode([key]);

    /// <summary>
    /// Starts a walk in <paramref name="direction"/>: every object unpositioned, and in every level
    /// the objects that may hold an entry on the walk's side of <paramref name="sought"/> waiting,
    /// all of them when there is no key to seek.
    /// </summary>
    /// <param name="direction">+1 to walk up, -1 to walk down.</param>
    /// <param name="anchor">Where the objects the walk opens are positioned.</param>
    /// <param name="sought">The encoded key the walk starts from, or null.</param>
    /// <param name="inclusive">Walking down, whether an object whose minimum is the key itself may hold an entry the walk wants.</param>
    /// <param name="cancellationToken">Cancels the reads of the levels' pages.</param>
    private async ValueTask BeginAsync(int direction, Anchor anchor, byte[]? sought, bool inclusive, CancellationToken cancellationToken)
    {
        Restart();
        _direction = direction;
        _anchor = anchor;
        _walks.Clear();
        _walksMoved++;

        // Under a partition the tree's keys lead with it, which a key's encoding seeks none of: a bounded walk walks each
        // partition of each level, and another opens every object.
        if (_partitioned && !_bounded)
        {
            sought = null;
        }
        else if (direction < 0 && inclusive && _truncated && sought is not null)
        {
            // A key's encoding is a prefix of the tree keys that hold it, which compare above it: past them all.
            sought = Successor(sought);
        }

        _sought = sought;
        foreach (LevelWalk level in _levels)
        {
            if (await level.RootAsync(cancellationToken).ConfigureAwait(false) is not { } root)
            {
                continue;
            }

            if (_partitioned && _bounded)
            {
                await PartitionsAsync(level, root, direction, sought, inclusive, cancellationToken).ConfigureAwait(false);
                continue;
            }

            _walks.Add(level);
            _walksMoved++;
            if (direction > 0 && sought is not null && level.Disjoint)
            {
                // In a key-disjoint level, everything before the last object whose minimum is at or
                // below the sought key holds only smaller keys.
                await level.SeekAsync(root, sought, inclusive: true, before: true, cancellationToken).ConfigureAwait(false);
            }
            else if (direction > 0)
            {
                level.Start(root);
            }
            else if (sought is not null)
            {
                // An object whose minimum lies past the sought key holds nothing at or before it,
                // whatever its level.
                await level.SeekAsync(root, sought, inclusive, before: false, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                level.End(root);
            }
        }
    }

    /// <summary>
    /// Walks of each partition of <paramref name="level"/>, added to the walk's: within a partition the level's objects come
    /// in the order of the key. Walking up, each is placed where the objects of its partition that may hold an entry at or
    /// past <paramref name="sought"/> start; walking down, past those whose bound lies at or below it, or below it unless
    /// <paramref name="inclusive"/>; at its partition's first or past its last when there is none. The partitions are
    /// found one after the other, each by a seek past the one before, and each walk knows its partition's first object,
    /// which ends a walk down.
    /// </summary>
    private async ValueTask PartitionsAsync(
        LevelWalk level, ParsedPage root, int direction, byte[]? sought, bool inclusive, CancellationToken cancellationToken)
    {
        SortKey tree = _version.Schema.Tree!;
        DatasetTree levelTree = _version.Levels[level.Number];
        LevelWalk probe = new LevelWalk(this, level.Number, levelTree);
        probe.Start(root);
        while (probe.HasNext)
        {
            ReadOnlySpan<byte> first = probe.NextKey;
            int length = tree.PrefixLength(first, 1);
            if (length <= 0)
            {
                throw new VortexFormatException($"Level {level.Number} holds an object whose tree key leads with no partition.");
            }

            byte[] partition = first[..length].ToArray();
            byte[]? past = Successor(partition);
            LevelWalk walk = new LevelWalk(this, level.Number, levelTree, partition, first.ToArray());
            if (direction < 0)
            {
                if (sought is not null)
                {
                    await walk.SeekAsync(root, [.. partition, .. sought], inclusive, before: false, cancellationToken).ConfigureAwait(false);
                }
                else if (past is not null)
                {
                    await walk.SeekAsync(root, past, inclusive: false, before: false, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    walk.End(root);
                }
            }
            else if (sought is not null && walk.Disjoint)
            {
                // Before the last object of the partition whose bound is at or below the key, or at the partition's first.
                await walk.SeekAsync(root, [.. partition, .. sought], inclusive: true, before: true, cancellationToken).ConfigureAwait(false);
                if (walk.BeforePartition)
                {
                    await walk.SeekAsync(root, partition, inclusive: true, before: false, cancellationToken).ConfigureAwait(false);
                }
            }
            else
            {
                await walk.SeekAsync(root, partition, inclusive: true, before: false, cancellationToken).ConfigureAwait(false);
            }

            _walks.Add(walk);
            _walksMoved++;
            if (past is null)
            {
                break;
            }

            await probe.SeekAsync(root, past, inclusive: false, before: false, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The least byte string past every one <paramref name="prefix"/> leads: its last byte below 0xFF raised by one, what
    /// follows it dropped; null when every byte is 0xFF, which nothing passes.
    /// </summary>
    private static byte[]? Successor(ReadOnlySpan<byte> prefix)
    {
        for (int at = prefix.Length - 1; at >= 0; at--)
        {
            if (prefix[at] != 0xFF)
            {
                byte[] past = prefix[..(at + 1)].ToArray();
                past[at]++;
                return past;
            }
        }

        return null;
    }

    /// <summary>
    /// Opens and positions every waiting object that may hold the walk's next key: walking up, one
    /// whose minimum is at or below the smallest key an open cursor holds; walking down, one whose
    /// limit lies above the largest. None that could hold the next key stays closed. The object of
    /// the entry the walk takes next has its first row counted, the first time it is the one.
    /// </summary>
    private async ValueTask ResolveAsync(CancellationToken cancellationToken)
    {
        if (!_bounded)
        {
            await TakeAllAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (_direction > 0)
        {
            while (Waiting() is { } level && (_live == 0 || MayHoldNext(level)))
            {
                await TakeUpAsync(level, cancellationToken).ConfigureAwait(false);
                await OpenTogetherAsync(0, cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            while (true)
            {
                while (Waiting() is { } level && MayComeNext(level))
                {
                    AddByLast(await level.TakePreviousAsync(cancellationToken).ConfigureAwait(false));
                }

                int first = FirstToOpen();
                if (first == _taken.Count)
                {
                    break;
                }

                await OpenTogetherAsync(first, cancellationToken).ConfigureAwait(false);
            }
        }

        if (_live > 0 && _heap[0].FirstRow < 0)
        {
            _heap[0].FirstRow = await FirstRowAsync(_heap[0], cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Takes the next object of <paramref name="level"/>, which the walk up opens, and with it those it is sure to open after,
    /// whatever the keys they hold: every one whose bound is at or below the key sought, which the walk's next key is at or
    /// past, or at the first one's own bound. One whose last key is below the key sought holds nothing the walk wants, and is
    /// passed over.
    /// </summary>
    private async ValueTask TakeUpAsync(LevelWalk level, CancellationToken cancellationToken)
    {
        Reach(_anchor == Anchor.Target && _sought is { } sought && Bound(level).SequenceCompareTo(sought) <= 0 ? sought : Bound(level));
        for (LevelWalk? next = level; next is not null && Bound(next).SequenceCompareTo(Reached) <= 0; next = Waiting())
        {
            Slot slot = await next.TakeNextAsync(cancellationToken).ConfigureAwait(false);
            if (_anchor != Anchor.Target || slot == _pivot || _sought is not { } key || LastOf(slot) is not { IsEmpty: false } last
                || last.Span.SequenceCompareTo(key) >= 0)
            {
                _taken.Add(slot);
            }
        }
    }

    /// <summary>The bound <see cref="Reach"/> kept.</summary>
    private ReadOnlySpan<byte> Reached => _reach.AsSpan(0, _reachLength);

    /// <summary>Keeps <paramref name="bound"/>, which its level's walk overwrites as it moves on.</summary>
    private void Reach(ReadOnlySpan<byte> bound)
    {
        if (_reach.Length < bound.Length)
        {
            _reach = new byte[bound.Length];
        }

        bound.CopyTo(_reach);
        _reachLength = bound.Length;
    }

    /// <summary>
    /// Walking down, whether the next object of <paramref name="level"/> may hold a greater key than those opened or taken so
    /// far: nothing bounds it but its own entry, or its limit lies above the greatest last key among those taken and the
    /// largest open key.
    /// </summary>
    private bool MayComeNext(LevelWalk level) =>
        !HasLimit(level)
        || ((_taken.Count == 0 || (LastOf(_taken[^1]) is { IsEmpty: false } last && Bound(level).SequenceCompareTo(last.Span) > 0))
            && (_live == 0 || MayHoldNext(level)));

    /// <summary>Puts an object among those taken walking down, by its last key, the greatest last; one that says none past them all.</summary>
    private void AddByLast(Slot slot)
    {
        ReadOnlyMemory<byte> last = LastOf(slot);
        int low = 0;
        int high = _taken.Count;
        while (low < high)
        {
            int middle = (int)((uint)(low + high) >> 1);
            ReadOnlyMemory<byte> other = LastOf(_taken[middle]);
            if (other.IsEmpty || (!last.IsEmpty && other.Span.SequenceCompareTo(last.Span) > 0))
            {
                high = middle;
            }
            else
            {
                low = middle + 1;
            }
        }

        _taken.Insert(low, slot);
    }

    /// <summary>
    /// The first of the objects taken walking down that the walk opens now, those after it with it; their count for none. The
    /// greatest last key opens once it is at or above the walk's largest key, and with it those the walk is sure to open after:
    /// those that say no last key, at or above the key sought, which the walk's next key is at or below, or at the same one.
    /// </summary>
    private int FirstToOpen()
    {
        int first = _taken.Count;
        if (first == 0)
        {
            return first;
        }

        ReadOnlyMemory<byte> greatest = LastOf(_taken[^1]);
        if (!greatest.IsEmpty && _live > 0 && greatest.Span.SequenceCompareTo(TopKey()) < 0)
        {
            return first;
        }

        ReadOnlySpan<byte> reach = _anchor == Anchor.Target && _sought is { } sought && (greatest.IsEmpty || greatest.Span.SequenceCompareTo(sought) > 0)
            ? sought
            : greatest.Span;
        while (first > 0 && LastOf(_taken[first - 1]) is var last && (last.IsEmpty || (!reach.IsEmpty && last.Span.SequenceCompareTo(reach) >= 0)))
        {
            first--;
        }

        return first;
    }

    /// <summary>
    /// A walk the tree's key does not bound opens every waiting object before its first key, whichever order it opens them in:
    /// they are taken from the levels in turn, then opened together.
    /// </summary>
    private async ValueTask TakeAllAsync(CancellationToken cancellationToken)
    {
        while (Waiting() is { } level)
        {
            _taken.Add(_direction > 0
                ? await level.TakeNextAsync(cancellationToken).ConfigureAwait(false)
                : await level.TakePreviousAsync(cancellationToken).ConfigureAwait(false));
        }

        await OpenTogetherAsync(0, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens and positions the objects taken from <paramref name="first"/> on, side by side, where one after another each
    /// waited its lease, its open and its seek in turn; pushed in the order they were taken, those that hold an entry there.
    /// </summary>
    private async ValueTask OpenTogetherAsync(int first, CancellationToken cancellationToken)
    {
        if (first == _taken.Count)
        {
            return;
        }

        List<Slot> opening = first == 0 ? _taken : _taken.GetRange(first, _taken.Count - first);
        await OpenAsync(opening, Then.Position, default, cancellationToken).ConfigureAwait(false);
        foreach (Slot slot in opening)
        {
            slot.Walked = true;
            if (slot.Live)
            {
                Push(slot);
            }
        }

        _taken.RemoveRange(first, _taken.Count - first);
    }

    /// <summary>
    /// The cursor of each of <paramref name="slots"/> opened, and <paramref name="then"/> done with it: one after another while
    /// what they need is in hand, which takes no task, and side by side from the first that waits.
    /// </summary>
    private async ValueTask OpenAsync(List<Slot> slots, Then then, FilterLiteral key, CancellationToken cancellationToken)
    {
        for (int i = 0; i < slots.Count; i++)
        {
            ValueTask one = OpenAsync(slots[i], then, key, cancellationToken);
            if (!one.IsCompleted)
            {
                await OpenRestAsync(slots, i, one.AsTask(), then, key, cancellationToken).ConfigureAwait(false);
                return;
            }

            await one.ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The slots from <paramref name="first"/> on, whose own open is <paramref name="begun"/>, as many at once as the session
    /// reads at once: the opens wait on the store, on no lane.
    /// </summary>
    private ValueTask OpenRestAsync(List<Slot> slots, int first, Task begun, Then then, FilterLiteral key, CancellationToken cancellationToken) =>
        Execution.Waits.ForAsync(
            slots.Count - first,
            _version.ReadsAtOnce,
            (i, token) => i == 0 ? new ValueTask(begun) : OpenAsync(slots[first + i], then, key, token),
            cancellationToken);

    /// <summary>An object's cursor opened, and <paramref name="then"/> done with it: its slot live when it is positioned on an entry.</summary>
    private async ValueTask OpenAsync(Slot slot, Then then, FilterLiteral key, CancellationToken cancellationToken)
    {
        if (then >= Then.ToLow)
        {
            await SelectAsync(slot, then, cancellationToken).ConfigureAwait(false);
            return;
        }

        KeyCursor? cursor = await CursorOfAsync(slot, cancellationToken).ConfigureAwait(false);
        if (then == Then.Position)
        {
            slot.Live = cursor is not null && await PositionAsync(slot, cursor, cancellationToken).ConfigureAwait(false);
        }
        else if (then == Then.Rank)
        {
            slot.Cut = cursor is null ? 0 : await cursor.RankAsync(key, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>What a selection does with an object taking part, its cursor open: one with no candidate, or none at its bound, reads nothing.</summary>
    private async ValueTask SelectAsync(Slot slot, Then then, CancellationToken cancellationToken)
    {
        if (then == Then.Place ? !slot.Walked || slot.Cut >= slot.Count : slot.Width == 0)
        {
            slot.Live = false;
            slot.Cut = then == Then.Bound ? slot.Low : slot.Cut;
            return;
        }

        KeyCursor cursor = slot.Cursor!;
        if (then != Then.Bound)
        {
            slot.Live = await cursor.SeekRankAsync(then == Then.ToLow ? slot.Low : slot.Cut, cancellationToken).ConfigureAwait(false);
        }
        else if (_pivot is { } pivot && slot != pivot)
        {
            long ranked = await cursor.RankOfAsync(pivot.Cursor!, upper: Order(slot, pivot) < 0, cancellationToken).ConfigureAwait(false);
            slot.Cut = Math.Clamp(ranked, slot.Low, slot.High);
        }
    }

    /// <summary>Positions an object's cursor as the walk's anchor says.</summary>
    private ValueTask<bool> PositionAsync(Slot slot, KeyCursor cursor, CancellationToken cancellationToken) => _anchor switch
    {
        Anchor.First => cursor.SeekFirstAsync(cancellationToken),
        Anchor.Last => cursor.SeekLastAsync(cancellationToken),
        _ when slot == _pivot => _direction > 0 ? cursor.NextAsync(cancellationToken) : cursor.PreviousAsync(cancellationToken),
        _ => cursor.SeekAsync(_target, _pivot is not null && Order(slot, _pivot) < 0 ? _beforePivot : _fromPivot, cancellationToken),
    };

    /// <summary>
    /// The level whose object the walk would open next; null when none waits. A level's objects wait
    /// in the order of their bounds, so walking up the next is the first waiting one of some level,
    /// by bound then by the version's order; walking down, the last waiting one of the level whose
    /// limit is the highest, level 0's, which nothing bounds, first.
    /// </summary>
    private LevelWalk? Waiting()
    {
        // The walks have not moved since the last answer, nor the direction turned: the same walk waits. Each key a walk over
        // 256 partitions gave looked every walk over again, 88 % of the walk's time.
        if (_waitingAt == _walksMoved && _waitingDirection == _direction)
        {
            return _waiting;
        }

        LevelWalk? next = Look();
        _waiting = next;
        _waitingAt = _walksMoved;
        _waitingDirection = _direction;
        return next;
    }

    /// <summary>The walk whose next object comes first in the walk's direction, every walk looked at.</summary>
    private LevelWalk? Look()
    {
        LevelWalk? next = null;
        foreach (LevelWalk level in _walks)
        {
            if (_direction > 0)
            {
                // A tree key is the bound, then a uid: their order is that of the bounds, then the version's own. Under a
                // partition, which leads the tree keys, the bounds past it come first.
                if (level.HasNext && (next is null || Before(level, next)))
                {
                    next = level;
                }
            }
            else if (level.HasPrevious && (next is null || Higher(level, next)))
            {
                next = level;
            }
        }

        return next;
    }

    /// <summary>Whether the next object of <paramref name="left"/> comes before that of <paramref name="right"/> walking up.</summary>
    private bool Before(LevelWalk left, LevelWalk right)
    {
        if (_partitioned && _bounded)
        {
            int order = left.NextBound.SequenceCompareTo(right.NextBound);
            if (order != 0)
            {
                return order < 0;
            }
        }

        return TreePage.Compare(left.NextKey, right.NextKey) < 0;
    }

    /// <summary>
    /// Whether the next object of <paramref name="level"/> may hold the walk's next key, against the
    /// key the heap's top holds, encoded as the bounds are into a buffer the walk keeps. Walking up,
    /// its bound must be at or below that key; walking down, its limit must be above it.
    /// </summary>
    private bool MayHoldNext(LevelWalk level)
    {
        if (_direction < 0 && !HasLimit(level))
        {
            return true;
        }

        ReadOnlySpan<byte> key = TopKey();
        return _direction > 0
            ? Bound(level).SequenceCompareTo(key) <= 0
            : key.SequenceCompareTo(Bound(level)) is var order && (order < 0 || (order == 0 && _truncated));
    }

    /// <summary>The key the heap's top holds, encoded as the bounds are, a single column's into a buffer the walk keeps.</summary>
    private ReadOnlySpan<byte> TopKey()
    {
        KeyCursor top = _heap[0].Cursor!;
        if (_key.IsComposite)
        {
            return top.KeyBytes;
        }

        // The length first: the encoding may replace the buffer with a larger one.
        int length = _key.EncodeCurrent(top, ref _topKey);
        return _topKey.AsSpan(0, length);
    }

    /// <summary>
    /// Walking down, whether the object past the place of <paramref name="level"/> bounds the keys
    /// of the next one to open, strictly from above: the levels above 0 are key-disjoint. Nothing
    /// bounds them in level 0 or a late level, past a level's last object, and off the sort key.
    /// </summary>
    private bool HasLimit(LevelWalk level) => _bounded && level.Disjoint && level.HasNext;

    /// <summary>Whether level <paramref name="left"/>'s next object has a higher limit than level <paramref name="right"/>'s.</summary>
    private bool Higher(LevelWalk left, LevelWalk right) =>
        HasLimit(right) && (!HasLimit(left) || Bound(left).SequenceCompareTo(Bound(right)) > 0);

    /// <summary>Unpositions every object the walk reached for a new walk; the others it never positioned.</summary>
    private void Restart()
    {
        foreach (Slot slot in _reached)
        {
            slot.Live = false;
            slot.Walked = false;
        }

        _live = 0;
        _current = null;
        _taken.Clear();
    }

    /// <summary>
    /// The order of two open cursors' keys: a byte key compared where the cursors lend it, rather
    /// than copied into a literal on every comparison.
    /// </summary>
    private static int CompareKeys(Slot left, Slot right)
    {
        KeyCursor a = left.Cursor!;
        KeyCursor b = right.Cursor!;
        return a.KeyKind == FilterLiteralKind.Bytes
            ? a.KeyBytes.SequenceCompareTo(b.KeyBytes)
            : KeyCursor.Compare(a.Key, b.Key);
    }

    /// <summary>
    /// The order of two objects among the version's, which is the order of their rows: that of their
    /// tree keys, which no two objects share.
    /// </summary>
    private static int Order(Slot left, Slot right) => TreePage.Compare(left.TreeKey.Span, right.TreeKey.Span);

    /// <summary>Whether an open cursor comes before another in the walk's direction: by key, then by object.</summary>
    private bool Less(Slot left, Slot right)
    {
        int order = CompareKeys(left, right);
        if (order == 0)
        {
            order = Order(left, right);
        }

        return _direction > 0 ? order < 0 : order > 0;
    }

    private void Push(Slot slot)
    {
        if (_live == _heap.Length)
        {
            Array.Resize(ref _heap, Math.Max(8, _heap.Length * 2));
            Array.Resize(ref _moved, _heap.Length);
        }

        int at = _live++;
        while (at > 0)
        {
            int parent = (at - 1) >> 1;
            if (!Less(slot, _heap[parent]))
            {
                break;
            }

            _heap[at] = _heap[parent];
            at = parent;
        }

        _heap[at] = slot;
    }

    private Slot PopTop()
    {
        Slot top = _heap[0];
        _heap[0] = _heap[--_live];
        if (_live > 0)
        {
            SiftDown(0);
        }

        return top;
    }

    private void SiftDown(int at)
    {
        Slot slot = _heap[at];
        while (true)
        {
            int child = (2 * at) + 1;
            if (child >= _live)
            {
                break;
            }

            if (child + 1 < _live && Less(_heap[child + 1], _heap[child]))
            {
                child++;
            }

            if (!Less(_heap[child], slot))
            {
                break;
            }

            _heap[at] = _heap[child];
            at = child;
        }

        _heap[at] = slot;
    }

    /// <summary>
    /// The object's cursor, opened on first use and kept for the life of the walk; null for an object
    /// of an earlier schema that lacks the column, whose rows are all null there and so no entries.
    /// An object with no key source is refused rather than skipped, since skipping it would
    /// silently leave its rows out of the walk.
    /// </summary>
    private async ValueTask<KeyCursor?> CursorOfAsync(Slot slot, CancellationToken cancellationToken)
    {
        if (slot.Cursor is { } open)
        {
            return open;
        }

        if (slot.Empty)
        {
            return null;
        }

        slot.Lease = await _version.RentAsync(slot.Entry, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<string> paths = _key.Paths;
        if (_version.Schema.ColumnsOf(slot.Lease.File.DType, slot.Entry.Key) is { } columns)
        {
            if (columns.SourcePaths(paths) is not { } named)
            {
                slot.Empty = true;
                await slot.Lease.DisposeAsync().ConfigureAwait(false);
                slot.Lease = null;
                return null;
            }

            paths = named;
        }

        // On a tuple of the columns the rows run in, a seek bisects the object's granules by its sparse index rather than by
        // their rows: read through its open for the walk of the object, and given back with its cursor.
        Indexes.GranuleKeys? index = _key.InRowOrder && _key.IsComposite && !slot.Lease.IsCopy && slot.Entry.Contents is { KeyIndex: not null } contents
            ? await VortexDataset.KeyIndexThroughAsync(slot.Lease.File, slot.Entry, contents, cancellationToken).ConfigureAwait(false)
            : null;

        // Every object is written in the layout key's order with null keys last, an append's as a merge's, so on that
        // key an entry's rank is its row and a deleted row's rank needs no read.
        try
        {
            slot.Cursor = await _key.TryOpenAsync(
                    slot.Lease.File, paths, _indexes, slot.Entry.Deletions, ranksAreRows: _bounded || _key.InRowOrder, cancellationToken, index)
                .ConfigureAwait(false)
                ?? throw new VortexUnsupportedException(
                    slot.Entry.Key,
                    ComponentKind.Index,
                    $"The object has no source of keys on '{string.Join(", ", _key.Paths)}': no run its policy asked for, and the " +
                    "column is not one its rows are sorted by, so a key-ordered walk would leave its rows out. Index it.");
            index = null;
        }
        finally
        {
            index?.Dispose();
        }

        Interlocked.Increment(ref _cursors);
        return slot.Cursor;
    }

    /// <summary>
    /// Takes the live cursor whose key comes first in the walk's direction, the heap's top, as the
    /// walk's entry, its object's first row counted when the walk resolved; ties go by object, so
    /// that a walk is a function of the version and not of a race.
    /// </summary>
    private bool Choose()
    {
        _current = _live > 0 ? _heap[0] : null;
        return _current is not null;
    }

    /// <summary>
    /// Where an object's rows start among the dataset's: past the rows of every object of every level
    /// whose tree key is below its own, which is the order a scan of the version reads them in.
    /// </summary>
    private async ValueTask<long> FirstRowAsync(Slot slot, CancellationToken cancellationToken)
    {
        long rows = 0;
        foreach (LevelWalk level in _levels)
        {
            rows += await level.RowsBeforeAsync(slot.TreeKey, cancellationToken).ConfigureAwait(false);
        }

        return rows;
    }

    private Slot Positioned()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _current ?? throw new InvalidOperationException("The cursor is not positioned on an entry.");
    }

    /// <summary>The walk's state of one object of the version, made once the walk reaches it.</summary>
    private sealed class Slot(ObjectEntry entry, ReadOnlyMemory<byte> treeKey)
    {
        internal ObjectEntry Entry { get; } = entry;

        /// <summary>The key its level's tree orders it by: its bound, then its uid.</summary>
        internal ReadOnlyMemory<byte> TreeKey { get; } = treeKey;

        /// <summary>Where the object's rows start among the dataset's; negative until the walk first takes one of its entries.</summary>
        internal long FirstRow { get; set; } = -1;

        internal ObjectLease? Lease { get; set; }

        internal KeyCursor? Cursor { get; set; }

        /// <summary>The bound at or above its entries, empty when its entry says none; null before the walk asks.</summary>
        internal ReadOnlyMemory<byte>? Last { get; set; }

        /// <summary>Whether rows of it may hold a null key, which are no entries: known with <see cref="Last"/>.</summary>
        internal bool HoldsNull { get; set; }

        /// <summary>Its cursor is on an entry of the current walk, and in the heap.</summary>
        internal bool Live { get; set; }

        /// <summary>It was positioned by the current walk, rather than only opened to rank a key.</summary>
        internal bool Walked { get; set; }

        /// <summary>The object lacks the column, having been written under an earlier schema: it holds no entry.</summary>
        internal bool Empty { get; set; }

        /// <summary>Its entries, once it takes part in a selection.</summary>
        internal long Count { get; set; }

        /// <summary>Its first rank still a candidate in a selection.</summary>
        internal long Low { get; set; }

        /// <summary>One past its last rank still a candidate.</summary>
        internal long High { get; set; }

        /// <summary>Its bound for the round's pivot: its entries before it.</summary>
        internal long Cut { get; set; }

        /// <summary>Its candidates.</summary>
        internal long Width => High - Low;
    }
}
