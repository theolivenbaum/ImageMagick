using MagickSharp.Coders.Lossy;
using Xunit;

namespace MagickSharp.Tests;

public class LzmaTests
{
    /// <summary>Our streams through our decoder. That liblzma reads them too is checked by the TIFF cases.</summary>
    [Theory]
    [InlineData(1, 256, 1)]
    [InlineData(2, 2, 7)]
    [InlineData(5, 3, 7)]
    [InlineData(70_000, 256, 7)]
    [InlineData(300_000, 5, 0)]
    [InlineData(300_000, 17, 9)]
    [InlineData(5_000_000, 1, 7)]
    [InlineData(2_500_000, 200, 1)]
    public void RoundTrip(int length, int symbols, int level)
    {
        Random random = new(length + symbols);
        byte[] data = new byte[length], decoded = new byte[length], packed = new byte[LzmaEncoder.MaxBytes(length)];
        // Some of everything: noise that cannot be compressed, repetitions of earlier parts and runs.
        for (int i = 0; i < length;)
        {
            int n = Math.Min(random.Next(1, 3000), length - i), from = random.Next(i + 1), kind = random.Next(4);
            int start = i;
            for (; i < start + n; i++)
                data[i] = kind switch { 0 => (byte)random.Next(256), 1 when from < start => data[i - (start - from)], 2 => 2, _ => (byte)random.Next(symbols) };
        }
        int used = LzmaEncoder.Encode(data, packed, level, 3);
        Assert.True(LzmaDecoder.Decode(packed.AsSpan(0, used), decoded));
        Assert.True(data.AsSpan().SequenceEqual(decoded));

        // A shorter target gets the start; a cut stream is an error.
        byte[] part = new byte[length / 2 + 1];
        Assert.True(LzmaDecoder.Decode(packed.AsSpan(0, used), part));
        Assert.True(data.AsSpan(0, part.Length).SequenceEqual(part));
        if (length > 10) Assert.False(LzmaDecoder.Decode(packed.AsSpan(0, 30), decoded));
    }
}
