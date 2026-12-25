using System.Buffers;
using System.Buffers.Binary;

namespace MagickSharp.Coders.Formats;

/// <summary>IPLab image sequence (coders/ipl.c): one plane after the other, all images of one size.</summary>
internal sealed class IplCoder : IImageCoder
{
    private const int HeaderSize = 44;

    public IReadOnlyList<string> Formats { get; } = ["IPL"];
    public bool CanWrite => true;
    /// <remarks>The original looks for "data" at the start of a file, where no file that it can read has it.</remarks>
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ReadOnlySpan<byte> h = data.Span;
        if (h.Length < HeaderSize || !Is(h, "iiii"u8) && !Is(h, "mmmm"u8) || !Is(h[12..], "data"u8)) throw CoderSupport.Corrupt("improper image header");
        bool big = Is(h, "mmmm"u8);
        uint U32(ReadOnlySpan<byte> h, int at) => big ? BinaryPrimitives.ReadUInt32BigEndian(h[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(h[at..]);
        uint width = U32(h, 20), height = U32(h, 24), colors = U32(h, 28), slices = U32(h, 32), times = U32(h, 36), type = U32(h, 40);
        int depth = type switch { 0 or 5 => 8, 3 or 4 => 32, 10 => 64, _ => 16 }, planes = colors == 1 ? 1 : 3;
        data = data[(HeaderSize)..];
        UInt128 count = Math.Max((ulong)slices * times, 1), frame = (UInt128)width * height * (ulong)(depth / 8 * planes);
        if (width == 0 || height == 0) throw CoderSupport.Corrupt("improper image header");
        if (frame * count > (ulong)data.Length) throw CoderSupport.Truncated();
        using Frames frames = new();
        int row = CoderSupport.Size((long)width * depth / 8), plane = CoderSupport.Size((long)row * height);
        SamplePacker packer = new(depth, SamplePacking.Stream, big);
        for (ulong i = 0; i < count; i++, data = data[(planes * plane)..])
        {
            Image image = frames.Add(CoderSupport.NewImage(width, height, colors == 3 ? Colorspace.sRGB : Colorspace.Gray, false, data.Length, 1));
            image.Attributes.Depth = depth;
            image.Attributes.ResolutionX = image.Attributes.ResolutionY = 1;
            ReadOnlyMemory<byte> source = data;
            RowParallel.ForRange(image.Height, 2L * image.Stride, (from, to) =>
            {
                float[] rented = ArrayPool<float>.Shared.Rent(3 * image.Width);
                int width = image.Width;
                for (int y = from; y < to; y++)
                {
                    // In a gray image the last of the three planes wins.
                    for (int c = colors == 3 || planes == 1 ? 0 : 2; c < planes; c++)
                    {
                        ReadOnlySpan<byte> s = source.Span.Slice(c * plane + y * row, row);
                        Span<float> samples = colors == 3 ? rented.AsSpan(c * width, width) : image.MutableRow(y);
                        if (type == 4) SampleConversion.FromSingle(s, samples, big);
                        else if (type != 10) packer.Unpack(s, samples);
                        else for (int x = 0; x < samples.Length; x++, s = s[8..])
                            samples[x] = Quantum.FromDouble((big ? BinaryPrimitives.ReadDoubleBigEndian(s) : BinaryPrimitives.ReadDoubleLittleEndian(s)) * Quantum.Range);
                    }
                    if (colors == 3) Planes.Interleave(rented.AsSpan(0, 3 * width), image.MutableRow(y));
                }
                ArrayPool<float>.Shared.Return(rented);
            });
        }
        return frames.Take();

        static bool Is(ReadOnlySpan<byte> s, ReadOnlySpan<byte> name) => System.Text.Ascii.EqualsIgnoreCase(s[..4], name);
    }

    /// <remarks>
    /// Samples are always integers. The original writes floats when the image has values between them, but without saying so
    /// in a way that it understands itself.
    /// </remarks>
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        int width = images[0].Width, height = images[0].Height, depth = images[0].Attributes.Depth switch { <= 8 => 8, <= 16 => 16, _ => 32 };
        bool big = FormatSupport.IsBigEndian(settings);
        long size = 28 + (long)depth / 8 * width * height * 3 * images.Count;
        void U32(long v) { if (big) output.WriteU32BE((uint)v); else output.WriteU32LE((uint)v); }
        output.Write(big ? "mmmm"u8 : "iiii"u8);
        U32(4);
        output.Write("100fdata"u8);
        foreach (long v in (ReadOnlySpan<long>)[size, width, height, 3, images.Count, 1, depth switch { 8 => 0, 16 => 1, _ => 3 }]) U32(v);
        int row = CoderSupport.Size((long)width * depth / 8), plane = CoderSupport.Size((long)row * height);
        SamplePacker packer = new(depth, SamplePacking.Stream, big);
        foreach (Image source in images)
        {
            if (source.Width != width || source.Height != height) throw new MagickException("images are not the same size");
            using Image image = CoderSupport.ToRgbCompatible(source);
            for (int c = 0; c < 3; c++)
            {
                Memory<byte> target = output.GetMemory(plane)[..plane];
                RowParallel.ForRange(height, 2L * image.Stride, (from, to) =>
                {
                    float[] rented = ArrayPool<float>.Shared.Rent(width);
                    Span<float> samples = rented.AsSpan(0, width);
                    for (int y = from; y < to; y++)
                    {
                        Planes.Extract(image.Row(y), samples, Math.Min(c, image.ColorChannels - 1), image.Channels);
                        packer.Pack(samples, target.Span.Slice(y * row, row));
                    }
                    ArrayPool<float>.Shared.Return(rented);
                });
                output.Advance(plane);
            }
        }
        output.Write("fini"u8);
        U32(0);
    }
}
