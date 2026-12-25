using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>FilmLight FL32 (coders/fl32.c): little-endian floats. Channels beyond the fourth are ignored.</summary>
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
        if (channels is 0 or >= 128) throw CoderSupport.Corrupt("improper image header");
        if ((UInt128)width * height * (4 * channels) > (ulong)r.Remaining) throw CoderSupport.Truncated();
        Image image = CoderSupport.NewImage(width, height, channels <= 2 ? Colorspace.Gray : Colorspace.sRGB, channels is 2 or 4, data.Length, 1);
        image.Attributes.Depth = 32;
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
                if (n <= 4) { SampleConversion.FromSingle(s, t, bigEndian: false); continue; }
                SampleConversion.FromSingle(s, samples, bigEndian: false);
                for (int i = 0; t.Length >= 3; i += n, t = t[3..]) samples.Slice(i, 3).CopyTo(t);
            }
            ArrayPool<float>.Shared.Return(rented);
        });
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = CoderSupport.ToRgbCompatible(images[0]);
        output.Write("FL32"u8);
        foreach (int v in (ReadOnlySpan<int>)[image.Height, image.Width, image.Channels]) output.WriteU32LE((uint)v);
        int row = CoderSupport.Size(4L * image.Stride), total = CoderSupport.Size((long)row * image.Height);
        Memory<byte> target = output.GetMemory(total)[..total];
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++) SampleConversion.ToSingle(image.Row(y), target.Span.Slice(y * row, row), bigEndian: false);
        });
        output.Advance(total);
    }
}
