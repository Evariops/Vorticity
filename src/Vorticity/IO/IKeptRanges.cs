namespace Vorticity.IO;

/// <summary>
/// A reader whose reads a local cache may answer: it says, without reading, whether a range of the object would cost the
/// store nothing. What a warm-up of a dataset asks before it reads a segment, so that a second warm-up reads nothing more.
/// </summary>
internal interface IKeptRanges
{
    /// <summary>
    /// Whether the cache holds the bytes <c>[offset, offset + length)</c> of the object, read at <paramref name="alignment"/>:
    /// a read of them asks the store nothing.
    /// </summary>
    bool Keeps(long offset, int length, int alignment);
}
