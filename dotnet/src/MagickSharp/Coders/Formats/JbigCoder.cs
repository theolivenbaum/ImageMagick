using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>JBIG1 (coders/jbig.c); the compression itself is in <see cref="JbigCodec"/>.</summary>
internal sealed class JbigCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["JBIG", "JBG", "BIE"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using JbigBitmap bitmap = JbigCodec.Decode(data.Span);
        Image image = CoderSupport.NewImage(bitmap.Width, bitmap.Height, Colorspace.sRGB, false, data.Length, 1 << 24);
        FormatSupport.SetColormap(image, FormatSupport.GrayRamp(2));
        ImageAttributes a = image.Attributes;
        a.Depth = 8;
        a.Compression = "JBIG2";
        (a.ResolutionX, a.ResolutionY) = (300, 300);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = bitmap.Row(y);
                Span<float> t = image.MutableRow(y);
                for (int x = 0; x < s.Length && t.Length >= 3; x++, t = t[3..]) (t[0], t[1], t[2]) = s[x] != 0 ? (0, 0, 0) : (Quantum.Range, Quantum.Range, Quantum.Range);
            }
        });
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = FormatSupport.ToBilevel(images[0], settings);
        using JbigBitmap bitmap = new(image.Width, image.Height);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            float[] luma = ArrayPool<float>.Shared.Rent(image.Width);
            for (int y = from; y < to; y++)
            {
                SampleConversion.SelectChannels(image, y, luma.AsSpan(0, image.Width), SampleLayout.Gray);
                Span<byte> t = bitmap.Row(y);
                for (int x = 0; x < t.Length; x++) t[x] = luma[x] < Quantum.Range / 2 ? (byte)1 : (byte)0;
            }
            ArrayPool<float>.Shared.Return(luma);
        });
        JbigCodec.Encode(bitmap, Layers(image, settings), output);
    }

    /// <summary>-scene sets the number of layers above the first; otherwise the first is to fit into 640x480 or the -density.</summary>
    private static int Layers(Image image, MagickSettings settings)
    {
        if (settings.Option("scene") is { } scene && FormatSupport.Integer(scene) is > 0 and var count) return (int)Math.Min(count, 30);
        (double width, double height) = (640, 480);
        if (settings.Option("density") is { } density)
        {
            GeometryFlags flags = Geometry.Parse(density, out GeometryInfo g);
            (width, height) = (g.Rho, (flags & GeometryFlags.Sigma) != 0 ? g.Sigma : g.Rho);
        }
        if (image.Attributes.Units == ResolutionUnits.PixelsPerCentimeter) (width, height) = ((100 * 2.54 * width + 0.5) / 100, (100 * 2.54 * height + 0.5) / 100);
        int layers = 0;
        while (layers < 6 && (JbigCodec.Halve(image.Width, layers) > (long)width || JbigCodec.Halve(image.Height, layers) > (long)height)) layers++;
        return layers;
    }
}
