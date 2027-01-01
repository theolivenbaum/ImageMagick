using System.Buffers;

namespace MagickSharp.Coders.Formats;

/// <summary>Wireless bitmap, level 0 (coders/wbmp.c).</summary>
internal sealed class WbmpCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["WBMP"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        if (r.U16LE() != 0) throw new MagickException("only level zero files supported");
        long width = Integer(ref r), height = Integer(ref r);
        return [FormatSupport.ReadBilevel(data[r.Position..], width, height, (int)((width + 7) / 8), Quantum.Range, lsbFirst: false)];
    }

    private static long Integer(ref ByteReader r)
    {
        long v = 0;
        int b;
        do
        {
            b = r.Byte();
            v = v << 7 | (uint)(b & 127);
            if (v > int.MaxValue - 8) throw CoderSupport.Corrupt("improper image header");
        } while ((b & 128) != 0);
        return v;
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = FormatSupport.ToBilevel(images[0], settings);
        output.WriteU16LE(0);
        Integer(image.Width);
        Integer(image.Height);
        FormatSupport.WriteBilevel(image, output, (image.Width + 7) / 8, dark: false, lsbFirst: false);

        void Integer(int v)
        {
            for (int shift = 28; shift > 0; shift -= 7) if (v >> shift != 0) output.WriteByte(v >> shift & 127 | 128);
            output.WriteByte(v & 127);
        }
    }
}

/// <summary>Over-the-air bitmap (coders/otb.c).</summary>
internal sealed class OtbCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["OTB"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        bool large = (r.Byte() & 16) != 0;
        int width = large ? r.U16BE() : r.Byte(), height = large ? r.U16BE() : r.Byte();
        if (r.Byte() != 1) throw new MagickException("only level zero files supported");
        return [FormatSupport.ReadBilevel(data[r.Position..], width, height, (width + 7) / 8, 0, lsbFirst: false)];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        int width = images[0].Width, height = images[0].Height;
        if (width > 65535 || height > 65535) throw new MagickException("width or height exceeds limit");
        using Image image = FormatSupport.ToBilevel(images[0], settings);
        bool large = width >= 256 || height >= 256;
        output.WriteByte(large ? 16 : 0);
        foreach (int v in (ReadOnlySpan<int>)[width, height])
        {
            if (large) output.WriteU16BE(v);
            else output.WriteByte(v);
        }
        output.WriteByte(1);
        FormatSupport.WriteBilevel(image, output, (width + 7) / 8, dark: true, lsbFirst: false);
    }
}

/// <summary>Bits without a header, leftmost pixel lowest (coders/mono.c). Set bits are black, or white with -endian MSB.</summary>
internal sealed class MonoCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["MONO"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        (int width, int height, int offset) = FormatSupport.RawSize(settings);
        if (offset > data.Length) throw CoderSupport.Truncated();
        Image image = FormatSupport.ReadBilevel(data[offset..], width, height, (width + 7) / 8, FormatSupport.IsBigEndian(settings) ? Quantum.Range : 0, lsbFirst: true);
        image.Attributes.Depth = 1;
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        using Image image = FormatSupport.ToBilevel(images[0], settings);
        FormatSupport.WriteBilevel(image, output, (image.Width + 7) / 8, dark: !FormatSupport.IsBigEndian(settings), lsbFirst: true);
    }
}

/// <summary>PFS: 1st Publisher clip art (coders/art.c).</summary>
internal sealed class ArtCoder : IImageCoder
{
    public IReadOnlyList<string> Formats { get; } = ["ART"];
    public bool CanWrite => true;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
    {
        ByteReader r = new(data.Span);
        r.Skip(2);
        int width = r.U16LE();
        r.Skip(2);
        int height = r.U16LE();
        Image image = FormatSupport.ReadBilevel(data[r.Position..], width, height, (width + 15) / 16 * 2, Quantum.Range, lsbFirst: false);
        ColorspaceTransform.Assign(image, Colorspace.Gray);
        ImageAttributes a = image.Attributes;
        (a.Depth, a.StorageClass, a.Colormap) = (1, StorageClass.Direct, null);
        a.Type = ImageType.Bilevel;
        a.Endian = "MSB";
        QuantumFormat.PolarizeGray(image, settings);
        return [image];
    }

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
    {
        int width = images[0].Width, height = images[0].Height;
        if (width > 65535 || height > 65535) throw new MagickException("width or height exceeds limit");
        using Image image = FormatSupport.ToBilevel(images[0], settings);
        foreach (int v in (ReadOnlySpan<int>)[0, width, 0, height]) output.WriteU16LE(v);
        FormatSupport.WriteBilevel(image, output, (width + 15) / 16 * 2, dark: QuantumFormat.AsksForMinWhite(settings), lsbFirst: false);
    }
}
