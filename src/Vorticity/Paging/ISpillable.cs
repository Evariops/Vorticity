namespace Vorticity.Paging;

/// <summary>
/// The state of a piece of work that can go to disk if it must. It says how it lies in pages, and nothing else: whether it
/// goes, and when, is the engine's to decide, which alone sees the memory of every work (<see cref="MemoryEngine"/>).
/// </summary>
internal interface ISpillable
{
    /// <summary>
    /// Lays the state out in pages, gives them to a <see cref="Spool"/> as they fill, and starts again from an empty state.
    /// The pages stay in memory for as long as there is room for them.
    /// </summary>
    /// <param name="step">The step the state's blocks are reached through.</param>
    /// <returns>
    /// Whether it is done. False when a page was refused: the engine makes room for one and calls again, and the state goes
    /// on where it stopped.
    /// </returns>
    /// <remarks>
    /// <para>
    /// The engine calls it between two steps of the work, from any flow, and never while memory is not short. What the work
    /// keeps from one step to the next must hold afterwards: a count of the rows it took does, the number of a group does not.
    /// </para>
    /// <para>
    /// A state holds the pages it fills from its start, one a packet: a page given back full makes room for the next one, so
    /// that laying a state out never takes more memory than it holds.
    /// </para>
    /// </remarks>
    bool ToPages(in Step step);
}
