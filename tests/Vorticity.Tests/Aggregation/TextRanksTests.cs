using System;
using System.Linq;
using System.Text;
using System.Threading;
using Vorticity.Aggregating;
using Vorticity.Buffers;
using Xunit;

namespace Vorticity.Tests.Aggregation;

/// <summary>
/// The ranks an order of texts sorts by: those of a bytewise sort, equal texts of one rank, the nulls past every text in
/// both directions, whatever the texts share, wherever they end, a zero byte apart from an end.
/// </summary>
public sealed class TextRanksTests
{
    [Theory]
    [InlineData("few", 9)]
    [InlineData("short", 5_000)]
    [InlineData("long", 5_000)]
    [InlineData("nested", 3_000)]
    [InlineData("zeros", 5_000)]
    [InlineData("same", 5_000)]
    [InlineData("equal", 40)]
    [InlineData("none", 100)]
    public void TextsAreRankedAsABytewiseSortRanksThem(string shape, int count)
    {
        Random random = new Random(count);
        byte[]?[] texts = new byte[]?[count];
        for (int i = 0; i < count; i++)
        {
            texts[i] = random.Next(20) == 0 || shape == "none" ? null : Text(shape, random);
        }

        byte[][] order = [.. texts.OfType<byte[]>().Order(Bytewise)];
        foreach (bool descending in new[] { false, true })
        {
            ulong[] ranks = new ulong[count];
            Assert.True(TextRanks.TryRank(new Texts(texts), ranks, descending, MemoryAccount.Kept, CancellationToken.None));
            for (int i = 0; i < count; i++)
            {
                if (texts[i] is not { } text)
                {
                    Assert.Equal((ulong)order.Length, ranks[i]);
                    continue;
                }

                int first = Array.BinarySearch(order, text, Bytewise);
                while (first > 0 && order[first - 1].AsSpan().SequenceEqual(text))
                {
                    first--;
                }

                Assert.Equal((ulong)(descending ? order.Length - 1 - first : first), ranks[i]);
            }
        }
    }

    [Fact]
    public void ABudgetTooSmallForTheRanksLeavesTheOrderToComparisons()
    {
        byte[]?[] texts = [.. Enumerable.Range(0, 100_000).Select(static i => Encoding.UTF8.GetBytes($"text {i}"))];
        using TestMemory memory = new TestMemory(Budgets.Of(1 << 20));
        Assert.False(TextRanks.TryRank(new Texts(texts), new ulong[texts.Length], descending: false, memory.Account, CancellationToken.None));
        Assert.Throws<OperationCanceledException>(() =>
            TextRanks.TryRank(new Texts(texts), new ulong[texts.Length], descending: false, MemoryAccount.Kept, new CancellationToken(canceled: true)));
    }

    private static readonly System.Collections.Generic.Comparer<byte[]> Bytewise =
        System.Collections.Generic.Comparer<byte[]>.Create(static (a, b) => a.AsSpan().SequenceCompareTo(b));

    private static byte[] Text(string shape, Random random) => shape switch
    {
        "short" => Encoding.UTF8.GetBytes(random.Next(30_000).ToString()),
        "long" => Encoding.UTF8.GetBytes($"https://www.example.com/{random.Next(9)}/page/{random.Next(900)}?session={random.Next(3)}"),
        "nested" => [.. Enumerable.Repeat((byte)'a', random.Next(400))],
        "zeros" => [.. Enumerable.Range(0, random.Next(20)).Select(_ => (byte)(random.Next(4) == 0 ? 255 : 0))],
        "same" => Encoding.UTF8.GetBytes(random.Next(2) == 0 ? "the same text again" : "the same text again, longer"),
        "equal" => "one text"u8.ToArray(),
        _ => Encoding.UTF8.GetBytes(((char)('a' + random.Next(4))).ToString()),
    };

    private readonly struct Texts(byte[]?[] texts) : ITexts
    {
        public bool Present(int position) => texts[position] is not null;

        public ReadOnlySpan<byte> Text(int position, Span<byte> buffer)
        {
            // The short ones through the buffer, as a key held in two words comes.
            byte[] text = texts[position]!;
            if (text.Length > TextRanks.Buffer)
            {
                return text;
            }

            text.CopyTo(buffer);
            return buffer[..text.Length];
        }
    }
}
