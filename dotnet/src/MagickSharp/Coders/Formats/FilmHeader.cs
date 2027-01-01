using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MagickSharp.Coders.Formats;

internal enum FilmField { Text, U32, S32, Float, U8, S8, TimeCode }

/// <summary>One header field that is kept as an image property.</summary>
/// <param name="Always">Set the property even when the field is empty.</param>
internal readonly record struct FilmProperty(int Offset, FilmField Kind, string Name, int Length = 0, int Shown = 0, bool Always = false);

/// <summary>The header fields that DPX and Cineon files share the treatment of.</summary>
internal static class FilmHeader
{
    public static void Read(ReadOnlySpan<byte> header, ReadOnlySpan<FilmProperty> fields, bool bigEndian, ImageAttributes a)
    {
        foreach (FilmProperty f in fields)
        {
            ReadOnlySpan<byte> s = header[f.Offset..];
            string? value = null;
            uint word = f.Kind is FilmField.Text or FilmField.U8 or FilmField.S8 ? 0 : U32(s, bigEndian);
            switch (f.Kind)
            {
                case FilmField.Text:
                    s = s[..(f.Shown > 0 ? f.Shown : f.Length)];
                    if (s.IndexOf((byte)0) is >= 0 and int end) s = s[..end];
                    if (s.Length > 0 || f.Always) value = Metadata.ProfileReader.Text(s);
                    break;
                case FilmField.U32: if (word != uint.MaxValue || f.Always) value = word.ToString(CultureInfo.InvariantCulture); break;
                case FilmField.S32: value = ((int)word).ToString(CultureInfo.InvariantCulture); break;
                case FilmField.Float: if (word != uint.MaxValue) value = CFormat.G(BitConverter.UInt32BitsToSingle(word)); break;
                case FilmField.U8: if (s[0] != 0) value = s[0].ToString(CultureInfo.InvariantCulture); break;
                case FilmField.S8: if (s[0] != 255) value = ((sbyte)s[0]).ToString(CultureInfo.InvariantCulture); break;
                case FilmField.TimeCode:
                    string digits = word.ToString("x8", CultureInfo.InvariantCulture);
                    value = $"{digits[..2]}:{digits[2..4]}:{digits[4..6]}:{digits[6..]}";
                    break;
            }
            if (value is not null) a.Properties[f.Name] = value;
        }
    }

    public static void Write(Span<byte> header, ReadOnlySpan<FilmProperty> fields, bool bigEndian, Func<string, string?> find)
    {
        foreach (FilmProperty f in fields)
        {
            if (find(f.Name) is not { } value) continue;
            Span<byte> t = header[f.Offset..];
            switch (f.Kind)
            {
                case FilmField.Text: PutText(t[..f.Length], value); break;
                case FilmField.U32 or FilmField.S32: PutU32(t, (uint)(long)Math.Clamp(OptionParser.Number(value), int.MinValue, uint.MaxValue), bigEndian); break;
                case FilmField.Float: PutU32(t, BitConverter.SingleToUInt32Bits((float)OptionParser.Number(value)), bigEndian); break;
                case FilmField.U8 or FilmField.S8: t[0] = (byte)(long)Math.Clamp(OptionParser.Number(value), -128, 255); break;
                case FilmField.TimeCode:
                    uint code = 0;
                    int shift = 28;
                    foreach (char c in value.AsSpan(0, Math.Min(value.Length, 11)))
                    {
                        if (!char.IsAsciiHexDigit(c) || shift < 0) continue;
                        code |= (uint)Convert.ToInt32(c.ToString(), 16) << shift;
                        shift -= 4;
                    }
                    PutU32(t, code, bigEndian);
                    break;
            }
        }
    }

    /// <summary>CopyMagickString(): cut to leave room for the terminator.</summary>
    public static void PutText(Span<byte> target, string value)
    {
        target.Clear();
        byte[] s = Encoding.UTF8.GetBytes(value);
        s.AsSpan(0, Math.Min(s.Length, target.Length - 1)).CopyTo(target);
    }

    public static void PutU32(Span<byte> t, uint v, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt32BigEndian(t, v); else BinaryPrimitives.WriteUInt32LittleEndian(t, v);
    }

    public static void PutU16(Span<byte> t, int v, bool bigEndian)
    {
        if (bigEndian) BinaryPrimitives.WriteUInt16BigEndian(t, (ushort)v); else BinaryPrimitives.WriteUInt16LittleEndian(t, (ushort)v);
    }

    public static uint U32(ReadOnlySpan<byte> s, bool bigEndian) => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(s) : BinaryPrimitives.ReadUInt32LittleEndian(s);
    public static int U16(ReadOnlySpan<byte> s, bool bigEndian) => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s) : BinaryPrimitives.ReadUInt16LittleEndian(s);

    public static Orientation ToOrientation(int v) => v switch
    {
        1 => Orientation.TopRight, 2 => Orientation.BottomLeft, 3 => Orientation.BottomRight, 4 => Orientation.LeftTop,
        5 => Orientation.RightTop, 6 => Orientation.LeftBottom, 7 => Orientation.RightBottom, _ => Orientation.TopLeft,
    };

    public static int FromOrientation(Orientation o) => o switch
    {
        Orientation.TopRight => 1, Orientation.BottomLeft => 2, Orientation.BottomRight => 3, Orientation.LeftTop => 4,
        Orientation.RightTop => 5, Orientation.LeftBottom => 6, Orientation.RightBottom => 7, _ => 0,
    };

    /// <summary>GetBytesPerRow(), without the 64-bit samples nobody writes.</summary>
    public static long RowBytes(long width, int samples, int bits, bool pad)
    {
        long n = width * samples;
        return (bits, pad) switch
        {
            (10, true) => 4 * ((n + 2) / 3),
            (12, true) => 2 * n,
            (16, false) => 2 * n,
            _ => 4 * ((n * bits + 31) / 32),
        };
    }
}
