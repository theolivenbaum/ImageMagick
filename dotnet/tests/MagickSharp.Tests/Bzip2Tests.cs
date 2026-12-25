using MagickSharp.Coders;
using MagickSharp.Coders.Bzip2;
using Xunit;

namespace MagickSharp.Tests;

public sealed class Bzip2Tests
{
    private static byte[] Text(Random random, int length, int alphabet, int period)
    {
        byte[] s = new byte[length];
        for (int i = 0; i < length; i++) s[i] = i < period ? (byte)random.Next(alphabet) : s[i - period];
        return s;
    }

    [Fact]
    public void RotationsAreSorted()
    {
        Random random = new(1);
        for (int round = 0; round < 3000; round++)
        {
            int n = random.Next(1, 60);
            byte[] s = Text(random, n, random.Next(1, 5), random.Next(1, 2 * n)), last = new byte[n];
            string[] rotations = [.. Enumerable.Range(0, n).Select(i => string.Concat(s[i..].Concat(s[..i]).Select(b => (char)b)))];
            string first = rotations[0];
            Array.Sort(rotations, StringComparer.Ordinal);
            int rank = SuffixSorter.Transform(s, last);
            Assert.True(rotations[rank] == first, $"rank {rank} of {Convert.ToHexString(s)}");
            Assert.Equal(string.Concat(rotations.Select(r => r[^1])), string.Concat(last.Select(b => (char)b)));
        }
    }

    [Theory]
    [InlineData(1, 1), InlineData(7, 300), InlineData(20000, 3), InlineData(250000, 3)]
    public void RoundTrip(int rowBytes, int rows)
    {
        Random random = new(rowBytes);
        foreach (int alphabet in (int[])[1, 2, 3, 16, 256])
            foreach (int period in (int[])[1, 2, 3, 100, int.MaxValue])
            {
                byte[] s = Text(random, rowBytes * rows, alphabet, period);
                using PooledBufferWriter packed = new(), unpacked = new();
                Bzip2Encoder.Compress(s, rowBytes, 1, packed);
                ByteReader r = new(packed.WrittenSpan);
                Bzip2Decoder.Decompress(ref r, s.Length, inPieces: true, unpacked);
                Assert.True(unpacked.WrittenSpan.SequenceEqual(s), $"{alphabet} symbols, period {period}");
                Assert.InRange(r.Remaining, 0, 15);
            }
    }
}
