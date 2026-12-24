// The first bytes of a row's key, which a merge compares its inputs' keys by. The oracle is the keys' bytes, compared whole:
// leads that differ give their order, and keys whose leads are the same share their first sixteen bytes, zeros past their end.
using System;
using System.Linq;
using Vorticity.RowEncoding;
using Xunit;

namespace Vorticity.Tests.RowEncoding;

public sealed class KeyLeadTests
{
    /// <summary>Keys of every length up to twenty bytes, of few values, so that many share their first bytes and their zeros.</summary>
    [Fact]
    public void LeadsThatDifferOrderKeysAsTheirBytesDo()
    {
        Random random = new Random(29);
        byte[][] keys = [.. Enumerable.Range(0, 400).Select(i =>
        {
            byte[] key = new byte[i % 21];
            for (int b = 0; b < key.Length; b++)
            {
                key[b] = random.Next(8) == 0 ? (byte)random.Next(256) : (byte)0;
            }

            return key;
        })];

        int told = 0;
        foreach (byte[] left in keys)
        {
            foreach (byte[] right in keys)
            {
                KeyLead l = KeyLead.Of(left);
                KeyLead r = KeyLead.Of(right);
                int order = KeyLead.Compare(in l, in r);
                if (order != 0)
                {
                    told++;
                    Assert.Equal(Math.Sign(left.AsSpan().SequenceCompareTo(right)), order);
                }
                else
                {
                    Assert.Equal(Padded(left), Padded(right));
                }
            }
        }

        Assert.True(told > keys.Length * keys.Length / 2, $"{told} pairs told apart");

        static byte[] Padded(byte[] key) => [.. key.Take(16), .. new byte[Math.Max(0, 16 - key.Length)]];
    }

    /// <summary>A key read among others is read as the same key alone: the bytes of the keys after it say nothing of it.</summary>
    [Fact]
    public void AKeyAmongOthersLeadsAsItDoesAlone()
    {
        Random random = new Random(31);
        byte[] bytes = new byte[64];
        random.NextBytes(bytes);
        for (int at = 0; at <= bytes.Length; at++)
        {
            for (int size = 0; size <= Math.Min(20, bytes.Length - at); size++)
            {
                Assert.Equal(KeyLead.Of(bytes.AsSpan(at, size)), KeyLead.Of(bytes, at, size));
            }
        }
    }
}
