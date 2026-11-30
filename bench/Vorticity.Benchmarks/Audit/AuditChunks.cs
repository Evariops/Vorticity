// The chunks of one column written under an encoding hint into a file in memory, each read back as its blob, for a
// bench that calls a decoder's kernel on its chunks directly: the decode or the predicate of the encoding alone,
// without the scan around it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Vorticity.Arrays;
using Vorticity.Buffers;
using Vorticity.Compute;
using Vorticity.IO;
using Vorticity.Layouts;
using Vorticity.Types;

namespace Vorticity.Benchmarks.Audit;

/// <summary>A column's chunks, their blobs held in memory, and a context that reads them.</summary>
internal sealed class AuditChunks : IDisposable
{
    private readonly List<(VortexBuffer Blob, int Rows, DType DType)> _chunks = [];
    private readonly List<SegmentOwner> _owners = [];
    private readonly VortexFile _file;
    private readonly ScanContext _context;

    private AuditChunks(VortexFile file)
    {
        _file = file;
        _context = new ScanContext(file);
    }

    /// <summary>The chunks' count.</summary>
    internal int Count => _chunks.Count;

    /// <summary>The rows of every chunk together.</summary>
    internal int Rows { get; private set; }

    /// <summary>The encodings the file's chunks use, for the bench's printout.</summary>
    internal string Encodings => string.Join(", ", _file.ResolvedArrayEncodings.ToArray());

    /// <summary>Writes <paramref name="rows"/> under <paramref name="hint"/> for its column <paramref name="column"/>, and reads its chunks.</summary>
    internal static AuditChunks Write<T>(T[] rows, string column, EncodingHint? hint, int rowBlockSize = 0)
        where T : IVortexRecord<T>
    {
        string path = Path.Combine(Path.GetTempPath(), $"vorticity-audit-chunks-{Guid.NewGuid():N}.vortex");
        try
        {
            WriteAsync(path, rows, column, hint, rowBlockSize).GetAwaiter().GetResult();
            VortexFile file = VortexFile.OpenAsync(new MemorySegmentSource(System.IO.File.ReadAllBytes(path)), VortexOpenOptions.Default).AsTask().GetAwaiter().GetResult();
            AuditChunks chunks = new AuditChunks(file);
            chunks.Collect(file.LayoutTree.Root);
            return chunks;
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }

    private static async Task WriteAsync<T>(string path, T[] rows, string column, EncodingHint? hint, int rowBlockSize)
        where T : IVortexRecord<T>
    {
        VortexWriteOptions options = new VortexWriteOptions();
        if (hint is { } chosen)
        {
            options = options with { EncodingHints = new Dictionary<string, EncodingHint> { [column] = chosen } };
        }

        if (rowBlockSize > 0)
        {
            options = options with { RowBlockSize = rowBlockSize };
        }

        await using VortexFileWriter writer = VortexSession.Default.CreateWriter<T>(path, options);
        await writer.WriteAsync<T>(rows, CancellationToken.None).ConfigureAwait(false);
        await writer.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void Collect(LayoutNode node)
    {
        if (node.Encoding == LayoutEncodingId.Flat)
        {
            uint segment = node.Segments[0];
            SegmentOwner owner = _file.Segments.ReadAsync(_file.SegmentSpecs[(int)segment], CancellationToken.None).AsTask().GetAwaiter().GetResult();
            _owners.Add(owner);
            _chunks.Add((owner.Buffer, checked((int)node.RowCount), node.DType));
            Rows += checked((int)node.RowCount);
            return;
        }

        // A zone map's or statistics' second child is its table, not the column's values.
        int children = node.Encoding is LayoutEncodingId.Zoned or LayoutEncodingId.Stats ? 1 : node.ChildCount;
        for (int c = 0; c < children; c++)
        {
            Collect(node.GetChild(c));
        }
    }

    /// <summary>The root node of chunk <paramref name="chunk"/>, its blob loaded into the context, and the decoder of its encoding.</summary>
    internal ArrayDecoder Load(int chunk, out int rows, out DType dtype)
    {
        _context.ResetBatch();
        (VortexBuffer blob, rows, dtype) = _chunks[chunk];
        _context.Decode.LoadBlob(blob);
        ArrayNode root = _context.Nodes.Root;
        return ArrayDecoderTable.Require(_context, root.Encoding, root.EncodingSpecIndex);
    }

    /// <summary>The root node of the chunk last loaded.</summary>
    internal ArrayNode Root => _context.Nodes.Root;

    /// <summary>The decode context the chunks load into.</summary>
    internal ArrayDecodeContext Context => _context.Decode;

    /// <summary>The rows every chunk's encoding says <paramref name="predicate"/> holds of, or -1 when one declines.</summary>
    internal long Evaluate(EncodedPredicate predicate, ulong[] truth, ulong[] known)
    {
        long kept = 0;
        for (int c = 0; c < _chunks.Count; c++)
        {
            ArrayDecoder decoder = Load(c, out int rows, out DType dtype);
            ArrayNode root = Root;
            PredicateBits bits = new PredicateBits(truth, known, rows);
            if (!decoder.TryEvaluate(_context.Decode, in root, dtype, rows, predicate, ref bits))
            {
                return -1;
            }

            for (int w = 0; w < PredicateBits.WordsOf(rows); w++)
            {
                kept += System.Numerics.BitOperations.PopCount(truth[w]);
            }
        }

        return kept;
    }

    /// <summary>Every chunk decoded whole, its rows counted.</summary>
    internal long Decode()
    {
        long rows = 0;
        for (int c = 0; c < _chunks.Count; c++)
        {
            Load(c, out int count, out DType dtype);
            ArrayNode root = Root;
            int node = _context.Decode.DecodeRoot(in root, dtype, count, keepEncoding: false);
            rows += _context.Canonical.RecordRef(node).Length;
        }

        return rows;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _context.Dispose();
        foreach (SegmentOwner owner in _owners)
        {
            owner.Release();
        }

        _file.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
