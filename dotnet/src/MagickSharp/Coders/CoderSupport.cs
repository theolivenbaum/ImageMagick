using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Text;

namespace MagickSharp.Coders;

/// <summary>Bounds-checked cursor over encoded data. Reading past the end throws <see cref="MagickException"/>.</summary>
internal ref struct ByteReader(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;

    public int Position { get; set; }
    public readonly int Length => _data.Length;
    public readonly int Remaining => _data.Length - Position;
    public readonly bool AtEnd => Position >= _data.Length;

    public ReadOnlySpan<byte> Take(int count)
    {
        if ((uint)count > (uint)Remaining || Position < 0) throw CoderSupport.Truncated();
        ReadOnlySpan<byte> s = _data.Slice(Position, count);
        Position += count;
        return s;
    }

    public void Skip(int count) => Take(count);
    public byte Byte() => Take(1)[0];
    /// <summary>The next byte, or -1 at the end (ReadBlobByte).</summary>
    public int TryByte() => Position < _data.Length ? _data[Position++] : -1;
    public ushort U16LE() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
    public ushort U16BE() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));
    public uint U32LE() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
    public uint U32BE() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    public int I32LE() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
}

/// <summary>What IdentifyImageGray() finds out about the pixels.</summary>
internal enum GrayKind { Color, Gray, Bilevel }

/// <summary>Helpers shared by the coders.</summary>
internal static class CoderSupport
{
    public static MagickException Truncated() => new("insufficient image data in file");
    public static MagickException Corrupt(string what) => new($"corrupt image: {what}");

