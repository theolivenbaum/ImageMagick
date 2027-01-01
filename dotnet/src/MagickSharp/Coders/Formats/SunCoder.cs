using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>SUN rasterfile (coders/sun.c).</summary>
internal sealed class SunCoder : IImageCoder
{
    private const uint Magic = 0x59a66a95;
    private const int Standard = 1, Encoded = 2, RgbOrder = 3;

    public IReadOnlyList<string> Formats { get; } = ["SUN", "RAS", "IM1", "IM8", "IM24"];
    public bool TrustsExtension(string format, ReadOnlySpan<byte> header) => format == "RAS";
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => header.StartsWith((ReadOnlySpan<byte>)[0x59, 0xa6, 0x6a, 0x95]);

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        do
        {
            ReadOnlySpan<byte> h = data.Span;
            if (h.Length < 32 || U32(h, 0) != Magic) throw CoderSupport.Corrupt("improper image header");
            uint width = U32(h, 4), height = U32(h, 8), depth = U32(h, 12), length = U32(h, 16), type = U32(h, 20), mapType = U32(h, 24), mapLength = U32(h, 28);
            if (mapLength > data.Length - 32) throw CoderSupport.Truncated();
            if (type is not (Standard or Encoded or RgbOrder) || depth is not (1 or 8 or 24 or 32) || mapType > 2 || mapType == 0 && mapLength != 0
                || width == 0 || height == 0 || length == 0) throw CoderSupport.Corrupt("improper image header");
            ReadOnlySpan<byte> map = h.Slice(32, (int)mapLength);
            data = data[(32 + (int)mapLength)..];
            if (type != Encoded && (length > data.Length || (ulong)width * height * depth > 8UL * length)) throw CoderSupport.Truncated();
            // More than the rows with a byte of padding each is an error, too.
            if (type != Encoded && length > (((ulong)width * depth + (depth == 1 ? 15u : 7)) / 8 + 1) * height) throw CoderSupport.Corrupt("improper image header");
            ReadOnlyMemory<byte> source = data[..(int)Math.Min(length, (uint)data.Length)];
            data = data[source.Length..];
            Image image = frames.Add(CoderSupport.NewImage(width, height, Colorspace.sRGB, depth == 32, source.Length, 1024, clear: true));
            image.Attributes.Depth = depth <= 8 ? (int)depth : 16;
            PaletteReader? palette = null;
            if (depth <= 8)
            {
                int colors = mapType switch { 0 => 1 << (int)depth, 1 => (int)mapLength / 3, _ => (int)mapLength };
                if (colors is 0 or > 65536) throw CoderSupport.Corrupt("improper image header");
                PixelColor[] entries = FormatSupport.GrayRamp(colors);
                if (mapType == 1) for (int i = 0; i < colors; i++) entries[i] = PixelColor.FromBytes(map[i], map[colors + i], map[2 * colors + i]);
                palette = FormatSupport.SetColormap(image, entries);
            }
            int row = CoderSupport.Size((((long)width * depth + 15) / 16) * 2), total = CoderSupport.Size((long)row * height);
            byte[] pixels = Zlib.Pool.Rent(total);
            try
            {
                Span<byte> p = pixels.AsSpan(0, total);
                if (type != Encoded)
                {
                    int n = Math.Min(source.Length, total);
                    source.Span[..n].CopyTo(p);
                    p[n..].Clear();
                }
                else if (Decode(source.Span, p) < Math.Min(total, ((long)width * depth + (depth == 1 ? 15 : 7)) / 8 * height))
                    throw CoderSupport.Corrupt("unable to read image data");
                palette?.KeepIndices(image);
                Store(image, pixels, row, (int)depth, type == RgbOrder, palette);
                palette?.AttachIndices(image);
                palette?.Report(settings);
            }
            finally { Zlib.Pool.Return(pixels); }
        } while (data.Length >= 4 && U32(data.Span, 0) == Magic);
        return frames.Take();
    }

    private static uint U32(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt32BigEndian(s[at..]);

    private static int Decode(ReadOnlySpan<byte> s, Span<byte> t)
    {
        int o = 0, i = 0;
        while (i < s.Length && o < t.Length)
        {
            byte b = s[i++];
            if (b != 128)
            {
                t[o++] = b;
                continue;
            }
            if (i >= s.Length) break;
            int n = s[i++];
            if (n > 0)
            {
                if (i >= s.Length) break;
                b = s[i++];
            }
            n = Math.Min(n + 1, t.Length - o);
            t.Slice(o, n).Fill(b);
            o += n;
        }
        t[o..].Clear();
        return o;
    }

    private static void Store(Image image, byte[] pixels, int row, int depth, bool rgb, PaletteReader? palette)
        => RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            byte[] scratch = Zlib.Pool.Rent(image.Width * 4);
            for (int y = from; y < to; y++)
            {
                ReadOnlySpan<byte> s = pixels.AsSpan(y * row, row);
                if (depth == 1)
                {
                    // Set bits are black: index 0.
                    Span<byte> bits = scratch.AsSpan(0, row);
                    for (int i = 0; i < bits.Length; i++) bits[i] = (byte)~s[i];
                    palette!.Expand(bits, 1, image, y);
                }
                else if (depth == 8) palette!.Expand(s, 8, image, y);
                else if (depth == 24) SampleConversion.UnpackRow(s[..(3 * image.Width)], rgb ? SampleLayout.Rgb : SampleLayout.Bgr, SampleFormat.UInt8, image, y);
                else
                {
                    // Alpha comes first.
                    Span<byte> t = scratch.AsSpan(0, 4 * image.Width);
                    for (int i = 0; i < t.Length; i += 4) (t[i], t[i + 1], t[i + 2], t[i + 3]) = (s[i + 1], s[i + 2], s[i + 3], s[i]);
                    SampleConversion.UnpackRow(t, rgb ? SampleLayout.Rgba : SampleLayout.Bgra, SampleFormat.UInt8, image, y);
                }
            }
            Zlib.Pool.Return(scratch);
        });

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        foreach (Image source in images)
        {
            Image image = CoderSupport.ToRgbCompatible(source);
            using IndexedImage? indexed = image.HasAlpha ? null : IndexedImage.ForWriter(image);
            bool bilevel = indexed is not null && ImageTypes.IdentifyMonochrome(image);
            long pixels = (long)image.Width * image.Height, length;
            int depth, row, colors = 0;
            if (indexed is null)
            {
                depth = image.HasAlpha ? 32 : 24;
                length = pixels * depth / 8;
                if ((length & 1) != 0) length += image.Height;
                row = (image.Width * depth / 8 + 1) & ~1;
            }
            else
            {
                (depth, row) = bilevel ? (1, (image.Width + 15) / 16 * 2) : (8, (image.Width + 1) & ~1);
                length = (long)row * image.Height;
                if (!bilevel) colors = indexed.Count;
            }
            foreach (uint v in (ReadOnlySpan<uint>)[Magic, (uint)image.Width, (uint)image.Height, (uint)depth, (uint)length, indexed is null ? (uint)RgbOrder : Standard,
                colors > 0 ? 1u : 0, 3 * (uint)colors]) output.WriteU32BE(v);
            if (bilevel) FormatSupport.WriteBilevel(image, output, row, dark: true, lsbFirst: false);
            else if (indexed is not null)
            {
                for (int shift = 0; shift < 24; shift += 8) foreach (uint c in indexed.Colors) output.WriteByte((byte)(c >> shift));
                for (int y = 0; y < image.Height; y++)
                {
                    Span<byte> t = output.GetSpan(row)[..row];
                    indexed.PackRow(y, image.Width, 8, t);
                    output.Advance(row);
                }
            }
            else if (!image.HasAlpha) CoderSupport.PackRows(image, output, row, SampleLayout.Rgb, SampleFormat.UInt8);
            else AlphaFirst(image, output);
            if (!ReferenceEquals(image, source)) image.Dispose();
        }
    }

    /// <summary>Writes A, R, G, B bytes.</summary>
    internal static void AlphaFirst(Image image, IBufferWriter<byte> output)
    {
        int row = image.Width * 4, total = CoderSupport.Size((long)row * image.Height);
        Memory<byte> target = output.GetMemory(total)[..total];
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<byte> t = target.Span.Slice(y * row, row);
                SampleConversion.PackRow(image, y, t, SampleLayout.Rgba, SampleFormat.UInt8);
                for (; t.Length >= 4; t = t[4..]) BinaryPrimitives.WriteUInt32LittleEndian(t, uint.RotateLeft(BinaryPrimitives.ReadUInt32LittleEndian(t), 8));
            }
        });
        output.Advance(total);
    }
}
