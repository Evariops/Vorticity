using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Vorticity.Aggregating;
using Vorticity.Scanning;
using Vorticity.Types;
using Vorticity.Types.Variants;

namespace Vorticity.Dataset;

internal sealed partial class DatasetScanBuilder
{
    /// <summary>
    /// Tallies the paths of <paramref name="question"/>'s variant columns among the rows the scan keeps, object by object as a
    /// count walks them, so that the objects and granules read are a count's. An object whose entry settles the count
    /// answers from its path directories, read without opening it, every group of its rows kept; any other is opened, and
    /// answers as its own file does: from its directories for the groups of rows its count's plan keeps, its deleted rows
    /// left out, or from a census of the rows it keeps where no directory answers. An object of an earlier schema has its
    /// kept rows counted as the version reads them. Under a degree of parallelism above one, as many objects as the degree
    /// are answered at once, each into tallies of its own added to the question's in the order of the walk, so that the
    /// answer is the one a walk object by object gives.
    /// </summary>
    /// <remarks>
    /// The work of an object is its count's plan, a count of the groups its window cuts and a read of the few of them its
    /// edges are, each a lane's work or less: the five objects of a source's hour of logs, one after the other, left 32
    /// lanes as long as one. What it waits for is asked ahead of its turn, at every degree, holding no lane: the directories
    /// of an object the count settles (<see cref="DirectoriesAheadAsync"/>), and the open of any other, as a count's
    /// (<see cref="FanOutAsync"/>).
    /// </remarks>
    internal async ValueTask TallyPathsAsync(PathsQuestion question, CancellationToken cancellationToken)
    {
        KeyRange? range = CountRange();

        // Given back once the walk and every lane have ended: a lane takes its object's when it starts.
        using DirectoriesRead read = new DirectoriesRead();
        if (ScanDegree <= 1)
        {
            await foreach (PositionedObject held in OpenedAheadAsync(
                DirectoriesAheadAsync(WalkAsync(cancellationToken, granules: true), question, range, read, cancellationToken),
                counts: true, range, cancellationToken, whole: true, Opens).ConfigureAwait(false))
            {
                if (Covered(held) > 0)
                {
                    await ObjectPathsAsync(held, null, range, read, question, cancellationToken).ConfigureAwait(false);
                }
            }

            return;
        }

        InOrder answered = new InOrder(question);
        await FanOutAsync(
            held =>
            {
                if (Covered(held) == 0)
                {
                    return Visit.Pass;
                }

                answered.Placed(held);
                return Visit.Open;
            },
            async (held, opened, stop) =>
            {
                PathsQuestion own = question.Alone();
                await ObjectPathsAsync(held, opened, range, read, own, stop).ConfigureAwait(false);
                answered.Answer(held, own);
                return false;
            },
            null,
            range,
            cancellationToken,
            whole: true,
            through: (walk, stop) => DirectoriesAheadAsync(walk, question, range, read, stop),
            opens: Opens).ConfigureAwait(false);

        // An object whose directories its entry does not all name is opened, whether or not the count settles it.
        bool Opens(PositionedObject held) => !Settled(held, range) || !NamesDirectories(held.Entry, question.Columns);
    }

    /// <summary>
    /// The objects of <paramref name="walk"/>, in its order, the path directories of those the count settles over
    /// <paramref name="range"/> read ahead of their turn into <paramref name="read"/>, side by side, as the small reads of a
    /// walk are: an object each, and a round trip each, they were read one after another, or as many at once as the lanes.
    /// </summary>
    private async IAsyncEnumerable<PositionedObject> DirectoriesAheadAsync(
        IAsyncEnumerable<PositionedObject> walk, PathsQuestion question, KeyRange? range, DirectoriesRead read,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Ahead<PositionedObject, bool> ahead = new Ahead<PositionedObject, bool>(SmallReads.First, SmallReads.Of(_dataset), "dataset.read_ahead", cancellationToken);
        await using (ahead.ConfigureAwait(false))
        {
            await foreach (PositionedObject held in walk.ConfigureAwait(false))
            {
                PositionedObject? oldest = ahead.HasRoom ? null : (await ahead.NextAsync().ConfigureAwait(false)).Turn;
                ahead.Begin(held, Covered(held) > 0 && Settled(held, range) && NamesDirectories(held.Entry, question.Columns) ? AskAsync(held, ahead.Token) : default);
                if (oldest is { } ready)
                {
                    yield return ready;
                }
            }

            while (ahead.Count > 0)
            {
                yield return (await ahead.NextAsync().ConfigureAwait(false)).Turn;
            }
        }

        async ValueTask<bool> AskAsync(PositionedObject held, CancellationToken token)
        {
            Indexes.VariantDirectory.DirectoryBody?[] bodies = new Indexes.VariantDirectory.DirectoryBody?[question.Columns.Length];
            read.Keep(held, bodies);
            for (int c = 0; c < bodies.Length; c++)
            {
                bodies[c] = VariantField(question.Columns[c]) is >= 0 and int field
                    ? await _dataset.OpenPathDirectoryAsync(held.Entry, field, token).ConfigureAwait(false)
                    : null;
            }

            return true;
        }
    }

