using System;
using System.Threading.Tasks;

namespace Vorticity.Execution;

/// <summary>
/// A <see cref="ValueTask{TResult}"/> begun ahead of its await and kept, in an array or a field, to be awaited once: what a flow
/// that starts several reads together and awaits them after holds. A value task awaited twice, or never, is undefined; the
/// holder says which it would be.
/// </summary>
/// <typeparam name="T">What the value task yields.</typeparam>
internal struct Begun<T>
{
    private ValueTask<T> _begun;
    private bool _held;

    /// <summary>Whether a value task is kept here, and not taken yet.</summary>
    internal readonly bool IsHeld => _held;

    /// <summary>Keeps <paramref name="begun"/>, which nothing else holds, to be taken once.</summary>
    /// <exception cref="InvalidOperationException">A value task is kept here already, not taken yet.</exception>
    internal void Keep(ValueTask<T> begun)
    {
        if (_held)
        {
            throw new InvalidOperationException("A value task is kept here already, which nobody took: it would never be awaited.");
        }

        _begun = begun;
        _held = true;
    }

    /// <summary>The value task kept, handed out once: the holder forgets it.</summary>
    /// <exception cref="InvalidOperationException">No value task is kept here, or it was taken already.</exception>
    internal ValueTask<T> TakeAsync()
    {
        if (!_held)
        {
            throw new InvalidOperationException("No value task is kept here, or it was taken already: it would be awaited twice.");
        }

        ValueTask<T> begun = _begun;
        _begun = default;
        _held = false;
        return begun;
    }
}
