using Xunit;
using MagickSharp.Harness;
using MagickSharp.Coders;

namespace MagickSharp.Tests;

public class ExrTests
{
    /// <summary>
    /// The original writes DWA but its decoder refuses it ("not yet implemented in C"). We read it: the expected pixels come from
    /// the C++ library (make-exr.cpp).
    /// </summary>
    [Theory, InlineData("mixed-dwaa"), InlineData("mixed-dwab"), InlineData("luma-dwaa"), InlineData("rgba-dwaa")]
    public void DwaDecodesLikeTheLibrary(string name)
    {
        using Image actual = Read(name), expected = Read(name + "-decoded");
        Assert.True(actual.Pixels.SequenceEqual(expected.Pixels));
        Assert.Equal(expected.MetaChannels, actual.MetaChannels);
        for (int i = 0; i < expected.MetaChannels; i++) Assert.True(actual.MetaPixels(i).SequenceEqual(expected.MetaPixels(i)));

        static Image Read(string name)
            => Assert.Single(ImageFile.Find("EXR")!.Read(File.ReadAllBytes(Path.Combine(Paths.Repository, $"dotnet/tests/data/exr/{name}.exr")), "EXR", new()));
    }

    /// <summary>zlib and the runtime's inflater must agree on what the compressor writes, for all kinds of input.</summary>
    [Fact]
    public void DeflaterRoundTrip()
    {
        Random random = new(5);
        foreach (int size in (int[])[0, 1, 2, 3, 5, 262, 32768, 65275, 65536, 200_000])
            for (int level = 4; level <= 9; level++)
                for (int kind = 0; kind < 4; kind++)
                {
                    byte[] data = new byte[size];
                    if (kind == 1) random.NextBytes(data);
                    else if (kind > 1) for (int i = 0; i < size; i++) data[i] = (byte)(kind == 2 ? random.Next(3) : i < 40000 ? random.Next(256) : data[i - 32506 + (i >> 14)]);
                    using PooledBufferWriter w = new();
                    Deflater.Compress(data, level, w);
                    byte[] back = new byte[size + 1];
                    Assert.True(System.IO.Compression.ZLibDecoder.TryDecompress(w.WrittenSpan, back, out int written) && written == size && back.AsSpan(0, size).SequenceEqual(data), $"{size} {level} {kind}");
                }
    }
}
