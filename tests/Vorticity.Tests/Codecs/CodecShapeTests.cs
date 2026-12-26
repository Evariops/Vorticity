// The one place that chooses between the two zstds and the two LZ4s, held where the compiler cannot: a decompressor of
// ManagedCompressions made anywhere else throws in a 32-bit process, and one of the runtime's allocates native memory in a
// 64-bit one.
using System.Text.RegularExpressions;
using Vorticity.Tests.Execution;
using Xunit;

namespace Vorticity.Tests.Codecs;

/// <summary>Holds each codec to the files that say in which process it runs.</summary>
public sealed partial class CodecShapeTests
{
    [GeneratedRegex(@"\bZstandard(Decoder|Encoder|Dictionary|Stream)\b")]
    private static partial Regex RuntimeZstd();

    [GeneratedRegex(@"\bZstdDecompressor\b|\bnew ZstdCompressor\b|\bZstdCompressor\?|\bLz4Block\b")]
    private static partial Regex ManagedCodec();

    /// <summary>The runtime's zstd is named by the two files <c>BannedSymbols.txt</c> leaves it open for.</summary>
    [Fact]
    public void TwoFilesNameTheRuntimesZstd() =>
        Assert.Equal(["Vorticity/Codecs/RuntimeZstdDecoder.cs", "Vorticity/Codecs/RuntimeZstdEncoder.cs"], ExecutionShapeTests.Files(RuntimeZstd()));

    /// <summary>ManagedCompressions' codecs are made and called by the three files that choose between them and the others.</summary>
    [Fact]
    public void ThreeFilesRunTheManagedCodecs() =>
        Assert.Equal(
            ["Vorticity/Codecs/Lz4Blocks.cs", "Vorticity/Codecs/ZstdFrameDecoder.cs", "Vorticity/Codecs/ZstdFrameEncoder.cs"],
            ExecutionShapeTests.Files(ManagedCodec()));
}
