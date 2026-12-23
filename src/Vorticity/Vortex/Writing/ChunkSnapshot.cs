using System.Collections.Generic;

namespace Vorticity.Writing;

/// <summary>
/// What a column's ingest knows of one of its chunks, taken from its <see cref="ColumnWriter"/> as the chunk leaves its
/// gathering for an emission of its own (<see cref="ColumnWriter.Freeze"/>): the emission reads it on any lane while the
/// column ingests the blocks after the chunk, and what the emission decides comes back to the column when the chunk lands
/// in the file (<see cref="ColumnWriter.Land"/>). A tree of the shape of the column's.
/// </summary>
/// <remarks>
/// The column's own state could not be read there: its lists of blocks grow and move as blocks close, its width slots are
/// taken and given back, and its distinct table runs on the next chunk's rows. So the chunk's summary, its widths' sum and
/// what its table held at its last block are copied, and its table itself goes with it, the column starting the next
/// chunk in another. What the emission decides for the next chunk's ingest, whether its table and its widths run, is held
/// here until the chunk lands, a point of the rows' own order, so that the work the ingest does is the same at any degree.
/// <para>
/// The plan of a chunk is chosen under what the chunk before left in the column's memory of its plans, and the chunks of a
/// column in emission are compressed at once. So a chunk assumes that memory as it starts (<see cref="Assume"/>), as it
/// stands with what the chunks before it most likely leave, and keeps aside what it read of it and what it notes. Once the
/// chunk before is settled, what it read is held to what the memory then says (<see cref="Holds"/>): the same, as it is
/// chunk after chunk of a column whose plan holds, and what it noted is the column's (<see cref="Settle"/>); else the chunk
/// is chosen and compressed again, under the memory itself (<see cref="Forget"/>).
/// </para>
/// </remarks>
internal sealed class ChunkSnapshot : IValuesMemory
{
    /// <summary>The column the chunk is of, whose memory of its plans the emission reads and writes.</summary>
    internal ColumnWriter Column = null!;

    /// <summary>The chunk's first block and its blocks.</summary>
    internal int FirstBlock;

    /// <inheritdoc cref="FirstBlock"/>
    internal int BlockCount;

    /// <summary>The column's summary over the chunk.</summary>
    internal BlockStats Stats;

    /// <summary>The chunk's pair of width histograms, summed, when every block of it carried them (<see cref="HasWidths"/>).</summary>
    internal int[] Widths = new int[BitPackWidths.Length];

    /// <inheritdoc cref="Widths"/>
    internal bool HasWidths;

    /// <summary>The chunk's distinct table, taken from the column; null when it ran none. Given back once the chunk is compressed.</summary>
    internal DistinctTable? Table;

    /// <summary>What the table held when the chunk's last block closed, or <c>(-1, 0, -1)</c>.</summary>
    internal (int Distinct, long Heap, long Named) TableAtClose;

    /// <summary>The snapshots of the column's children, <see cref="ChildCount"/> of them.</summary>
    internal ChunkSnapshot?[] Children = [];

    /// <inheritdoc cref="Children"/>
    internal int ChildCount;

    /// <summary>Whether the emission wrote the chunk under a plan it remembered (<see cref="Remember"/>).</summary>
    internal bool Remembered;

    /// <summary>What the chunk was written as, one more than its scheme, for its blocks.</summary>
    internal byte Written;

    /// <summary>Whether the chunks the column ingests after this one lands run its distinct table.</summary>
    internal bool Live;

    /// <summary>Whether they count its widths.</summary>
    internal bool WidthsLive;

    // What it assumes of its column's memory (Assume), whether it read the plans', and what it read and noted of the values'
    // in their order; the bit-packings priced from the ingested widths and the elements that had to be counted directly; and
    // what it was written as.
    private bool _assumes;
    private ColumnWriter.PlanMemory? _memory;
    private bool _memoryRead;
    private ValuesTrial _values;
    private readonly List<ValuesStep> _valuesSteps = [];
    private int _widthsServed;
    private int _elementsUnserved;
    private IChunkLedger? _ledger;
    private ColumnWriter.PlanNote? _note;
    private bool _keeps;

    /// <summary>A read of what zstd holds of the values, which answered <paramref name="Held"/>, or, <paramref name="Noted"/>, what the trials made of them.</summary>
    private readonly record struct ValuesStep(bool Noted, bool Held, ColumnScheme Scheme, bool EveryCandidate);

    /// <summary>
    /// Assumes, all the way down, what the column's memory of its plans will be once the <paramref name="before"/> chunks in
    /// emission before this one are settled: the plan that holds now, its values taken as they were. Runs while nothing
    /// settles a chunk of the column.
    /// </summary>
    internal void Assume(int before)
    {
        Forget();
        _assumes = true;
        _memory = Column.Memory;
        _values = Column.ValuesTrial.After(before);
        for (int i = 0; i < ChildCount; i++)
        {
            Children[i]?.Assume(before);
        }
    }

