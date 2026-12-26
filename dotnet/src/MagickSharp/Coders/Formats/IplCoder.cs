using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Coders.Lossy;

namespace MagickSharp.Coders.Formats;

/// <summary>IPLab image sequence (coders/ipl.c): one plane after the other, all images of one size.</summary>
internal sealed class IplCoder : IImageCoder
{
    private const int HeaderSize = 44;

    public IReadOnlyList<string> Formats { get; } = ["IPL"];
    public bool CanWrite => true;
    public bool CopiesData => true;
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
    /// Samples are floating-point when the first image has values that are not whole or out of range, or with
    /// "-define quantum:format". Of the types in the header the original then means others than when it reads.
    /// </remarks>
    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        Image first = images[0];
        int width = first.Width, height = first.Height, stored = first.Attributes.Depth, depth = Math.Clamp(stored, 1, 64);
        bool big = FormatSupport.IsBigEndian(settings);
        // The samples follow the byte order of the image, which can be unset; that is the same as the most significant byte first.
        bool bigSamples = settings.Option("endian") is not null ? big : first.Attributes.Endian != "LSB";
        string? asked = settings.Option("quantum:format");
        bool real = asked is null || asked.Equals("undefined", StringComparison.OrdinalIgnoreCase) ? IsHighDynamicRange(first) : asked.Equals("floating-point", StringComparison.OrdinalIgnoreCase);
        bool signed = asked is not null && asked.Equals("signed", StringComparison.OrdinalIgnoreCase);
        if (real && asked is not null) depth = depth switch { > 32 => 64, > 24 => 32, > 16 => 24, _ => 16 };
        int type = depth switch { 8 => 0, 16 => signed ? 2 : 1, 32 => real ? 3 : 4, 64 => 10, _ => 2 };
        uint size = (uint)(28 + (long)(stored / 8) * width * height * 3 * images.Count);
        void U32(long v) { if (big) output.WriteU32BE((uint)v); else output.WriteU32LE((uint)v); }
        output.Write(big ? "mmmm"u8 : "iiii"u8);
        U32(4);
        output.Write("100fdata"u8);
        foreach (long v in (ReadOnlySpan<long>)[size, width, height, 3, images.Count, 1, type]) U32(v);
        foreach (Image source in images)
        {
            int columns = source.Width, row = CoderSupport.Size((long)columns * depth / 8), full = CoderSupport.Size(((long)columns * depth + 7) / 8), plane = CoderSupport.Size((long)row * height);
            using Image image = CoderSupport.ToRgbCompatible(source);
            for (int c = 0; c < 3; c++)
            {
                Memory<byte> target = output.GetMemory(plane)[..plane];
                RowParallel.ForRange(height, 2L * image.Stride, (from, to) =>
                {
                    float[] rented = ArrayPool<float>.Shared.Rent(columns);
                    byte[]? whole = full == row ? null : ArrayPool<byte>.Shared.Rent(full);
                    Span<float> samples = rented.AsSpan(0, columns);
                    for (int y = from; y < to; y++)
                    {
                        // All images get the height of the first.
                        Planes.Extract(image.Row(Math.Min(y, image.Height - 1)), samples, Math.Min(c, image.ColorChannels - 1), image.Channels);
                        Span<byte> t = target.Span.Slice(y * row, row);
                        if (whole is null) Pack(samples, t, depth, real, bigSamples);
                        else
                        {
                            // The last byte, which is not full, is missing.
                            Pack(samples, whole.AsSpan(0, full), depth, real, bigSamples);
                            whole.AsSpan(0, row).CopyTo(t);
                        }
                    }
                    if (whole is not null) ArrayPool<byte>.Shared.Return(whole);
                    ArrayPool<float>.Shared.Return(rented);
                });
                output.Advance(plane);
            }
        }
        output.Write("fini"u8);
        U32(0);
    }

    private static void Pack(ReadOnlySpan<float> s, Span<byte> t, int depth, bool real, bool big)
    {
        switch (depth)
        {
            case 24: TiffSamples.FromQuanta(s, t, 24, real, real ? big : false); return;
            case 64 when !real:
                for (int i = 0; i < s.Length; i++)
                {
                    double v = 281479271743489.0 * s[i];
                    ulong u = !(v > 0) ? 0 : v >= 18446744073709551615.0 ? ulong.MaxValue : (ulong)(v + 0.5);
                    if (big) BinaryPrimitives.WriteUInt64BigEndian(t[(8 * i)..], u); else BinaryPrimitives.WriteUInt64LittleEndian(t[(8 * i)..], u);
                }
                return;
            case <= 32 or 64: TiffSamples.FromQuanta(s, t, depth, real, big); return;
        }
        // One stream of bits, the highest first.
        UInt128 bits = 0;
        ulong range = (1UL << depth) - 1;
        int have = 0, at = 0;
        foreach (float q in s)
        {
            double v = (double)range * q / Quantum.Range + 0.5;
            ulong u = !(q > 0) ? 0 : q >= Quantum.Range || v >= range ? range : (ulong)v;
            bits = bits << depth | u;
            for (have += depth; have >= 8;) t[at++] = (byte)(bits >> (have -= 8));
        }
        if (have > 0) t[at] = (byte)(bits << (8 - have));
    }

    private static bool IsHighDynamicRange(Image image)
    {
        int found = 0;
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to && Volatile.Read(ref found) == 0; y++)
                if (!SampleConversion.AreIntegers(image.Row(y))) Volatile.Write(ref found, 1);
        });
        return found != 0;
    }
}
