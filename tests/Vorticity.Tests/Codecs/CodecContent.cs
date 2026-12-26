using System;
using System.Text;

namespace Vorticity.Tests.Codecs;

/// <summary>What the codecs' tests compress: runs, words met again and noise, in an order each seed makes its own.</summary>
internal static class CodecContent
{
    private static readonly byte[][] Words =
        [.. Array.ConvertAll(["GET /index.html", "HTTP/1.1", " 200 ", "application/json", "\"timestamp\":", "error", "aaaaaaaaaaaaaaaaaaaaaaaa"], Encoding.UTF8.GetBytes)];

    /// <summary><paramref name="length"/> bytes of content, the same for the same <paramref name="seed"/>.</summary>
    internal static byte[] Of(int length, int seed)
    {
        Random random = new Random(seed);
        byte[] content = new byte[length];
        int at = 0;
        while (at < length)
        {
            Span<byte> rest = content.AsSpan(at);
            int more;
            switch (random.Next(4))
            {
                case 0:
                    more = Math.Min(random.Next(1, 40), rest.Length);
                    random.NextBytes(rest[..more]);
                    break;
                case 1:
                    more = Math.Min(random.Next(1, 700), rest.Length);
                    rest[..more].Fill((byte)random.Next(256));
                    break;
                default:
                    byte[] word = Words[random.Next(Words.Length)];
                    more = Math.Min(word.Length, rest.Length);
                    word.AsSpan(0, more).CopyTo(rest);
                    break;
            }

            at += more;
        }

        return content;
    }
}
