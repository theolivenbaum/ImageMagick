using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MagickSharp.Operators.Drawing;

/// <summary>
/// A PostScript Type 1 font (.pfa, .pfb). FreeType hints these with the same engine as CFF outlines, so the font is
/// rewritten as an OpenType font with CFF outlines (<see cref="Type1Converter"/>) and takes that path from there.
/// </summary>
internal sealed class Type1Font
{
    private const int MaxGlyphs = 65000, MaxSubroutines = 65536;

    public string? FullName, FamilyName, FontName, Weight;
    public double ItalicAngle;
    public bool FixedPitch;
    public int UnderlinePosition = -100, UnderlineThickness = 50, UnitsPerEm = 1000;

    /// <summary>FontBBox rounded outwards.</summary>
    public int Left, Bottom, Right, Top;

    /// <summary>Operands of the Private dictionary by name, as numbers.</summary>
    public readonly Dictionary<string, double[]> Private = [];

    /// <summary>Glyph names; number 0 is .notdef.</summary>
    public readonly List<string> Names = [];

    /// <summary>Decrypted programs of the glyphs and the subroutines.</summary>
    public readonly List<ReadOnlyMemory<byte>> Programs = [];
    public readonly Dictionary<int, ReadOnlyMemory<byte>> Subroutines = [];

    public static bool Matches(ReadOnlySpan<byte> data) =>
        data.StartsWith("%!PS-AdobeFont"u8) || data.StartsWith("%!FontType"u8)
        || data.Length > 20 && data[0] == 0x80 && data[1] == 1 && (data[6..].StartsWith("%!PS-AdobeFont"u8) || data[6..].StartsWith("%!FontType"u8));

    /// <summary>Only the clear text part, which is all that listing fonts needs, when <paramref name="programs"/> is false.</summary>
    public static Type1Font Parse(byte[] data, bool programs = true)
    {
        if (!Matches(data)) throw new MagickException("not a Type 1 font");
        byte[] plain = data[0] == 0x80 ? JoinSegments(data) : data;
        Type1Font font = new();
        int split = plain.AsSpan().IndexOf("eexec"u8);
        font.ReadHeader(plain.AsSpan(0, split < 0 ? plain.Length : split));
        if (!programs) return font;
        if (split < 0) throw new MagickException("Type 1 font without an encrypted part");
        font.ReadPrivate(DecryptPrivate(plain.AsSpan(split + 5)));
        int zero = font.Names.IndexOf(".notdef");
        if (font.Names.Count == 0) throw new MagickException("Type 1 font without glyphs");
        if (zero > 0)
        {
            (font.Names[0], font.Names[zero]) = (font.Names[zero], font.Names[0]);
            (font.Programs[0], font.Programs[zero]) = (font.Programs[zero], font.Programs[0]);
        }
        else if (zero < 0)
        {
            // 0 500 hsbw endchar, as FreeType adds it.
            font.Names.Insert(0, ".notdef");
            font.Programs.Insert(0, new byte[] { 0x8B, 0xF7, 0xE1, 0x0D, 0x0E });
        }
        return font;
    }

