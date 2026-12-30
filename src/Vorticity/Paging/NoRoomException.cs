using System;

namespace Vorticity.Paging;

/// <summary>
/// A state found no room for a block in the middle of a step. It unwinds to the lane, which ends the step, waits for the room
/// at its next one (<see cref="Workspace.StepAsync"/>), and makes what it was doing again. It never leaves the library.
/// </summary>
/// <remarks>
/// It is thrown before anything changed: the state is whole, but for the rows folded so far, which are folded again when that
/// changes nothing, and counted by the state when it would (<see cref="Aggregating.AggregateSlot.Folded"/>).
/// </remarks>
internal sealed class NoRoomException(long bytes) : Exception("A state waits for room in the middle of a step.")
{
    /// <summary>The bytes of the block.</summary>
    internal long Bytes => bytes;
}
