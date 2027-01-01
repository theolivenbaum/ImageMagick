using System.Buffers;
using System.Buffers.Binary;
using MagickSharp.Operators;

namespace MagickSharp.Coders.Formats;

/// <summary>Khoros Visualization image (coders/viff.c): a 1024-byte header, a colormap, then planes.</summary>
internal sealed class ViffCoder : IImageCoder
{
    private const int HeaderSize = 1024, CommentSize = 512, Fields = 8 + CommentSize;
    private const uint Bit = 0, Byte = 1, Int16 = 2, Int32 = 4, Single = 5, MapDouble = 7, Double = 9;

    public IReadOnlyList<string> Formats { get; } = ["VIFF", "XV"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> h) => h.Length >= 2 && h[0] == 0xab && h[1] == 1;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        using Frames frames = new();
        do
        {
            ReadOnlySpan<byte> h = data.Span;
            if (h.Length < HeaderSize || h[0] != 0xab) throw CoderSupport.Corrupt("not a VIFF image");
            bool little = h[4] is 4 or 8;
            uint U32(ReadOnlySpan<byte> h, int field)
                => little ? BinaryPrimitives.ReadUInt32LittleEndian(h[(Fields + 4 * field)..]) : BinaryPrimitives.ReadUInt32BigEndian(h[(Fields + 4 * field)..]);
            uint width = U32(h, 0), height = U32(h, 1), bits = U32(h, 5), location = U32(h, 7), images = U32(h, 9), bands = U32(h, 10), type = U32(h, 11),
                scheme = U32(h, 12), mapping = U32(h, 13), mapType = U32(h, 14), mapRows = U32(h, 15), mapColumns = U32(h, 16), model = U32(h, 20);
            if (bands is < 1 or > 4 || type is not (Bit or Byte or Int16 or Int32 or Single or Double) || scheme != 0
                || mapType is not (0 or Byte or Int16 or Int32 or Single or MapDouble) || model is not (0 or 1 or 15) || location != 1 || images != 1)
                throw CoderSupport.Corrupt("improper or unsupported image header");
            if (mapRows == 0) mapping = 0;
            if (mapping is not (0 or 1 or 3)) throw CoderSupport.Corrupt("colormap type not supported");
            bool direct = mapping == 0 && bands >= 3 && type != Bit;
            Image image = frames.Add(CoderSupport.NewImage(width, height, type == Bit ? Colorspace.Gray : Colorspace.sRGB, direct && bands == 4, data.Length, 8));
            image.Attributes.Endian = little ? "LSB" : "MSB";
            image.Attributes.Depth = bits <= 8 ? 8 : 16;
            string comment = CoderSupport.Text(h.Slice(8, CommentSize - 1));
            if (comment.Length > 4) image.Attributes.Properties["comment"] = comment;
            data = data[HeaderSize..];

            PixelColor[]? map = null;
            if (mapping != 0)
            {
                int size = BytesOf(mapType == MapDouble ? Double : Math.Max(mapType, Byte));
                UInt128 length = (UInt128)mapColumns * mapRows * (uint)size;
                if (length == 0 || length > (uint)data.Length) throw CoderSupport.Truncated();
                map = ReadMap(data.Span[..(int)length], (int)mapColumns, mapType == MapDouble ? Double : Math.Max(mapType, Byte), little);
                data = data[(int)length..];
            }
            else if (!direct) map = FormatSupport.GrayRamp(type == Byte || bits <= 8 ? 256 : 65536);

            long pixels = (long)width * height, samples = type == Bit ? (width + 7L) / 8 * height : pixels * bands;
            if (samples * BytesOf(type) > data.Length) throw CoderSupport.Truncated();
            ReadOnlyMemory<byte> source = data[..(int)(samples * BytesOf(type))];
            data = data[source.Length..];
            if (type == Bit) ReadBits(image, source);
            else
            {
                byte[]? values = type == Byte ? null : Zlib.Pool.Rent((int)samples);
                try
                {
                    if (values is not null)
                    {
                        ToBytes(source.Span, values.AsSpan(0, (int)samples), type, little, rescale: mapping == 0);
                        source = values.AsMemory(0, (int)samples);
                    }
                    if (direct) ReadPlanes(image, source);
                    else ReadIndices(image, source, FormatSupport.SetColormap(image, map!), settings);
                }
                finally { if (values is not null) Zlib.Pool.Return(values); }
            }
        } while (data.Length > 0 && data.Span[0] == 0xab);
        return frames.Take();
    }

    private static int BytesOf(uint type) => type switch { Int16 => 2, Int32 or Single => 4, Double => 8, _ => 1 };

    private static double Value(ReadOnlySpan<byte> s, uint type, bool little) => type switch
    {
        Int16 => little ? BinaryPrimitives.ReadInt16LittleEndian(s) : BinaryPrimitives.ReadInt16BigEndian(s),
        Int32 => little ? BinaryPrimitives.ReadInt32LittleEndian(s) : BinaryPrimitives.ReadInt32BigEndian(s),
        Single => little ? BinaryPrimitives.ReadSingleLittleEndian(s) : BinaryPrimitives.ReadSingleBigEndian(s),
        Double => little ? BinaryPrimitives.ReadDoubleLittleEndian(s) : BinaryPrimitives.ReadDoubleBigEndian(s),
        _ => s[0],
    };

    /// <summary>CastDoubleToUChar(): truncates and saturates.</summary>
    private static byte Saturate(double v) => double.IsNaN(v) ? (byte)0 : (byte)Math.Clamp(v, 0, 255);

    private static PixelColor[] ReadMap(ReadOnlySpan<byte> s, int colors, uint type, bool little)
    {
        PixelColor[] map = new PixelColor[colors];
        int size = BytesOf(type);
        for (int i = 0; s.Length > 0 && i < 3L * colors; i++, s = s[size..])
        {
            float v = Quantum.FromByte(Saturate(Value(s, type, little)));
            PixelColor c = i < colors ? default : map[i % colors];
            map[i % colors] = (i / colors) switch { 0 => new(v, v, v), 1 => new(c.Red, v, c.Blue), _ => new(c.Red, c.Green, v) };
        }
        return map;
    }

    /// <summary>
    /// Wide samples without a colormap are stretched to 0..65535 and then cut off at 255: not useful, but what the
    /// original does.
    /// </summary>
    private static void ToBytes(ReadOnlySpan<byte> source, Span<byte> target, uint type, bool little, bool rescale)
    {
        int size = BytesOf(type);
        double min = 0, scale = 1;
        if (rescale)
        {
            double max = min = Value(source, type, little);
            for (ReadOnlySpan<byte> s = source; s.Length > 0; s = s[size..])
            {
                double v = Value(s, type, little);
                if (v > max) max = v;
                else if (v < min) min = v;
            }
            if (min == 0 && max == 0) scale = 0;
            else if (min == max) (scale, min) = (Quantum.Range / min, 0);
            else scale = Quantum.Range / (max - min);
        }
        foreach (ref byte t in target)
        {
            t = Saturate((float)((Value(source, type, little) - min) * scale));
            source = source[size..];
        }
    }

    private static void ReadBits(Image image, ReadOnlyMemory<byte> data)
    {
        FormatSupport.SetColormap(image, FormatSupport.GrayRamp(2));
        int row = (image.Width + 7) / 8;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<byte> s = data.Span.Slice(y * row, row);
            Span<float> t = image.MutableRow(y);
            for (int x = 0; x < t.Length; x++) t[x] = (s[x >> 3] >> (x & 7) & 1) != 0 ? 0 : Quantum.Range;
        }
    }

    private static void ReadIndices(Image image, ReadOnlyMemory<byte> data, PaletteReader palette, MagickSettings settings)
    {
        palette.KeepIndices(image);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++) palette.Expand(data.Span.Slice(y * image.Width, image.Width), 8, image, y);
        });
        palette.AttachIndices(image);
        palette.Report(settings, isWarning: true);
    }

    private static void ReadPlanes(Image image, ReadOnlyMemory<byte> data)
        => RowParallel.ForRange(image.Height, 2L * image.Stride, (from, to) =>
        {
            int width = image.Width, plane = width * image.Height;
            float[] rented = ArrayPool<float>.Shared.Rent(width);
            Span<float> samples = rented.AsSpan(0, width);
            for (int y = from; y < to; y++)
                for (int c = 0; c < image.Channels; c++)
                {
                    SampleConversion.FromBytes(data.Span.Slice(c * plane + y * width, width), samples);
                    Planes.Insert(samples, image.MutableRow(y), c, image.Channels);
                }
            ArrayPool<float>.Shared.Return(rented);
        });

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        foreach (Image source in images)
        {
            using Image image = source.Clone();
            if (image.Colorspace != Colorspace.sRGB) ColorspaceTransform.Convert(image, Colorspace.sRGB);
            using IndexedImage? indexed = IndexedImage.ForWriter(image);
            bool gray = indexed is not null && CoderSupport.IdentifyGray(image) != GrayKind.Color, bits = gray && indexed!.Count <= 2, map = indexed is not null && !gray;
            uint bands = indexed is not null ? 1u : image.HasAlpha ? 4u : 3u;

            Span<byte> h = output.GetSpan(HeaderSize)[..HeaderSize];
            h.Clear();
            ((ReadOnlySpan<byte>)[0xab, 1, 1, 3, 2]).CopyTo(h);
            if (image.Attributes.Properties.TryGetValue("comment", out string? comment))
                CoderSupport.PutText(h.Slice(8, CommentSize - 1), comment);
            Span<uint> fields = [(uint)image.Width, (uint)image.Height, 0, uint.MaxValue, uint.MaxValue, 0x3f800000, 0x3f800000, 1, 0, 1, bands, bits ? Bit : Byte, 0,
                map ? 1u : 0, map ? Byte : 0, map ? 3u : 0, map ? (uint)indexed!.Count : 0, 0, 1, 0, indexed is null ? 15u : 0];
            for (int i = 0; i < fields.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(h[(Fields + 4 * i)..], fields[i]);
            output.Advance(HeaderSize);

            if (bits) FormatSupport.WriteBilevel(image, output, (image.Width + 7) / 8, dark: true, lsbFirst: true);
            // The original forgets to scale to bytes here, which makes everything but black white.
            else if (gray) CoderSupport.PackRows(image, output, image.Width, SampleLayout.Gray, SampleFormat.UInt8);
            else if (indexed is not null)
            {
                for (int shift = 0; shift < 24; shift += 8) foreach (uint c in indexed.Colors) output.WriteByte((byte)(c >> shift));
                output.Write(indexed.Indices.AsSpan(0, image.Width * image.Height));
            }
            else WritePlanes(image, output);
        }
    }

    private static void WritePlanes(Image image, IBufferWriter<byte> output)
    {
        int width = image.Width, plane = width * image.Height, n = image.HasAlpha ? 4 : 3, total = CoderSupport.Size((long)plane * n);
        Memory<byte> target = output.GetMemory(total)[..total];
        RowParallel.ForRange(image.Height, 2L * image.Stride, (from, to) =>
        {
            float[] rented = ArrayPool<float>.Shared.Rent(width);
            Span<float> samples = rented.AsSpan(0, width);
            for (int y = from; y < to; y++)
                for (int c = 0; c < n; c++)
                {
                    Planes.Extract(image.Row(y), samples, c < 3 ? Math.Min(c, image.ColorChannels - 1) : image.AlphaIndex, image.Channels);
                    SampleConversion.ToBytes(samples, target.Span.Slice(c * plane + y * width, width));
                }
            ArrayPool<float>.Shared.Return(rented);
        });
        output.Advance(total);
    }
}
