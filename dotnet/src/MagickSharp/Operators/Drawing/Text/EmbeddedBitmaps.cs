using System.Buffers.Binary;
using MagickSharp.Coders;

namespace MagickSharp.Operators.Drawing;

/// <summary>A glyph's bitmap from a font. Left and Top place its corner relative to the origin, Y up.</summary>
internal sealed record GlyphBitmap(int Left, int Top, int Width, int Height, int Advance, byte[] Coverage, bool Mono);

/// <summary>One size of a font's bitmaps, with metrics in 26.6 pixels.</summary>
internal readonly record struct Strike(int Index, int XPixelsPerEm, int YPixelsPerEm, int Ascender, int Descender, int Height, int MaxAdvance);

/// <summary>
/// Bitmaps in CBLC/CBDT, EBLC/EBDT and sbix tables, as FreeType reads them when nobody asks for colour: coloured ones become
/// coverage, the darker the more.
/// </summary>
internal sealed class EmbeddedBitmaps
{
    private readonly ReadOnlyMemory<byte> _index, _data;
    private readonly bool _sbix;
    private readonly int _unitsPerEm;
    private readonly Func<int, int> _advance;

    /// <summary>Extent of the outlines of sbix glyphs: left side bearing and lower edge in font units, or null without contours.</summary>
    private readonly Func<int, (int Bearing, int Bottom)?> _origin;
    public readonly List<Strike> Strikes = [];