    private static byte[] JoinSegments(ReadOnlySpan<byte> data)
    {
        byte[] result = new byte[data.Length];
        int length = 0;
        while (data.Length >= 6 && data[0] == 0x80 && data[1] is 1 or 2)
        {
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[2..]);
            data = data[6..];
            int take = (int)Math.Min(size, (uint)data.Length);
            data[..take].CopyTo(result.AsSpan(length));
            length += take;
            data = data[take..];
        }
        return result[..length];
    }

    private static byte[] DecryptPrivate(ReadOnlySpan<byte> s)
    {
        while (!s.IsEmpty && s[0] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') s = s[1..];
        if (s.Length < 4) throw new MagickException("Type 1 font is truncated");
        byte[] bytes;
        if (char.IsAsciiHexDigit((char)s[0]) && char.IsAsciiHexDigit((char)s[1]) && char.IsAsciiHexDigit((char)s[2]) && char.IsAsciiHexDigit((char)s[3]))
        {
            bytes = new byte[s.Length / 2 + 1];
            int n = 0;
            foreach (byte c in s)
            {
                if (!char.IsAsciiHexDigit((char)c))
                {
                    if (c is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') continue;
                    break;
                }
                int digit = c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
                bytes[n / 2] = (byte)(bytes[n / 2] << 4 | digit);
                n++;
            }
            bytes = bytes[..(n / 2)];
        }
        else bytes = s.ToArray();
        return Decrypt(bytes, 55665, 4);
    }

    private static byte[] Decrypt(ReadOnlySpan<byte> s, ushort key, int skip)
    {
        if (s.Length < skip) throw new MagickException("Type 1 font is truncated");
        byte[] plain = new byte[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            plain[i] = (byte)(s[i] ^ key >> 8);
            key = (ushort)((s[i] + key) * 52845 + 22719);
        }
        return plain[skip..];
    }

    private void ReadHeader(ReadOnlySpan<byte> s)
    {
        Scanner t = new(s);
        while (t.Next(out ReadOnlySpan<byte> token))
        {
            if (token.Length < 2 || token[0] != '/') continue;
            switch (Encoding.Latin1.GetString(token[1..]))
            {
                case "FullName": FullName ??= t.String(); break;
                case "FamilyName": FamilyName ??= t.String(); break;
                case "Weight": Weight ??= t.String(); break;
                case "ItalicAngle": ItalicAngle = t.Number(); break;
                case "isFixedPitch": FixedPitch = t.Next(out token) && token.SequenceEqual("true"u8); break;
                case "UnderlinePosition": UnderlinePosition = Whole(t.Number()); break;
                case "UnderlineThickness": UnderlineThickness = Whole(t.Number()); break;
                case "FontName":
                    if (t.Next(out token) && token.Length > 1 && token[0] == '/') FontName ??= Encoding.Latin1.GetString(token[1..]);
                    break;
                case "FontMatrix":
                {
                    double[] m = t.Array();
                    // Only the scale matters; FreeType derives the units per em from the vertical one.
                    if (m.Length >= 4 && double.Abs(m[3]) is > 1.0 / 65535 and < 1.0) UnitsPerEm = Whole(1.0 / Math.Abs(m[3]));
                    break;
                }
                case "FontBBox":
                {
                    double[] b = t.Array();
                    if (b.Length >= 4) (Left, Bottom, Right, Top) = (Whole(Math.Floor(b[0])), Whole(Math.Floor(b[1])), Whole(Math.Ceiling(b[2])), Whole(Math.Ceiling(b[3])));
                    break;
                }
            }
        }
    }

    private static int Whole(double v) => (int)Math.Clamp(Math.Round(v), short.MinValue, short.MaxValue);

    private void ReadPrivate(byte[] plain)
    {
        Scanner t = new(plain);
        int skip = 4;
        while (t.Next(out ReadOnlySpan<byte> token))
        {
            if (token.Length < 2 || token[0] != '/') continue;
            string key = Encoding.Latin1.GetString(token[1..]);
            switch (key)
            {
                case "lenIV": skip = Math.Clamp((int)t.Number(), -1, 64); break;
                case "BlueValues" or "OtherBlues" or "FamilyBlues" or "FamilyOtherBlues" or "StdHW" or "StdVW" or "StemSnapH" or "StemSnapV":
                    Private.TryAdd(key, t.Array());
                    break;
                case "BlueScale" or "BlueShift" or "BlueFuzz" or "LanguageGroup" or "ExpansionFactor": Private.TryAdd(key, [t.Number()]); break;
                case "ForceBold": Private.TryAdd(key, [t.Next(out token) && token.SequenceEqual("true"u8) ? 1.0 : 0.0]); break;
                case "Subrs": ReadSubroutines(ref t, plain, skip); break;
                case "CharStrings":
                    ReadGlyphs(ref t, plain, skip);
                    if (Names.Count > 0) return;
                    break;
            }
        }
    }

    private void ReadSubroutines(ref Scanner t, byte[] plain, int skip)
    {
        if (Subroutines.Count > 0) return;
        int count = (int)Math.Clamp(t.Number(), 0, MaxSubroutines);
        for (int done = 0; done < count;)
        {
            if (!t.Peek(out ReadOnlySpan<byte> token)) return;
            if (token.SequenceEqual("array"u8) || token.SequenceEqual("NP"u8) || token.SequenceEqual("|"u8) || token.SequenceEqual("noaccess"u8)
                || token.SequenceEqual("put"u8) || token.SequenceEqual("readonly"u8))
            {
                t.Next(out _);
                continue;
            }
            if (!token.SequenceEqual("dup"u8)) return;
            t.Next(out _);
            int index = (int)t.Number();
            if (!Binary(ref t, plain, skip, out ReadOnlyMemory<byte> program)) return;
            if ((uint)index < MaxSubroutines) Subroutines.TryAdd(index, program);
            done++;
        }
    }

    private void ReadGlyphs(ref Scanner t, byte[] plain, int skip)
    {
        int declared = (int)t.Number();
        HashSet<string> seen = [];
        while (Names.Count < MaxGlyphs && t.Next(out ReadOnlySpan<byte> token))
        {
            if (token.SequenceEqual("end"u8) && (Names.Count > 0 || declared == 0)) return;
            if (token.Length < 2 || token[0] != '/') continue;
            string name = Encoding.Latin1.GetString(token[1..]);
            if (!Binary(ref t, plain, skip, out ReadOnlyMemory<byte> program)) return;
            if (!seen.Add(name)) continue;
            Names.Add(name);
            Programs.Add(program);
        }
    }

    /// <summary>"length RD bytes".</summary>
    private static bool Binary(ref Scanner t, byte[] plain, int skip, out ReadOnlyMemory<byte> program)
    {
        program = default;
        int length = (int)t.Number();
        if (!t.Next(out _) || length < 0 || t.Position + 1L + length > plain.Length) return false;
        ReadOnlyMemory<byte> bytes = plain.AsMemory(t.Position + 1, length);
        t.Position += 1 + length;
        if (skip >= 0 && length < skip) return false;
        program = skip < 0 ? bytes : Decrypt(bytes.Span, 4330, skip);
        return true;
    }

    /// <summary>PostScript tokens: names with their slash, numbers, words, and delimiters one by one.</summary>
    private ref struct Scanner(ReadOnlySpan<byte> text)
    {
        private readonly ReadOnlySpan<byte> _s = text;
        public int Position;

        private static bool Blank(byte c) => c is 0 or 9 or 10 or 12 or 13 or 32;
        private static bool Delimiter(byte c) => c is (byte)'(' or (byte)')' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%' or (byte)'<' or (byte)'>';

        public bool Peek(out ReadOnlySpan<byte> token)
        {
            int at = Position;
            bool any = Next(out token);
            Position = at;
            return any;
        }

        public bool Next(out ReadOnlySpan<byte> token)
        {
            token = default;
            while (Position < _s.Length)
            {
                byte c = _s[Position];
                if (Blank(c)) Position++;
                else if (c == '%') while (Position < _s.Length && _s[Position] is not (10 or 13)) Position++;
                else break;
            }
            if (Position >= _s.Length) return false;
            int start = Position++;
            if (_s[start] == '(')
            {
                for (int depth = 1; depth > 0 && Position < _s.Length; Position++)
                    if (_s[Position] == '\\') Position++;
                    else if (_s[Position] == '(') depth++;
                    else if (_s[Position] == ')') depth--;
                Position = Math.Min(Position, _s.Length);
            }
            else if (_s[start] == '/' || !Delimiter(_s[start]))
                while (Position < _s.Length && !Blank(_s[Position]) && !Delimiter(_s[Position])) Position++;
            token = _s[start..Position];
            return true;
        }

        public double Number() => Next(out ReadOnlySpan<byte> t) ? Value(t) : 0;

        private static double Value(ReadOnlySpan<byte> t)
        {
            int radix = t.IndexOf((byte)'#');
            if (radix > 0) return 0;
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? v : 0;
        }

        /// <summary>A number, or numbers in brackets or braces.</summary>
        public double[] Array()
        {
            if (!Next(out ReadOnlySpan<byte> t)) return [];
            if (t[0] is not ((byte)'[' or (byte)'{')) return [Value(t)];
            List<double> v = [];
            while (v.Count < 64 && Next(out t) && t[0] is not ((byte)']' or (byte)'}')) v.Add(Value(t));
            return [.. v];
        }

        public string? String()
        {
            if (!Next(out ReadOnlySpan<byte> t) || t.Length < 2 || t[0] != '(') return null;
            StringBuilder b = new();
            t = t[1..^1];
            for (int i = 0; i < t.Length; i++)
            {
                if (t[i] == '\\' && i + 1 < t.Length) i++;
                b.Append((char)t[i]);
            }
            return b.ToString();
        }
    }
}