    /// <summary>The path directories read ahead of the objects they are of, a body a column of the question, until each object takes its own.</summary>
    private sealed class DirectoriesRead : IDisposable
    {
        private readonly Dictionary<(long FirstRow, long From), Indexes.VariantDirectory.DirectoryBody?[]> _read = [];

        internal void Keep(in PositionedObject held, Indexes.VariantDirectory.DirectoryBody?[] bodies)
        {
            lock (_read)
            {
                _read[KeyOf(held)] = bodies;
            }
        }

        /// <summary>Those of <paramref name="held"/>, the caller's to dispose; null when they were not read ahead.</summary>
        internal Indexes.VariantDirectory.DirectoryBody?[]? Take(in PositionedObject held)
        {
            lock (_read)
            {
                return _read.Remove(KeyOf(held), out Indexes.VariantDirectory.DirectoryBody?[]? bodies) ? bodies : null;
            }
        }

        public void Dispose()
        {
            lock (_read)
            {
                foreach (Indexes.VariantDirectory.DirectoryBody?[] bodies in _read.Values)
                {
                    GiveBack(bodies);
                }

                _read.Clear();
            }
        }

        internal static void GiveBack(Indexes.VariantDirectory.DirectoryBody?[]? bodies)
        {
            foreach (Indexes.VariantDirectory.DirectoryBody? body in bodies ?? [])
            {
                body?.Dispose();
            }
        }

    }

    /// <summary>What tells an object of the walk from the others, and a part of one the key's pruning kept in several from its other parts.</summary>
    private static (long FirstRow, long From) KeyOf(in PositionedObject held) => (held.FirstRow, held.Granules?.Start ?? -1);

    /// <summary>The objects' own questions added to the question in the order of the walk, each as soon as those before it are.</summary>
    private sealed class InOrder(PathsQuestion question)
    {
        private readonly List<PathsQuestion?> _answers = [];
        private readonly Dictionary<(long FirstRow, long From), int> _places = [];
        private readonly Lock _gate = new Lock();
        private int _next;

        /// <summary>Gives <paramref name="held"/> the next place of the walk.</summary>
        internal void Placed(in PositionedObject held)
        {
            lock (_gate)
            {
                _places[KeyOf(held)] = _answers.Count;
                _answers.Add(null);
            }
        }

        /// <summary>Adds <paramref name="own"/>, the answer of <paramref name="held"/>, once every object before it is added.</summary>
        internal void Answer(in PositionedObject held, PathsQuestion own)
        {
            lock (_gate)
            {
                _places.Remove(KeyOf(held), out int place);
                _answers[place] = own;
                while (_next < _answers.Count && _answers[_next] is { } ready)
                {
                    question.Take(ready);
                    _answers[_next++] = null;
                }
            }
        }
    }

