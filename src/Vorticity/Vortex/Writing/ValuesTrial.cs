namespace Vorticity.Writing;

/// <summary>
/// What a column remembers, from one chunk to the next, of what the trials made of the values of its dictionaries and
/// run-ends: read and noted by the trials of a chunk's values.
/// </summary>
internal interface IValuesMemory
{
    /// <inheritdoc cref="ColumnWriter.ValuesHeldByZstd"/>
    bool ValuesHeldByZstd { get; }

    /// <inheritdoc cref="ColumnWriter.NoteValues"/>
    void NoteValues(ColumnScheme scheme, bool everyCandidate);
}

/// <summary>What the trials made of a chunk's values, and the chunks since they last tried every candidate on them.</summary>
/// <param name="Scheme">The scheme they took.</param>
/// <param name="Held">The chunks since every candidate was tried.</param>
internal readonly record struct ValuesTrial(ColumnScheme Scheme, int Held)
{
    /// <inheritdoc cref="ColumnWriter.ValuesHeldByZstd"/>
    internal bool HeldByZstd => Scheme == ColumnScheme.Zstd && Held < ColumnWriter.ValuesTrialEvery - 1;

    /// <summary>What it is once the trials of the next chunk's values took <paramref name="scheme"/>.</summary>
    internal ValuesTrial Then(ColumnScheme scheme, bool everyCandidate) => new ValuesTrial(scheme, everyCandidate ? 0 : Held + 1);

    /// <summary>
    /// What it most likely is after <paramref name="chunks"/> chunks more, whose values the trials take as they took these:
    /// every candidate tried on a chunk zstd does not hold.
    /// </summary>
    internal ValuesTrial After(int chunks)
    {
        ValuesTrial trial = this;
        for (int i = 0; i < chunks; i++)
        {
            trial = trial.Then(trial.Scheme, everyCandidate: !trial.HeldByZstd);
        }

        return trial;
    }
}
