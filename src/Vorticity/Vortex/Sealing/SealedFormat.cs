using System;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Vorticity.Sealing;

/// <summary>
/// The constants of the sealed format and the derivation of its keys: what every writer and reader
/// of a sealed object agrees on, version 1 (docs/design/18-encryption.md).
/// </summary>
/// <remarks>
/// The format version fixes the suite: AES-256-GCM with 96-bit nonces and 128-bit tags, keys derived
/// by HKDF-SHA-256 from the data key and each epoch's salt, and a commitment to that key checked
/// before any frame is decrypted. There is no suite field to edit.
/// </remarks>
internal static class SealedFormat
{
    /// <summary>The first eight bytes of a sealed object.</summary>
    internal static ReadOnlySpan<byte> HeaderMagic => "VXSEALED"u8;

    /// <summary>The last four bytes of a sealed object, where a Vortex file ends with <c>VTXF</c>.</summary>
    internal static ReadOnlySpan<byte> TrailerMagic => "VXSE"u8;

    /// <summary>The only version this build reads and writes.</summary>
    internal const ushort Version = 1;

    /// <summary>The magic, then the descriptor's length as a 32-bit integer.</summary>
    internal const int HeaderPrefixBytes = 12;

    /// <summary>The trailer's length, then its magic.</summary>
    internal const int TrailerSuffixBytes = 8;

    internal const int TagBytes = 16;
    internal const int NonceBytes = 12;
    internal const int KeyBytes = 32;
    internal const int SaltBytes = 32;
    internal const int CommitmentBytes = 32;
    internal const int ObjectIdBytes = 16;
    internal const int BindingBytes = 32;

    /// <summary>4 KiB, the smallest frame.</summary>
    internal const int MinFrameLog2 = 12;

    /// <summary>1 MiB, the largest frame.</summary>
    internal const int MaxFrameLog2 = 20;

    /// <summary>64 KiB, the frame size a writer uses unless told otherwise.</summary>
    internal const int DefaultFrameLog2 = 16;

    internal const int MaxKeyIdBytes = 255;
    internal const int MaxKeyContextBytes = 255;
    internal const int MaxWrappedKeyBytes = 1024;

    /// <summary>The epochs a trailer may list: far past any file's appends, and a bound on what a hostile trailer makes a reader parse.</summary>
    internal const int MaxEpochs = 1 << 16;

    /// <summary>The frames an epoch may hold, within every limit NIST SP 800-38D sets on one key.</summary>
    internal const long MaxFramesPerEpoch = 1L << 32;

    /// <summary>An epoch's entry in the trailer: where its frames start and its plaintext length.</summary>
    internal const int EpochEntryBytes = 16;

    /// <summary>An appended epoch's entry also carries its salt and its commitment.</summary>
    internal const int AppendedEpochEntryBytes = EpochEntryBytes + SaltBytes + CommitmentBytes;

    /// <summary>The longest descriptor: the fixed fields, and a key id, a context and a wrapped key each as long as allowed.</summary>
    internal const int MaxDescriptorBytes = 2 + 1 + ObjectIdBytes + BindingBytes + 1 + MaxKeyIdBytes + 1 + MaxKeyContextBytes + 2
        + MaxWrappedKeyBytes + SaltBytes + CommitmentBytes;

    /// <summary>The longest trailer: the longest descriptor and every epoch a trailer may list, a bound on what a hostile length makes a reader fetch.</summary>
    internal const int MaxTrailerBytes = MaxDescriptorBytes + 4 + EpochEntryBytes + ((MaxEpochs - 1) * AppendedEpochEntryBytes) + TrailerSuffixBytes;

    /// <summary>The bytes of a trailer of usual length, which the first read of an open counts on: a descriptor and a few epochs.</summary>
    internal const int OpenTrailerBytes = 4096;

    /// <summary>The bytes an open reads first from the end of a sealed file: a trailer of usual length and two frames of the default size.</summary>
    internal const int OpenReadBytes = OpenTrailerBytes + (2 * ((1 << DefaultFrameLog2) + TagBytes));

    /// <summary>
    /// The bytes an open reads first from the end of a sealed file whose plaintext's last <paramref name="tailBytes"/> the
    /// open that follows reads, as its caller knows before any read (an object's entry records its length and its footer's):
    /// those bytes, from a boundary of the largest alignment, widened down to the start of their frame, with their tags and a
    /// trailer of usual length; <see cref="OpenReadBytes"/> at least. Over frames of the default size or smaller the tail is
    /// then decrypted from this one read, where it took a second; over larger frames a second read may still follow, as before.
    /// </summary>
    internal static long OpenReadBytesFor(long tailBytes)
    {
        if (tailBytes <= 0)
        {
            return OpenReadBytes;
        }

        long frame = 1L << DefaultFrameLog2;
        long plain = tailBytes + VortexLimits.MaxAlignment + frame;
        long frames = (plain + frame - 1) / frame;
        return Math.Max(OpenReadBytes, OpenTrailerBytes + plain + (frames * TagBytes));
    }

    /// <summary>The prefix of every derivation's info.</summary>
    private static ReadOnlySpan<byte> InfoPrefix => "vorticity/sealed/v1"u8;

    private static ReadOnlySpan<byte> KeyLabel => "key"u8;

