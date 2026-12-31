using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;
using Vorticity.Buffers;

namespace Vorticity.Paging;

/// <summary>
/// The right to touch a <see cref="Workspace"/>'s bytes, for as long as a piece of synchronous code runs. Its end gives the
/// right back: from then on the engine may set the state aside for whoever needs the room.
/// </summary>
/// <remarks>
/// <para>
/// A step waits for nothing, which the compiler sees to: a <c>ref struct</c> does not live across an <c>await</c>, nor do the
/// spans it gives. So whoever waits for memory holds none that another could be waiting for.
/// </para>
/// <para>
/// A rent refused is no failure. The step stops at the row it had reached, ends, and the next one begins once the room is
/// there. Rent first, change the state after: a row is taken whole or not at all.
/// </para>
/// </remarks>
internal readonly ref struct Step : IDisposable
{
    private readonly Workspace _space;

    /// <summary>A step on <paramref name="space"/>, which its caller holds.</summary>
    internal Step(Workspace space) => _space = space;

    /// <summary>The workspace the step is on.</summary>
    internal Workspace Space => _space;

    /// <summary>
    /// The bytes of <paramref name="block"/>, where they are now, until the step ends. Opened once a batch, not once a row:
    /// a row at a time, it adds a fifth to a third to what a table does with the row.
    /// </summary>
    /// <exception cref="InvalidOperationException">The block was returned, or never rented.</exception>
    [UnscopedRef]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> Span(Block block) => _space.Bytes(block);

    /// <summary>
    /// A block of <paramref name="bytes"/>, cleared. False, and none, when there is no room now: the next step begins once
    /// there is, for this block and for whatever the step had taken and returned.
    /// </summary>
    internal bool TryRent(int bytes, out Block block) => _space.TryRent(bytes, clears: true, out block);

    /// <summary>
    /// A page, its bytes left as they are: the one size that can be set aside (<see cref="Spool"/>). False as
    /// <see cref="TryRent"/>. Who just gave a full page to a spool gets the room of it back, before anyone else.
    /// </summary>
    internal bool TryRentPage(out Block page) => _space.TryRent(_space.Work.PageBytes, clears: false, out page);

    /// <summary>A block of <paramref name="bytes"/>, a page at most, its bytes left as they are. False as <see cref="TryRent"/>.</summary>
    internal bool TryRentPart(int bytes, out Block block) => _space.TryRent(bytes, clears: false, out block);

    /// <summary>
    /// A block of <paramref name="bytes"/> bytes, not cleared, if there is room now: something faster is done with it, which
    /// goes without all the same. Refused, nobody waits for it. Never of the page kept for who lays a state out
    /// (<see cref="MemoryCeiling.Spare"/>), which another may need meanwhile.
    /// </summary>
    internal bool TryRentSpare(long bytes, out Block block)
    {
        block = default;
        return bytes <= int.MaxValue && _space.TryStock(Blocks.BytesFor<byte>((int)bytes)) && _space.TryRent((int)bytes, clears: false, out block);
    }

    /// <summary>Gives <paramref name="block"/> back, and forgets it; nothing for one never rented.</summary>
    internal void Return(ref Block block)
    {
        if (!block.IsEmpty)
        {
            _space.Return(block);
            block = default;
        }
    }

    /// <summary>
    /// <paramref name="bytes"/> of scratch, whatever they held, gone with the step: a batch's group numbers, its masks. Never
    /// refused, the workspace having been opened for them (<see cref="Paging.Work.Open"/>).
    /// </summary>
    /// <exception cref="InvalidOperationException">The step takes more scratch than its workspace was opened for.</exception>
    [UnscopedRef]
    internal Span<byte> Scratch(int bytes) => _space.Scratch(bytes);

    /// <summary>Ends the step.</summary>
    public void Dispose() => _space.EndStep();
}

/// <summary>What <see cref="Workspace.StepAsync"/> returns: a task cannot carry a <see cref="Step"/>, which lives on the stack.</summary>
internal readonly struct StepAwaitable
{
    private readonly Workspace _space;
    private readonly Task? _settling;

    /// <summary>
    /// The step on <paramref name="space"/> that begins once <paramref name="settling"/> completes, the space held by then;
    /// null when it is held already, as most of the time, and nothing is allocated.
    /// </summary>
    internal StepAwaitable(Workspace space, Task? settling)
    {
        _space = space;
        _settling = settling;
    }

    /// <summary>What <c>await</c> asks for.</summary>
    public Awaiter GetAwaiter() => new Awaiter(_space, _settling);

    /// <summary>The wait for a step, which resumes on any thread.</summary>
    internal readonly struct Awaiter : ICriticalNotifyCompletion
    {
        private readonly Workspace _space;
        private readonly Task? _settling;

        /// <summary>The wait for <paramref name="settling"/>, then a step on <paramref name="space"/>.</summary>
        internal Awaiter(Workspace space, Task? settling)
        {
            _space = space;
            _settling = settling;
        }

        /// <summary>Whether the workspace is held already.</summary>
        public bool IsCompleted => _settling is null or { IsCompleted: true };

        /// <summary>The step, or what kept it from beginning.</summary>
        public Step GetResult()
        {
            if (_settling is { IsCompletedSuccessfully: false })
            {
                Throw(_settling);
            }

            return new Step(_space);
        }

        /// <inheritdoc/>
        public void OnCompleted(Action continuation) => Wait().OnCompleted(continuation);

        /// <inheritdoc/>
        public void UnsafeOnCompleted(Action continuation) => Wait().UnsafeOnCompleted(continuation);

        private ConfiguredTaskAwaitable.ConfiguredTaskAwaiter Wait() => (_settling ?? Task.CompletedTask).ConfigureAwait(false).GetAwaiter();

        private static void Throw(Task settling)
        {
            if (settling.Exception is { InnerException: { } failure })
            {
                ExceptionDispatchInfo.Throw(failure);
            }

            throw settling.IsCanceled ? new TaskCanceledException(settling) : new InvalidOperationException("The step was read before it began.");
        }
    }
}