    /// <summary>
    /// Whether what the chunk read of the memory it assumed is what the column's memory says, all the way down: the plan it
    /// was compressed under is then the one it would have been chosen under after the chunk before.
    /// </summary>
    internal bool Holds()
    {
        if (_memoryRead && !ColumnWriter.PlanMemory.Alike(_memory, Column.Memory))
        {
            return false;
        }

        ValuesTrial values = Column.ValuesTrial;
        foreach (ValuesStep step in _valuesSteps)
        {
            if (step.Noted)
            {
                values = values.Then(step.Scheme, step.EveryCandidate);
            }
            else if (values.HeldByZstd != step.Held)
            {
                return false;
            }
        }

        for (int i = 0; i < ChildCount; i++)
        {
            if (Children[i] is { } child && !child.Holds())
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Hands the column, all the way down, what the chunk noted while it assumed its memory.</summary>
    internal void Settle()
    {
        if (_assumes)
        {
            _assumes = false;
            foreach (ValuesStep step in _valuesSteps)
            {
                if (step.Noted)
                {
                    Column.NoteValues(step.Scheme, step.EveryCandidate);
                }
            }

            if (_widthsServed > 0)
            {
                Column.NoteWidthsServed(_widthsServed);
            }

            for (int i = 0; i < _elementsUnserved; i++)
            {
                _ledger!.ElementsUnserved();
            }

            if (_note is { } note)
            {
                Hand(in note, _keeps);
            }
        }

        for (int i = 0; i < ChildCount; i++)
        {
            Children[i]?.Settle();
        }
    }

    /// <summary>Lets go, all the way down, of what the chunk assumed and noted: it reads its column's memory from here on, and writes to it.</summary>
    internal void Forget()
    {
        _assumes = false;
        _memory = null;
        _memoryRead = false;
        _valuesSteps.Clear();
        _widthsServed = 0;
        _elementsUnserved = 0;
        _ledger = null;
        _note = null;
        for (int i = 0; i < ChildCount; i++)
        {
            Children[i]?.Forget();
        }
    }

    /// <summary>The column's memory of its last chunk, or none, as the chunk assumes it.</summary>
    internal ColumnWriter.PlanMemory? Memory
    {
        get
        {
            if (!_assumes)
            {
                return Column.Memory;
            }

            _memoryRead = true;
            return _memory;
        }
    }

    /// <inheritdoc/>
    public bool ValuesHeldByZstd
    {
        get
        {
            if (!_assumes)
            {
                return Column.ValuesHeldByZstd;
            }

            bool held = _values.HeldByZstd;
            _valuesSteps.Add(new ValuesStep(Noted: false, held, default, EveryCandidate: false));
            return held;
        }
    }

    /// <inheritdoc/>
    public void NoteValues(ColumnScheme scheme, bool everyCandidate)
    {
        if (!_assumes)
        {
            Column.NoteValues(scheme, everyCandidate);
            return;
        }

        _values = _values.Then(scheme, everyCandidate);
        _valuesSteps.Add(new ValuesStep(Noted: true, Held: false, scheme, everyCandidate));
    }

    /// <summary>Notes that the chunk's bit-packing was priced from the ingested widths.</summary>
    internal void NoteWidthsServed()
    {
        if (_assumes)
        {
            _widthsServed++;
        }
        else
        {
            Column.NoteWidthsServed();
        }
    }

    /// <summary>Notes that the chunk's elements had to be counted directly, for <paramref name="ledger"/>.</summary>
    internal void ElementsUnserved(IChunkLedger ledger)
    {
        if (_assumes)
        {
            _ledger = ledger;
            _elementsUnserved++;
        }
        else
        {
            ledger.ElementsUnserved();
        }
    }

    /// <summary>
    /// Takes what the chunk was written as, against what it was priced at, into the column's memory of its plans, which the
    /// column's next emission reads; what it decides for the ingest waits here until the chunk lands.
    /// </summary>
    internal void Remember(in ColumnPlan plan, long actualBytes, bool keeps = false)
    {
        ColumnWriter.PlanNote note = ColumnWriter.PlanNote.Of(in plan, actualBytes);
        if (_assumes)
        {
            _note = note;
            _keeps = keeps;
            return;
        }

        Hand(in note, keeps);
    }

    private void Hand(in ColumnWriter.PlanNote note, bool keeps)
    {
        (Written, Live, WidthsLive) = Column.RememberPlan(in note, keeps);
        Remembered = true;
    }

    /// <summary>Gives every table of the tree back to its column, emptied: the chunk is compressed.</summary>
    internal void GiveTables()
    {
        if (Table is { } table)
        {
            Table = null;
            Column.GiveTable(table);
        }

        for (int i = 0; i < ChildCount; i++)
        {
            Children[i]?.GiveTables();
        }
    }
}
