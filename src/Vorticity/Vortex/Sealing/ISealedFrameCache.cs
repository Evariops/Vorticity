using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Vorticity.Buffers;

namespace Vorticity.Sealing;

/// <summary>
/// What a sealed object's reader may keep on a local disk: the object's trailer, the frames that hold a region its table
/// of contents declares, and, when the cache keeps data, the frames of the other segments it reads, each as the store
/// holds it. Never a key, never a plaintext byte. The reader authenticates what it reads back as it does what the store
/// sends, frame by frame, and drops what fails.
/// </summary>
internal interface ISealedFrameCache
{
    /// <summary>
    /// The object's trailer as the store holds it, for the caller to release; null when the cache does not hold it. Read on
    /// the system's asynchronous read when its bytes are not in memory.
    /// </summary>
    ValueTask<SegmentOwner?> ReadTrailerAsync();

    /// <summary>Keeps the object's trailer, once it has opened the object.</summary>
    void AdmitTrailer(ReadOnlySpan<byte> trailer);

    /// <summary>Drops the trailer kept, which did not open the object.</summary>
    void DropTrailer();

    /// <summary>Whether plaintext <c>[offset, offset + length)</c> is a region the object's table of contents declares.</summary>
    bool Declares(ulong offset, uint length);

    /// <summary>Whether <paramref name="plain"/>, read for the declared region at <paramref name="offset"/>, holds its checksum.</summary>
    bool Holds(ulong offset, uint length, ReadOnlySpan<byte> plain);

    /// <summary>
    /// Whether the reader keeps, besides the frames of the declared regions, the frames of every other segment it reads: the
    /// object's data and its footer, which the cache writes behind the read.
    /// </summary>
    bool KeepsData { get; }

    /// <summary>Whether the cache holds the frame of <paramref name="length"/> bytes at <paramref name="cipherOffset"/> in the object, kept for a region or for the data.</summary>
    bool HoldsFrame(long cipherOffset, int length);

    /// <summary>
    /// The frame of <paramref name="length"/> bytes at <paramref name="cipherOffset"/>, for the caller to release: a view of its
    /// file, or of the buffer it waits in for its write, in the call; its bytes read asynchronously otherwise; null when
    /// not held, or torn.
    /// </summary>
    ValueTask<SegmentOwner?> ReadFrameAsync(long cipherOffset, int length);

    /// <summary>Keeps the frame at <paramref name="cipherOffset"/> of a declared region, once authenticated.</summary>
    void AdmitFrame(long cipherOffset, ReadOnlySpan<byte> frame);

    /// <summary>
    /// Keeps the frame at <paramref name="cipherOffset"/> of a segment that is no declared region, once authenticated, behind
    /// the reader: <paramref name="owner"/>, whose memory holds <paramref name="frame"/>, is held until the cache's writer has
    /// written it. Not kept when the cache keeps no data, nor when the writes waiting would hold up the read.
    /// </summary>
    void AdmitDataFrame(long cipherOffset, SegmentOwner owner, VortexBuffer frame);

    /// <summary>Drops the frame kept at <paramref name="cipherOffset"/>, which did not authenticate.</summary>
    void DropFrame(long cipherOffset, int length);

    /// <summary>
    /// Makes <paramref name="mine"/> the read of each frame at the places <paramref name="frames"/> gives that no other reader
    /// of the object is fetching, the cache's readers of the object in every scan included, and adds its place to
    /// <paramref name="registered"/>; adds to <paramref name="theirs"/> the reads that fetch the others. The caller ends what it
    /// registered with <see cref="EndReadFrames"/> once the frames it read are kept, and before it waits for another's.
    /// </summary>
    void BeginReadFrames(ReadOnlySpan<long> frames, TaskCompletionSource mine, List<long> registered, List<Task> theirs);

    /// <summary>Ends the reads <see cref="BeginReadFrames"/> registered to <paramref name="mine"/>: those who wait on it look again.</summary>
    void EndReadFrames(ReadOnlySpan<long> frames, TaskCompletionSource mine);
}
