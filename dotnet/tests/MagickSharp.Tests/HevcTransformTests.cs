using MagickSharp.Coders.Hevc;
using Xunit;

namespace MagickSharp.Tests;

/// <summary>The vectorised transforms against the sums in H.265 clause 8.6.4.2, also far outside of what encoders write.</summary>
public class HevcTransformTests
{
    private static int Factor(int size, int row, int column, bool sine)
    {
        if (sine) return new[] { 29, 55, 74, 84, 74, 74, 0, -74, 84, -29, -74, 55, 55, -84, 74, -29 }[row * 4 + column];
        // The right half of the matrix mirrors the left one.
        int k = 32 / size * row, half = size / 2;
        int value = HevcTables.Transform32[k * 16 + (column < half ? column : size - 1 - column)];
        return column >= half && (row & 1) != 0 ? -value : value;
    }

    private static short[] Reference(short[] c, int size, bool sine, int depth)
    {
        int[] g = new int[size * size];
        short[] r = new short[size * size];
        int shift = 20 - depth;
        for (int x = 0; x < size; x++)
            for (int y = 0; y < size; y++)
            {
                long sum = 0;
                for (int k = 0; k < size; k++) sum += (long)Factor(size, k, y, sine) * c[k * size + x];
                g[y * size + x] = (int)Math.Clamp(sum + 64 >> 7, short.MinValue, short.MaxValue);
            }
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                long sum = 0;
                for (int k = 0; k < size; k++) sum += (long)Factor(size, k, x, sine) * g[y * size + k];
                r[y * size + x] = (short)Math.Clamp(sum + (1 << shift - 1) >> shift, short.MinValue, short.MaxValue);
            }
        return r;
    }

    [Theory]
    [InlineData(2, false), InlineData(2, true), InlineData(3, false), InlineData(4, false), InlineData(5, false)]
    public void InverseIsThatOfTheStandard(int log2, bool sine)
    {
        int size = 1 << log2;
        Random random = new(log2);
        for (int round = 0; round < 400; round++)
        {
            int depth = 8 + random.Next(5), lastX = random.Next(size), lastY = random.Next(size), limit = 1 << random.Next(1, 16);
            short[] c = new short[size * size];
            for (int y = 0; y <= lastY; y++)
                for (int x = 0; x <= lastX; x++)
                    c[y * size + x] = (short)(round % 3 == 0 ? random.Next(2) == 0 ? limit - 1 : -limit : random.Next(-limit, limit));
            short[] r = new short[size * size];
            InverseTransform.Run(c, log2, lastX, lastY, sine, depth, r);
            Assert.Equal(Reference(c, size, sine, depth), r);
        }
    }

    [Theory]
    [InlineData(2, false), InlineData(2, true), InlineData(3, false), InlineData(4, false), InlineData(5, false)]
    public void ForwardAndInverseGiveTheBlockBack(int log2, bool sine)
    {
        int size = 1 << log2;
        Random random = new(log2);
        for (int round = 0; round < 50; round++)
        {
            int depth = 8 + 2 * random.Next(3), limit = 1 << random.Next(1, depth + 1);
            short[] r = new short[size * size], c = new short[size * size], back = new short[size * size];
            for (int i = 0; i < r.Length; i++) r[i] = (short)(round % 5 == 0 ? limit - 1 : random.Next(-limit + 1, limit));
            ForwardTransform.Run(r, log2, sine, depth, c, new short[size * size]);
            InverseTransform.Run(c, log2, size - 1, size - 1, sine, depth, back);
            // The matrices are only nearly orthogonal, and for long transforms 16 bits do not hold all of a sample of 12 bits.
            for (int i = 0; i < r.Length; i++) Assert.InRange(Math.Abs(back[i] - r[i]), 0, 8 + limit / 80);
        }
    }
}