    private static ReadOnlySpan<byte> CommitLabel => "commit"u8;

    /// <summary>The prefix, the descriptor's hash, the epoch's index and its first plaintext offset.</summary>
    private const int InfoBytes = 19 + 32 + 4 + 8;

    /// <summary>The frames of an epoch of <paramref name="plainLength"/> plaintext bytes: an empty epoch still has one, empty, so that it has a last frame.</summary>
    internal static long FrameCount(long plainLength, int frameSize) =>
        plainLength == 0 ? 1 : ((plainLength - 1) / frameSize) + 1;

    /// <summary>The ciphertext an epoch of <paramref name="plainLength"/> plaintext bytes occupies.</summary>
    internal static long CipherLength(long plainLength, int frameSize) =>
        plainLength + (FrameCount(plainLength, frameSize) * TagBytes);

    /// <summary>The plaintext an epoch whose frames occupy <paramref name="cipherLength"/> bytes holds, or -1 when no epoch occupies exactly that.</summary>
    internal static long PlainLength(long cipherLength, int frameSize)
    {
        if (cipherLength < TagBytes)
        {
            return -1;
        }

        long frames = ((cipherLength - 1) / (frameSize + TagBytes)) + 1;
        long plain = cipherLength - (frames * TagBytes);
        return plain >= 0 && CipherLength(plain, frameSize) == cipherLength ? plain : -1;
    }

    /// <summary>
    /// The length of an object of one epoch holding <paramref name="plainLength"/> bytes, whose
    /// descriptor is <paramref name="descriptorLength"/> bytes: the header, the frames, and a trailer
    /// with the descriptor again and one epoch.
    /// </summary>
    internal static long SealedLength(int descriptorLength, long plainLength, int frameSize) =>
        HeaderPrefixBytes + descriptorLength + CipherLength(plainLength, frameSize) + OneEpochTrailerBytes(descriptorLength);

    /// <summary>The trailer of an object of one epoch: the descriptor, the count, the entry, the length and the magic.</summary>
    internal static int OneEpochTrailerBytes(int descriptorLength) => descriptorLength + 4 + EpochEntryBytes + TrailerSuffixBytes;

    /// <summary>Writes the nonce of frame <paramref name="index"/>: the index as a little-endian 64-bit integer, then the flags, bit 0 marking the epoch's last frame.</summary>
    internal static void Nonce(long index, bool final, Span<byte> nonce)
    {
        BinaryPrimitives.WriteInt64LittleEndian(nonce, index);
        BinaryPrimitives.WriteUInt32LittleEndian(nonce[8..], final ? 1u : 0u);
    }

    /// <summary>
    /// Derives the key and the commitment of epoch <paramref name="epoch"/>, whose plaintext starts at
    /// <paramref name="firstOffset"/>, from the data key, the epoch's salt and the descriptor's hash.
    /// </summary>
    internal static void Derive(
        ReadOnlySpan<byte> dataKey, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> descriptorHash,
        uint epoch, long firstOffset, Span<byte> key, Span<byte> commitment)
    {
        Span<byte> prk = stackalloc byte[32];
        Span<byte> keyInfo = stackalloc byte[6 + InfoBytes];
        Span<byte> commitInfo = stackalloc byte[6 + InfoBytes];
        try
        {
            Extract(dataKey, salt, prk);
            int keyInfoLength = Info(KeyLabel, descriptorHash, epoch, firstOffset, keyInfo);
            int commitInfoLength = Info(CommitLabel, descriptorHash, epoch, firstOffset, commitInfo);
            Expand(prk, keyInfo[..keyInfoLength], key[..KeyBytes]);
            Expand(prk, commitInfo[..commitInfoLength], commitment[..CommitmentBytes]);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(prk);
        }
    }

    /// <summary>
    /// HKDF-Extract with SHA-256 (RFC 5869): the pseudorandom key of <paramref name="inputKey"/> under
    /// <paramref name="salt"/>. The platform's arguments come in another order than the RFC's, which
    /// the RFC's vectors check here.
    /// </summary>
    internal static void Extract(ReadOnlySpan<byte> inputKey, ReadOnlySpan<byte> salt, Span<byte> pseudorandomKey) =>
        HKDF.Extract(HashAlgorithmName.SHA256, inputKey, salt, pseudorandomKey);

    /// <summary>HKDF-Expand with SHA-256 (RFC 5869): <paramref name="output"/> filled from <paramref name="pseudorandomKey"/> and <paramref name="info"/>.</summary>
    internal static void Expand(ReadOnlySpan<byte> pseudorandomKey, ReadOnlySpan<byte> info, Span<byte> output) =>
        HKDF.Expand(HashAlgorithmName.SHA256, pseudorandomKey, output, info);

    private static int Info(ReadOnlySpan<byte> label, ReadOnlySpan<byte> descriptorHash, uint epoch, long firstOffset, Span<byte> info)
    {
        label.CopyTo(info);
        int at = label.Length;
        InfoPrefix.CopyTo(info[at..]);
        at += InfoPrefix.Length;
        descriptorHash[..32].CopyTo(info[at..]);
        at += 32;
        BinaryPrimitives.WriteUInt32LittleEndian(info[at..], epoch);
        at += 4;
        BinaryPrimitives.WriteInt64LittleEndian(info[at..], firstOffset);
        return at + 8;
    }
}