    /// <summary>
    /// Creates the image a header announces, after checking that the encoded data can possibly fill it.
    /// </summary>
    /// <param name="maxPixelsPerByte">Best compression ratio of the format, in pixels per encoded byte.</param>
    public static Image NewImage(long width, long height, Colorspace colorspace, bool alpha, long dataLength,
        double maxPixelsPerByte, bool clear = false)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size {width}x{height}");
        if (width > int.MaxValue / 8 || height > int.MaxValue / 8) throw new MagickException($"width or height exceeds limit {width}x{height}");
        long channels = Image.ColorChannelCount(colorspace) + (alpha ? 1 : 0);
        if ((double)width * height * channels > Array.MaxLength) throw new MagickException($"image is too large {width}x{height}");
        if ((double)width * height > maxPixelsPerByte * dataLength + 64) throw Truncated();
        return new Image((int)width, (int)height, colorspace, alpha, clear);
    }

    /// <summary>Converts a computed size to int, or reports that the output is too large.</summary>
    public static int Size(long bytes) => bytes is >= 0 and <= int.MaxValue - 1024
        ? (int)bytes : throw new MagickException("image is too large for this format");

    /// <summary>IdentifyImageGray(): whether all pixels are gray, or only pure black and white. Alpha is ignored.</summary>
    public static GrayKind IdentifyGray(Image image)
    {
        if (image.ColorChannels == 4) return GrayKind.Color;
        bool bilevel = true;
        int channels = image.Channels, colors = image.ColorChannels;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            if (colors == 3 && !IsGrayRow(row, channels)) return GrayKind.Color;
            if (!bilevel) { if (colors == 1) return GrayKind.Gray; continue; }
            for (int i = 0; i < row.Length; i += channels)
                if (row[i] != 0f && row[i] != Quantum.Range) { bilevel = false; break; }
        }
        return bilevel ? GrayKind.Bilevel : GrayKind.Gray;
    }

    private static bool IsGrayRow(ReadOnlySpan<float> row, int channels)
    {
        for (int i = 0; i + 2 < row.Length; i += channels)
            if (row[i] != row[i + 1] || row[i + 1] != row[i + 2]) return false;
        return true;
    }

    /// <summary>Whether every alpha sample is opaque (IsImageOpaque).</summary>
    public static bool IsOpaque(Image image)
    {
        if (!image.HasAlpha) return true;
        int n = image.Channels;
        for (int y = 0; y < image.Height; y++)
        {
            ReadOnlySpan<float> row = image.Row(y);
            for (int i = n - 1; i < row.Length; i += n) if (row[i] != Quantum.Opaque) return false;
        }
        return true;
    }

    /// <summary>An owned copy of <paramref name="image"/> in a colorspace that RGB formats can store.</summary>
    public static Image ToRgbCompatible(Image image)
    {
        Image copy = image.Clone();
        if (image.Colorspace is not (Colorspace.sRGB or Colorspace.RGB or Colorspace.scRGB or Colorspace.Transparent
            or Colorspace.Adobe98 or Colorspace.ProPhoto or Colorspace.DisplayP3
            or Colorspace.Gray or Colorspace.LinearGray))
            ColorspaceTransform.Convert(copy, Colorspace.sRGB);
        return copy;
    }

    /// <summary>
    /// SetImageType(BilevelType): gray, normalised (2% to black, 1% to white) and thresholded at half. No alpha.
    /// </summary>
    public static Image ToBilevel(Image image)
    {
        Image gray = image.Clone();
        try
        {
            if (gray.ColorChannels != 1) ColorspaceTransform.Convert(gray, Colorspace.Gray);
            if (IdentifyGray(gray) != GrayKind.Bilevel || !IsOpaque(gray)) Threshold(gray);
            else if (Normalization(gray, out _, out _)) Threshold(gray);
            gray.RemoveAlphaChannel();
            return gray;
        }
        catch { gray.Dispose(); throw; }
    }

    private static void Threshold(Image gray)
    {
        bool stretch = Normalization(gray, out int black, out int white);
        double gamma = Quantum.SafeReciprocal(white - black);
        int n = gray.Channels;
        for (int y = 0; y < gray.Height; y++)
        {
            Span<float> row = gray.MutableRow(y);
            for (int i = 0; i < row.Length; i += n)
            {
                double v = row[i];
                if (stretch)
                {
                    int j = Quantum.ToUInt16(row[i]);
                    v = j < black ? 0 : j > white ? Quantum.Range : (float)(65535.0 * gamma * (j - (double)black));
                }
                row[i] = v <= Quantum.Range / 2.0 ? 0 : Quantum.Range;
            }
        }
    }

    /// <summary>The black and white points NormalizeImage() picks; false when it leaves the channel alone.</summary>
    private static bool Normalization(Image gray, out int black, out int white)
    {
        int[] histogram = new int[65536];
        int n = gray.Channels;
        ReadOnlySpan<float> p = gray.Pixels;
        for (int i = 0; i < p.Length; i += n) histogram[Quantum.ToUInt16(p[i])]++;
        double count = (double)gray.Width * gray.Height, sum = 0;
        for (black = 0; black <= 65535; black++) { sum += histogram[black]; if (sum > 0.02 * count) break; }
        sum = 0;
        for (white = 65535; white != 0; white--) { sum += histogram[white]; if (sum > count - 0.99 * count) break; }
        return black != white;
    }

    /// <summary>Text of files, as the original has it: UTF-8.</summary>
    public static void Write(this IBufferWriter<byte> output, string text)
        => output.Advance(Encoding.UTF8.GetBytes(text, output.GetSpan(Encoding.UTF8.GetByteCount(text))));

    public static void WriteByte(this IBufferWriter<byte> output, int value)
    {
        output.GetSpan(1)[0] = (byte)value;
        output.Advance(1);
    }

    public static void WriteU16LE(this IBufferWriter<byte> output, int value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(output.GetSpan(2), (ushort)value);
        output.Advance(2);
    }

    public static void WriteU16BE(this IBufferWriter<byte> output, int value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(output.GetSpan(2), (ushort)value);
        output.Advance(2);
    }

    public static void WriteU32LE(this IBufferWriter<byte> output, uint value)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(output.GetSpan(4), value);
        output.Advance(4);
    }

    public static void WriteU32BE(this IBufferWriter<byte> output, uint value)
    {
        BinaryPrimitives.WriteUInt32BigEndian(output.GetSpan(4), value);
        output.Advance(4);
    }

    /// <summary>For keywords and numbers. What users write (comments, labels, names) needs <see cref="Text(ReadOnlySpan{byte})"/>.</summary>
    public static string Latin1(ReadOnlySpan<byte> s) => Encoding.Latin1.GetString(s);

    /// <summary>A comment or label: UTF-8 up to the first NUL, or one character per byte where it is no UTF-8.</summary>
    public static string Text(ReadOnlySpan<byte> s) => Metadata.ProfileReader.Text(s);

    /// <summary>The same for bytes that were collected as characters.</summary>
    public static string Text(string bytes) => System.Text.Ascii.IsValid(bytes) ? bytes : Text(Encoding.Latin1.GetBytes(bytes));

    /// <summary>Puts text into a field of a header, cut to its length.</summary>
    public static void PutText(Span<byte> field, string text)
    {
        ReadOnlySpan<byte> s = Encoding.UTF8.GetBytes(text);
        s[..Math.Min(s.Length, field.Length)].CopyTo(field);
    }

    /// <summary>Decodes equally sized rows, in parallel when the image is large enough.</summary>
    /// <param name="bottomUp">The first stored row is the last image row.</param>
    public static void UnpackRows(Image image, ReadOnlyMemory<byte> data, int rowBytes, SampleLayout layout, SampleFormat format,
        bool bottomUp = false)
    {
        if ((long)rowBytes * image.Height > data.Length) throw Truncated();
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
                SampleConversion.UnpackRow(data.Span.Slice(y * rowBytes, rowBytes), layout, format, image, bottomUp ? image.Height - 1 - y : y);
        });
    }

    /// <summary>Encodes equally sized rows into the output, in parallel when the image is large enough.</summary>
    public static void PackRows(Image image, IBufferWriter<byte> output, int rowBytes, SampleLayout layout, SampleFormat format,
        bool bottomUp = false)
    {
        int total = Size((long)rowBytes * image.Height);
        Memory<byte> target = output.GetMemory(total)[..total];
        int used = SampleConversion.RowBytes(image.Width, layout, format);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<byte> t = target.Span.Slice(y * rowBytes, rowBytes);
                SampleConversion.PackRow(image, bottomUp ? image.Height - 1 - y : y, t, layout, format);
                t[used..].Clear();
            }
        });
        output.Advance(total);
    }
}

/// <summary>Runs of equal pixels.</summary>
internal static class PixelRuns
{
    /// <summary>Fills <paramref name="target"/>, a whole number of pixels, with one pixel.</summary>
    public static void Fill(Span<byte> target, ReadOnlySpan<byte> pixel)
    {
        if (pixel.Length == 1) { target.Fill(pixel[0]); return; }
        pixel.CopyTo(target);
        for (int done = pixel.Length; done < target.Length; done *= 2)
            target[..Math.Min(done, target.Length - done)].CopyTo(target[done..]);
    }

    /// <summary>How many pixels at the start of <paramref name="row"/> are equal, comparing unrounded samples.</summary>
    public static int Length(ReadOnlySpan<float> row, int channels)
    {
        // Equal pixels are equal samples at a distance of one pixel.
        ReadOnlySpan<float> next = row[channels..];
        int i = 0, n = Vector<float>.Count;
        while (i + n <= next.Length && Vector.EqualsAll(new Vector<float>(row[i..]), new Vector<float>(next[i..]))) i += n;
        while (i < next.Length && next[i] == row[i]) i++;
        return 1 + i / channels;
    }
}
