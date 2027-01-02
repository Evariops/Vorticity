namespace Vorticity.Paging;

/// <summary>
/// Bytes a <see cref="Workspace"/> rents: a number and a length, and nothing of where they lie. Between two steps the engine
/// may move them, or lay their state out in pages and let them go; the bytes are reached through a <see cref="Step"/> alone.
/// </summary>
/// <remarks>
/// Eight bytes that hold no reference, so that a block can be named from within another: a group's record names the block its
/// values lie in, and the whole goes to a page as bytes. The number carries the turn of its place, which changes each time
/// the place serves again: a block opened once it was returned throws rather than read another's bytes.
/// </remarks>
internal readonly struct Block
{
    /// <summary>The bits of <see cref="Id"/> that number the place; those above are its turn.</summary>
    internal const int PlaceBits = 20;

    /// <summary>A block of <paramref name="length"/> bytes at the place and turn <paramref name="id"/> says.</summary>
    internal Block(uint id, int length)
    {
        Id = id;
        Length = length;
    }

    /// <summary>The block's place among its workspace's, and the place's turn.</summary>
    internal uint Id { get; }

    /// <summary>The bytes asked for.</summary>
    internal int Length { get; }

    /// <summary>Whether it is no block: never rented, or returned.</summary>
    internal bool IsEmpty => Length == 0;

    /// <summary>The place's number.</summary>
    internal int Place => (int)(Id & ((1u << PlaceBits) - 1));

    /// <summary>The place's turn when the block was rented.</summary>
    internal uint Turn => Id >> PlaceBits;
}