    /// <summary>The paths of <paramref name="question"/>'s variant columns among the rows the scan keeps of the object <paramref name="held"/>.</summary>
    private async ValueTask ObjectPathsAsync(
        PositionedObject held, Task<ObjectLease>? opened, KeyRange? range, DirectoriesRead read, PathsQuestion question, CancellationToken cancellationToken)
    {
        List<PathColumn> left = [.. question.Columns];
        if (Settled(held, range))
        {
            Indexes.VariantDirectory.DirectoryBody?[]? directories = read.Take(held);
            try
            {
                if (await SettledAsync(held, directories, question, left, cancellationToken).ConfigureAwait(false))
                {
                    RecordCounted();
                    return;
                }
            }
            finally
            {
                DirectoriesRead.GiveBack(directories);
            }
        }

        ObjectLease lease = await RentAsync(held, cancellationToken, opened: opened).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            RecordOpen(lease);
            PathsQuestion rest = question with { Columns = [.. left] };
            ObjectPart part = PartOf(ColumnsOf(lease, held.Entry), _mask);
            if (part.Fate == FilterFate.None)
            {
                return;
            }

            // The version's own columns: the object's directories answer, its deleted rows left out, a take naming live rows
            // alone; the columns they leave, and every column of an earlier schema, counted from the rows it keeps.
            IReadOnlyList<PathColumn>? counted = rest.Columns;
            if (part.Mapped is null)
            {
                IRowExclusion? deleted = _take is null && held.Entry.HasDeletions ? held.Entry.Deletions : null;
                counted = await Of(lease.File, held, part.Pushed, part.Source, canonical: false)
                    .TallyDirectoriesAsync(rest, deleted, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (counted is not null)
            {
                using QueryMemory.Reservation ahead = CensusOf(lease.File, held, part, question.Memory, out ScanBuilder? census);
                await PathQuestions.CountAsync(
                    census is not null ? CensusRowsAsync(census, held, cancellationToken) : BatchesOfAsync(lease.File, held, part, 0, compact: true, cancellationToken)!,
                    rest, counted, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// The scan a census reads of an object of the version's own columns, null for one of an earlier schema: its shredded
    /// variants as their shredding holds them (<see cref="ScanBuilder.ForCensus"/>). Over a store whose read is a round trip
    /// it reads ahead, reserved under <paramref name="memory"/>: the reservation, held while the census counts. The rows of
    /// fourteen chunks were fourteen round trips one after the other.
    /// </summary>
    private QueryMemory.Reservation CensusOf(VortexFile file, PositionedObject held, in ObjectPart part, QueryMemory? memory, out ScanBuilder? census)
    {
        census = part.Mapped is null ? Of(file, held, part.Pushed, part.Source, canonical: false).ForCensus() : null;
        return census is null || _take is not null || _options.Prefetch != 1 ? default : census.ReserveReadsAhead(memory);
    }

    /// <summary>The rows <paramref name="census"/> keeps of <paramref name="held"/>, its deleted rows deselected.</summary>
    private IAsyncEnumerable<RecordBatch> CensusRowsAsync(ScanBuilder census, PositionedObject held, CancellationToken cancellationToken) =>
        held.Entry.HasDeletions && _take is null
            ? LiveRows.DeselectedAsync(census.WithCompaction(false).ExecuteAsync(), held.Entry.Deletions, 0, cancellationToken)
            : census.ExecuteAsync();

    /// <summary>
    /// Tallies from their path directories, read without opening the object, the columns of <paramref name="left"/> an object
    /// the count settles answers for: every row of its part kept, its deleted rows aside. A directory whose groups the part
    /// cuts, or holds deleted rows of, few enough to read again (<see cref="Types.Variants.GroupVerdicts.EdgesWorthCounting"/>),
    /// answers when the object is opened, its rows there counted, so that it lists no path no kept row holds. Those it answers
    /// for leave <paramref name="left"/>; whether none is left. <paramref name="directories"/> are those of the question's
    /// columns when they were read ahead.
    /// </summary>
    private async ValueTask<bool> SettledAsync(
        PositionedObject held, Indexes.VariantDirectory.DirectoryBody?[]? directories, PathsQuestion question, List<PathColumn> left, CancellationToken cancellationToken)
    {
        ObjectEntry entry = held.Entry;
        if (!MayAnswerUnopened(entry))
        {
            return false;
        }

        (long lower, long upper) = PhysicalRange(held);
        if (held.Granules is { } granules)
        {
            lower = System.Math.Max(lower, granules.Start);
            upper = System.Math.Min(upper, granules.End);
        }

        KeptRows judge = new KeptRows(new RowRange(lower, System.Math.Max(lower, upper)), null, null, entry.HasDeletions ? entry.Deletions : null, filtered: false);
        for (int c = left.Count - 1; c >= 0; c--)
        {
            if (VariantField(left[c]) is not (>= 0 and int field))
            {
                continue;
            }

            // From the last column down: those answered leave from behind the ones still asked, which keep their places.
            using Indexes.VariantDirectory.DirectoryBody? body = directories is not null
                ? directories[c]
                : await _dataset.OpenPathDirectoryAsync(entry, field, cancellationToken).ConfigureAwait(false);
            if (body is null)
            {
                continue;
            }

            PathTally tally = left[c].Tally;
            tally.Verdicts.Judge(body, judge);
            if (tally.Verdicts.PartGroups > 0 && tally.Verdicts.Grouped && tally.Verdicts.EdgesWorthCounting)
            {
                continue;
            }

            tally.Verdicts.Share = judge.Share(tally.Verdicts.WholeRows, tally.Verdicts.PartRows);
            if (tally.AddDirectory(body, edges: null, question.Exact))
            {
                question.Reads.Directories++;
                question.Reads.Unopened++;
                left.RemoveAt(c);
            }
        }

        return left.Count == 0;
    }

    /// <summary>Whether the path directories an entry names may answer for its rows: of an object of the version's own columns, and of every row it keeps.</summary>
    private bool MayAnswerUnopened(ObjectEntry entry) =>
        _take is null && _version.Schema.Holds(entry);

    /// <summary>
    /// Whether <paramref name="entry"/> names a path directory of each of <paramref name="columns"/>, which may then answer for
    /// the object unopened: an object of one granule, or whose table of contents lies in its file alone, names none.
    /// </summary>
    private bool NamesDirectories(ObjectEntry entry, PathColumn[] columns)
    {
        if (!MayAnswerUnopened(entry) || entry.Contents!.PathDirectories is not { } named)
        {
            return false;
        }

        foreach (PathColumn column in columns)
        {
            int field = VariantField(column);
            bool holds = false;
            foreach ((int at, _) in named)
            {
                holds |= at == field;
            }

            if (!holds)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The place among the version's fields of a top-level variant column; -1 for any other.</summary>
    private int VariantField(PathColumn column)
    {
        DType schema = _version.Schema.DType;
        int field = column.Field.SegmentsUtf8.Length == 1 ? schema.IndexOfField(column.Field.SegmentsUtf8[0]) : -1;
        return field >= 0 && schema.GetField(field).Kind == DTypeKind.Variant ? field : -1;
    }
}