    /// <param name="ascender">From the hhea table, like the other two; for sbix.</param>
    public EmbeddedBitmaps(ReadOnlyMemory<byte> index, ReadOnlyMemory<byte> data, bool sbix, int unitsPerEm, int ascender, int descender, int height,
        Func<int, int> advance, Func<int, (int, int)?> origin)
    {
        (_index, _data, _sbix, _unitsPerEm, _advance, _origin) = (index, data, sbix, unitsPerEm, advance, origin);
        ReadOnlySpan<byte> s = index.Span;
        if (s.Length < 8) return;
        int size = sbix ? 4 : 48, count = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(s[4..]), (uint)(s.Length - 8) / (uint)size);
        for (int i = 0; i < Math.Min(count, 256); i++)
        {
            ReadOnlySpan<byte> t = s.Slice(8 + i * size, size);
            if (sbix)
            {
                uint at = BinaryPrimitives.ReadUInt32BigEndian(t);
                if (at + 4L > s.Length) continue;
                int ppem = BinaryPrimitives.ReadUInt16BigEndian(s[(int)at..]);
                if (ppem == 0) continue;
                int scale = FixedPoint.Divide(ppem * 64, unitsPerEm);
                Strikes.Add(new(i, ppem, ppem, FixedPoint.Multiply(ascender, scale), FixedPoint.Multiply(descender, scale), FixedPoint.Multiply(height, scale),
                    FixedPoint.Multiply(advance(-1), scale)));
                continue;
            }
            (int xPpem, int yPpem) = (t[44], t[45]);
            if (xPpem == 0 || yPpem == 0) continue;
            (int up, int down) = ((sbyte)t[16] * 64, (sbyte)t[17] * 64);
            (int above, int below) = ((sbyte)t[24], (sbyte)t[25]);
            if (down > 0)
            {
                if (below < 0) down = -down;
            }
            else if (down == 0 && up == 0)
                (up, down) = above != 0 || below != 0 ? (above * 64, below * 64) : (yPpem * 64, 0);
            int tall = up - down;
            if (tall == 0)
            {
                tall = yPpem * 64;
                down = up - tall;
            }
            Strikes.Add(new(i, xPpem, yPpem, up, down, tall, ((sbyte)t[22] + t[18] + (sbyte)t[23]) * 64));
        }
    }

    /// <summary>FT_Match_Size(): the strike for a size in 26.6 pixels, rounded to whole ones.</summary>
    public Strike? Match(int width, int height)
    {
        foreach (Strike s in Strikes)
            if (FixedPoint.Round(height) == s.YPixelsPerEm * 64 && FixedPoint.Round(width) == s.XPixelsPerEm * 64) return s;
        return null;
    }

    /// <summary>Null when the strike has no such glyph, or a broken one.</summary>
    public GlyphBitmap? ReadGlyph(in Strike strike, int glyph)
    {
        try
        {
            return _sbix ? LoadSbix(strike, glyph, 0) : LoadIndexed(strike, glyph);
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException or MagickException)
        {
            return null;
        }
    }

    private static int U16(ReadOnlySpan<byte> s, int at) => BinaryPrimitives.ReadUInt16BigEndian(s[at..]);
    private static int U32(ReadOnlySpan<byte> s, int at) => (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(s[at..]), int.MaxValue);

    private GlyphBitmap? LoadIndexed(in Strike strike, int glyph)
    {
        ReadOnlySpan<byte> all = _index.Span, record = all.Slice(8 + strike.Index * 48, 48), ranges = all[U32(record, 0)..];
        int count = U32(record, 8), depth = record[46];
        for (int i = 0; i < count && (i + 1) * 8 <= ranges.Length; i++)
        {
            int first = U16(ranges, i * 8);
            if (glyph < first || glyph > U16(ranges, i * 8 + 2)) continue;
            ReadOnlySpan<byte> t = ranges[U32(ranges, i * 8 + 4)..];
            (int indexFormat, int format, int offset) = (U16(t, 0), U16(t, 2), U32(t, 4));
            t = t[8..];
            int n = glyph - first, from, to;
            ReadOnlySpan<byte> metrics = default;
            switch (indexFormat)
            {
                case 1: (from, to) = (U32(t, n * 4), U32(t, n * 4 + 4)); break;
                case 3: (from, to) = (U16(t, n * 2), U16(t, n * 2 + 2)); break;
                case 2 or 5:
                {
                    int size = U32(t, 0);
                    metrics = t.Slice(4, 8);
                    if (indexFormat == 5)
                    {
                        int glyphs = Math.Min(U32(t, 12), (t.Length - 16) / 2);
                        for (n = 0; n < glyphs && U16(t, 16 + n * 2) != glyph; n++) { }
                        if (n == glyphs) return null;
                    }
                    (from, to) = (checked(n * size), checked(n * size + size));
                    break;
                }
                case 4:
                {
                    int glyphs = Math.Min(U32(t, 0), (t.Length - 8) / 4);
                    for (n = 0; n < glyphs && U16(t, 4 + n * 4) != glyph; n++) { }
                    if (n == glyphs) return null;
                    (from, to) = (U16(t, 6 + n * 4), U16(t, 10 + n * 4));
                    break;
                }
                default: return null;
            }
            return from >= to ? null : Decode(_data.Span[checked(offset + from)..checked(offset + to)], format, depth, metrics);
        }
        return null;
    }

    private static GlyphBitmap? Decode(ReadOnlySpan<byte> s, int format, int depth, ReadOnlySpan<byte> metrics)
    {
        int size = format switch { 1 or 2 or 17 => 5, 6 or 7 or 18 => 8, _ => 0 };
        if (size > 0)
        {
            metrics = s[..size];
            s = s[size..];
        }
        if (metrics.Length < 5) return null;
        (int height, int width, int left, int top, int advance) = (metrics[0], metrics[1], (sbyte)metrics[2], (sbyte)metrics[3], metrics[4]);
        if (format is 17 or 18 or 19)
        {
            byte[] gray = DecodePng(s.Slice(4, U32(s, 0)), out int w, out int h);
            if (w != width || h != height) return null;
            return new(left, top, width, height, advance * 64, gray, false);
        }
        // The composite formats 8 and 9 are not supported.
        if (format is not (1 or 2 or 5 or 6 or 7) || depth is not (1 or 2 or 4 or 8)) return null;
        int line = width * depth, padded = (line + 7) >> 3;
        bool aligned = format is 1 or 6 || format != 5 && (width * height + 7) >> 3 < height * ((width + 7) >> 3) && height * ((width + 7) >> 3) == s.Length;
        byte[] coverage = new byte[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int bit = (aligned ? y * padded * 8 : y * line) + x * depth;
                int value = s[bit >> 3] >> (8 - depth - (bit & 7)) & ((1 << depth) - 1);
                // annotate.c knows only pixels of 1 and 8 bits, and paints all others.
                coverage[y * width + x] = depth switch { 1 => (byte)(value * 255), 8 => (byte)value, _ => 255 };
            }
        return new(left, top, width, height, advance * 64, coverage, depth == 1);
    }

    private GlyphBitmap? LoadSbix(in Strike strike, int glyph, int depth)
    {
        ReadOnlySpan<byte> t = _index.Span[U32(_index.Span, 8 + strike.Index * 4)..];
        (int from, int to) = (U32(t, 4 + glyph * 4), U32(t, 8 + glyph * 4));
        if (to - from < 8) return null;
        ReadOnlySpan<byte> s = t[from..to];
        if (s.Slice(4, 4).SequenceEqual("dupe"u8)) return depth < 4 ? LoadSbix(strike, U16(s, 8), depth + 1) : null;
        if (!s.Slice(4, 4).SequenceEqual("png "u8)) return null;
        byte[] gray = DecodePng(s[8..], out int width, out int height);
        (int left, int top) = (BinaryPrimitives.ReadInt16BigEndian(s), BinaryPrimitives.ReadInt16BigEndian(s[2..]) + height);
        if (_origin(glyph) is { } o)
        {
            int scale = FixedPoint.Divide(strike.XPixelsPerEm * 64, _unitsPerEm);
            left += FixedPoint.Multiply(o.Bearing, scale) >> 6;
            top += FixedPoint.Multiply(o.Bottom, scale) >> 6;
        }
        return new(left, top, width, height, _advance(glyph) * strike.XPixelsPerEm / _unitsPerEm * 64, gray, false);
    }

    /// <summary>A PNG file as coverage: its opacity, less the part that is light (ft_gray_for_premultiplied_srgb_bgra()).</summary>
    private static byte[] DecodePng(ReadOnlySpan<byte> file, out int width, out int height)
    {
        MagickSettings settings = new();
        List<Image> images = new PngCoder().Read(file.ToArray(), "PNG", settings);
        using Image image = images[0];
        (width, height) = (image.Width, image.Height);
        if ((long)width * height > 1 << 24) throw new MagickException("glyph bitmap too large");
        byte[] coverage = new byte[width * height];
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                PixelColor c = image.GetPixel(x, y);
                uint alpha = image.HasAlpha ? Byte(c.Alpha) : 255;
                if (alpha == 0) continue;
                (uint r, uint g, uint b) = (Premultiply(Byte(c.Red), alpha), Premultiply(Byte(c.Green), alpha), Premultiply(Byte(c.Blue), alpha));
                uint light = (4731u * b * b + 46868u * g * g + 13937u * r * r) >> 16;
                coverage[y * width + x] = (byte)(alpha - light / alpha);
            }
        return coverage;

        static uint Byte(double sample) => (uint)Math.Clamp((int)Math.Round(sample) >> 8, 0, 255);

        static uint Premultiply(uint color, uint alpha)
        {
            uint v = alpha * color + 0x80;
            return (v + (v >> 8)) >> 8;
        }
    }
}
