using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>FilmLight FL32 (coders/fl32.c): little-endian floats. More than four channels are RGB and meta channels.</summary>
internal sealed class Fl32Coder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["FL32"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith("FL32"u8);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        if (!r.Take(4).SequenceEqual("FL32"u8)) throw CoderSupport.Corrupt("improper image header");
        uint height = r.U32LE(), width = r.U32LE(), channels = r.U32LE();
        if (channels is 0 or > 3 + Image.MaxMetaChannels) throw CoderSupport.Corrupt("improper image header");
        if ((UInt128)width * height * (4 * channels) > (ulong)r.Remaining) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, channels <= 2 ? Colorspace.Gray : Colorspace.sRGB, channels is 2 or 4, data.Length, 1);
        image.Attributes.Depth = 32;
        image.Attributes.Endian = "LSB";
        QuantumFormat f = new(settings, 32, false, true);
        if (channels > 4) image.SetMetaChannels((int)channels - 3);
        ReadOnlyMemory<byte> source = data[r.Position..];
        int row = CoderSupport.Size(4L * width * channels), n = (int)channels;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            float[] rented = ArrayPool<float>.Shared.Rent(image.Width * n);
            Span<float> samples = rented.AsSpan(0, image.Width * n);
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = source.Span.Slice(y * row, row);
                Span<float> t = image.MutableRow(y);
                if (n <= 4)
                {
                    f.Unpack(s, t);
                    if (n <= 2 && f.IsMinWhite) QuantumFormat.Invert(t, n);
                    continue;
                }
                f.Unpack(s, samples);
                for (int i = 0; t.Length >= 3; i += n, t = t[3..]) samples.Slice(i, 3).CopyTo(t);
                for (int m = 0; m < n - 3; m++)
                {
                    Span<float> plane = image.MutableMetaRow(m, y);
                    for (int x = 0, i = 3 + m; x < plane.Length; x++, i += n) plane[x] = samples[i];
                }
            }
            ArrayPool<float>.Shared.Return(rented);
        });
        image.Attributes.Type = channels > 4 ? ImageType.ColorSeparation : channels <= 2 ? ImageType.Grayscale : ImageType.TrueColor;
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        // The number of channels, meta channels included, picks the layout; the meta channels themselves are lost.
        int counted = image.Channels + Enumerable.Range(0, image.MetaChannels).Count(image.UpdatesMeta), n = image.Channels, colors = image.ColorChannels;
        int channels = counted switch { 1 => 1, 2 => image.HasAlpha ? 2 : 1, 4 => image.HasAlpha ? 4 : 3, _ => 3 };
        output.Write("FL32"u8);
        foreach (int v in (ReadOnlySpan<int>)[image.Height, image.Width, channels]) output.WriteU32LE((uint)v);
        int row = CoderSupport.Size(4L * image.Width * channels), total = CoderSupport.Size((long)row * image.Height);
        Memory<byte> target = output.GetMemory(total)[..total];
        QuantumFormat f = new(settings, 32, false, true);
        bool isInverted = channels <= 2 && f.IsMinWhite;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            float[] rented = ArrayPool<float>.Shared.Rent(image.Width * channels);
            Span<float> samples = rented.AsSpan(0, image.Width * channels);
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<float> s = image.Row(y);
                if (channels != n || isInverted)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        int k = c == 3 || channels == 2 && c == 1 ? image.AlphaIndex : Math.Min(c, colors - 1);
                        for (int i = c; i < samples.Length; i += channels, k += n) samples[i] = s[k];
                    }
                    if (isInverted) QuantumFormat.Invert(samples, channels);
                    s = samples;
                }
                f.Pack(s, target.Span.Slice(y * row, row));
            }
            ArrayPool<float>.Shared.Return(rented);
        });
        output.Advance(total);
    }
}
