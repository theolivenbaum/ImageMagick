using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace MagickSharp.Operators.Drawing;

/// <summary>Writes a <see cref="Type1Font"/> as an OpenType font with CFF outlines, keeping the stem hints.</summary>
internal static class Type1Converter
{
    /// <summary>The characters of Adobe's standard encoding in order; the CFF string identifiers 1 to 149.</summary>
    private static readonly string[] Standard = """
        space exclam quotedbl numbersign dollar percent ampersand quoteright parenleft parenright asterisk plus comma hyphen
        period slash zero one two three four five six seven eight nine colon semicolon less equal greater question at A B C D
        E F G H I J K L M N O P Q R S T U V W X Y Z bracketleft backslash bracketright asciicircum underscore quoteleft a b c
        d e f g h i j k l m n o p q r s t u v w x y z braceleft bar braceright asciitilde exclamdown cent sterling fraction
        yen florin section currency quotesingle quotedblleft guillemotleft guilsinglleft guilsinglright fi fl endash dagger
        daggerdbl periodcentered paragraph bullet quotesinglbase quotedblbase quotedblright guillemotright ellipsis
        perthousand questiondown grave acute circumflex tilde macron breve dotaccent dieresis ring cedilla hungarumlaut
        ogonek caron emdash AE ordfeminine Lslash Oslash OE ordmasculine ae dotlessi lslash oslash oe germandbls
        """.Split([' ', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);

    private const int CustomStrings = 391;

    /// <summary>The name of a character code in Adobe's standard encoding.</summary>
    private static string StandardName(int code) => code switch
    {
        >= 32 and <= 126 => Standard[code - 32],
        >= 161 and <= 175 => Standard[95 + code - 161],
        >= 177 and <= 180 => Standard[110 + code - 177],
        >= 182 and <= 189 => Standard[114 + code - 182],
        191 => Standard[122],
        >= 193 and <= 200 => Standard[123 + code - 193],
        202 or 203 => Standard[131 + code - 202],
        >= 205 and <= 208 => Standard[133 + code - 205],
        225 => "AE", 227 => "ordfeminine", 232 => "Lslash", 233 => "Oslash", 234 => "OE", 235 => "ordmasculine", 241 => "ae",
        245 => "dotlessi", 248 => "lslash", 249 => "oslash", 250 => "oe", 251 => "germandbls",
        _ => "",
    };

    /// <param name="composites">
    /// The parts of accented glyphs. The accent becomes a glyph of its own at its final place, because its stems have to be
    /// hinted there, and separately from the stems of the letter.
    /// </param>
    public static byte[] ToOpenType(Type1Font font, out int maxAdvance, out Dictionary<int, (int Letter, int Accent)> composites)
    {
        int count = font.Names.Count;
        List<byte[]> programs = new(count);
        int[] advances = new int[count];
        CharstringConverter converter = new(font);
        composites = [];
        for (int i = 0; i < count; i++) programs.Add(converter.Convert(i, 0, 0, out advances[i]));
        for (int i = 0; i < count && programs.Count < ushort.MaxValue; i++)
        {
            if (converter.Accent(i) is not { } a) continue;
            int letter = font.Names.IndexOf(StandardName(a.Letter)), accent = font.Names.IndexOf(StandardName(a.Accent));
            if (letter < 0 || accent < 0) continue;
            composites[i] = (letter, programs.Count);
            programs.Add(converter.Convert(accent, a.X, a.Y, out _));
        }
        maxAdvance = advances.Max();
        count = programs.Count;
        Array.Resize(ref advances, count);

        byte[] cff = WriteCff(font, programs);
        byte[] head = new byte[54], hhea = new byte[36], maxp = new byte[6], hmtx = new byte[count * 4], post = new byte[32];
        U32(head, 0, 0x00010000);
        U32(head, 12, 0x5F0F3CF5);
        U16(head, 18, font.UnitsPerEm);
        (int Offset, int Value)[] box = [(36, font.Left), (38, font.Bottom), (40, font.Right), (42, font.Top)];
        foreach ((int offset, int value) in box) U16(head, offset, value);
        U32(hhea, 0, 0x00010000);
        U16(hhea, 4, font.Top);
        U16(hhea, 6, font.Bottom);
        U16(hhea, 10, maxAdvance);
        U16(hhea, 34, count);
        U32(maxp, 0, 0x00005000);
        U16(maxp, 4, count);
        for (int i = 0; i < count; i++) U16(hmtx, i * 4, advances[i]);
        U32(post, 0, 0x00030000);
        return Assemble([("CFF ", cff), ("cmap", WriteMap(font)), ("head", head), ("hhea", hhea), ("hmtx", hmtx), ("maxp", maxp), ("post", post)]);
    }

    private static void U16(Span<byte> s, int at, int v) => BinaryPrimitives.WriteUInt16BigEndian(s[at..], (ushort)v);
    private static void U32(Span<byte> s, int at, long v) => BinaryPrimitives.WriteUInt32BigEndian(s[at..], (uint)v);

    private static byte[] Assemble((string Tag, byte[] Data)[] tables)
    {
        int offset = 12 + 16 * tables.Length;
        byte[] file = new byte[offset + tables.Sum(static t => (t.Data.Length + 3) & ~3)];
        Encoding.ASCII.GetBytes("OTTO", file);
        U16(file, 4, tables.Length);
        for (int i = 0; i < tables.Length; i++)
        {
            int record = 12 + 16 * i;
            Encoding.ASCII.GetBytes(tables[i].Tag, file.AsSpan(record));
            U32(file, record + 8, offset);
            U32(file, record + 12, tables[i].Data.Length);
            tables[i].Data.CopyTo(file, offset);
            offset += (tables[i].Data.Length + 3) & ~3;
        }
        return file;
    }

    private static byte[] WriteMap(Type1Font font)
    {
        SortedDictionary<int, int> map = GlyphNames.Map(font.Names);
        byte[] t = new byte[12 + 16 + map.Count * 12];
        U16(t, 2, 1);
        U16(t, 4, 3);
        U16(t, 6, 10);
        U32(t, 8, 12);
        U16(t, 12, 12);
        U32(t, 16, t.Length - 12);
        U32(t, 24, map.Count);
        int at = 28;
        foreach ((int code, int glyph) in map)
        {
            U32(t, at, code);
            U32(t, at + 4, code);
            U32(t, at + 8, glyph);
            at += 12;
        }
        return t;
    }

    private static byte[] WriteCff(Type1Font font, List<byte[]> programs)
    {
        List<byte[]> strings = [];
        byte[] charset = new byte[1 + 2 * (programs.Count - 1)];
        for (int i = 1; i < programs.Count; i++)
        {
            string text = i < font.Names.Count ? font.Names[i] : $"accent{i}";
            int id = Array.IndexOf(Standard, text) + 1;
            if (id == 0)
            {
                id = CustomStrings + strings.Count;
                strings.Add(Encoding.Latin1.GetBytes(text));
            }
            U16(charset, 2 * i - 1, id);
        }

        ArrayBufferWriter<byte> hints = new();
        foreach ((string key, byte[] op) in PrivateOperators)
        {
            if (!font.Private.TryGetValue(key, out double[]? v) || v.Length == 0) continue;
            bool deltas = key is "BlueValues" or "OtherBlues" or "FamilyBlues" or "FamilyOtherBlues" or "StemSnapH" or "StemSnapV";
            double last = 0;
            foreach (double x in v.AsSpan(0, Math.Min(v.Length, 14)))
            {
                DictNumber(hints, deltas ? x - last : x);
                last = x;
            }
            hints.Write(op);
        }

        // Offsets in the top dictionary always take five bytes, so its size is known before they are.
        byte[] header = [1, 0, 4, 4];
        byte[] name = Index([Encoding.ASCII.GetBytes("Type1")]), custom = Index(strings), globals = Index([]), glyphs = Index(programs);
        int top = Index([Top(0, 0, 0)]).Length;
        int charsetAt = header.Length + name.Length + top + custom.Length + globals.Length;
        int glyphsAt = charsetAt + charset.Length, privateAt = glyphsAt + glyphs.Length;
        return [.. header, .. name, .. Index([Top(charsetAt, glyphsAt, privateAt)]), .. custom, .. globals, .. charset, .. glyphs, .. hints.WrittenSpan];

        byte[] Top(int charsetOffset, int glyphOffset, int privateOffset)
        {
            ArrayBufferWriter<byte> w = new();
            if (font.UnitsPerEm != 1000)
            {
                foreach (double v in (ReadOnlySpan<double>)[1.0 / font.UnitsPerEm, 0, 0, 1.0 / font.UnitsPerEm, 0, 0]) DictNumber(w, v);
                w.Write<byte>([12, 7]);
            }
            DictOffset(w, charsetOffset);
            w.Write<byte>([15]);
            DictOffset(w, glyphOffset);
            w.Write<byte>([17]);
            DictOffset(w, hints.WrittenCount);
            DictOffset(w, privateOffset);
            w.Write<byte>([18]);
            return w.WrittenSpan.ToArray();
        }
    }

    private static readonly (string Key, byte[] Operator)[] PrivateOperators =
    [
        ("BlueValues", [6]), ("OtherBlues", [7]), ("FamilyBlues", [8]), ("FamilyOtherBlues", [9]), ("StdHW", [10]), ("StdVW", [11]),
        ("BlueScale", [12, 9]), ("BlueShift", [12, 10]), ("BlueFuzz", [12, 11]), ("StemSnapH", [12, 12]), ("StemSnapV", [12, 13]),
        ("ForceBold", [12, 14]), ("LanguageGroup", [12, 17]), ("ExpansionFactor", [12, 18]),
    ];

    private static void DictOffset(ArrayBufferWriter<byte> w, int v)
    {
        Span<byte> s = w.GetSpan(5);
        s[0] = 29;
        BinaryPrimitives.WriteInt32BigEndian(s[1..], v);
        w.Advance(5);
    }

    private static void DictNumber(ArrayBufferWriter<byte> w, double v)
    {
        if (v == Math.Floor(v) && Math.Abs(v) < int.MaxValue)
        {
            DictOffset(w, (int)v);
            return;
        }
        // Nibbles: digits, a = '.', b = 'E', c = 'E-', e = '-', f = end.
        string text = v.ToString("G9", CultureInfo.InvariantCulture).Replace("E-", "c").Replace("E+", "b").Replace("E", "b").Replace('.', 'a').Replace('-', 'e') + "f";
        if (text.Length % 2 != 0) text += "f";
        w.Write<byte>([30]);
        w.Write(System.Convert.FromHexString(text));
    }

    private static byte[] Index(List<byte[]> items)
    {
        if (items.Count == 0) return [0, 0];
        byte[] index = new byte[3 + 4 * (items.Count + 1) + items.Sum(static i => i.Length)];
        U16(index, 0, items.Count);
        index[2] = 4;
        int at = 3 + 4 * (items.Count + 1), offset = 1;
        for (int i = 0; i < items.Count; i++)
        {
            U32(index, 3 + 4 * i, offset);
            items[i].CopyTo(index, at);
            at += items[i].Length;
            offset += items[i].Length;
        }
        U32(index, 3 + 4 * items.Count, offset);
        return index;
    }

    /// <summary>
    /// Runs Type 1 charstrings and writes them as Type 2: subroutines and flex are expanded, and every set of stems between
    /// two hint replacements becomes a mask over the list of all stems. Coordinates are 16.16.
    /// </summary>
    private sealed class CharstringConverter(Type1Font font)
    {
        private const int MaxSteps = 200_000, MaxStems = 96, MaxDepth = 16;

        private readonly List<int> _stack = [], _results = [];
        private readonly List<(bool Vertical, int At, int Size)> _stems = [];
        private readonly List<(int Stem, int Group)> _uses = [];

        /// <summary>Path operators with their arguments (relative) and the hint group in force.</summary>
        private readonly List<(byte Operator, int Group, int[] Arguments)> _path = [];
        private readonly List<(int X, int Y)> _flex = [];
        private int _x, _y, _fromX, _fromY, _bearingX, _bearingY, _advance, _group, _firstOfGroup, _steps;
        private bool _separate, _flexing, _ended, _bigNumber;
        private readonly Dictionary<int, (int X, int Y, int Letter, int Accent)> _accents = [];
        private (int X, int Y, int Letter, int Accent)? _accent;

        /// <summary>The accent of a glyph that has been converted, and where it goes.</summary>
        public (int X, int Y, int Letter, int Accent)? Accent(int glyph) => _accents.TryGetValue(glyph, out var a) ? a : null;

        /// <summary>Converts one glyph, moved by 16.16 distances.</summary>
        public byte[] Convert(int glyph, int moveX, int moveY, out int advance)
        {
            _separate = true;
            Convert(glyph, moveX, moveY);
            if (_stems.Count > MaxStems)
            {
                _separate = false;
                Convert(glyph, moveX, moveY);
            }
            if (_accent is { } a) _accents[glyph] = a;
            advance = (int)Math.Clamp((_advance + 0x8000L) >> 16, short.MinValue, short.MaxValue);
            return Write();
        }

        private void Convert(int glyph, int moveX, int moveY)
        {
            _stack.Clear();
            _results.Clear();
            _stems.Clear();
            _uses.Clear();
            _path.Clear();
            _flex.Clear();
            (_x, _y, _fromX, _fromY, _bearingX, _bearingY, _advance, _group, _steps) = (moveX, moveY, 0, 0, moveX, moveY, 0, 0, 0);
            _firstOfGroup = 0;
            (_flexing, _ended, _bigNumber, _accent) = (false, false, false, null);
            try
            {
                Run(font.Programs[glyph].Span, 0);
            }
            catch (MagickException)
            {
                // A broken glyph is empty, as when FreeType fails to load it.
                _path.Clear();
                _accent = null;
            }
        }

        private static MagickException Bad() => new("malformed Type 1 charstring");

        private void Run(ReadOnlySpan<byte> s, int depth)
        {
            if (depth > MaxDepth) throw Bad();
            while (!s.IsEmpty && !_ended)
            {
                if (++_steps > MaxSteps) throw Bad();
                int op = s[0];
                s = s[1..];
                if (op >= 32)
                {
                    int need = op < 247 ? 0 : op < 255 ? 1 : 4;
                    if (s.Length < need) throw Bad();
                    int v = op < 247 ? op - 139 : op < 251 ? (op - 247) * 256 + s[0] + 108 : op < 255 ? -(op - 251) * 256 - s[0] - 108
                        : BinaryPrimitives.ReadInt32BigEndian(s);
                    s = s[need..];
                    if (_stack.Count >= 256) throw Bad();
                    // Numbers outside of 16 bits are only valid as the dividend of the "div" that follows.
                    if (v is > 32000 or < -32000) _bigNumber = true;
                    _stack.Add(_bigNumber ? v : v << 16);
                    continue;
                }
                if (op == 12)
                {
                    if (s.IsEmpty) throw Bad();
                    op = 32 + s[0];
                    s = s[1..];
                }
                switch (op)
                {
                    case 10:
                    {
                        int number = Pop() >> 16;
                        if (!font.Subroutines.TryGetValue(number, out ReadOnlyMemory<byte> program)) throw Bad();
                        Run(program.Span, depth + 1);
                        continue;
                    }
                    case 11: return;
                    case 32 + 12:
                    {
                        int divisor = Pop(), dividend = Pop();
                        _bigNumber = false;
                        _stack.Add(FixedPoint.Divide(dividend, divisor));
                        continue;
                    }
                    case 32 + 16: CallOther(); continue;
                    case 32 + 17:
                        if (_results.Count == 0) throw Bad();
                        _stack.Add(_results[^1]);
                        _results.RemoveAt(_results.Count - 1);
                        continue;
                }
                Execute(op);
                _stack.Clear();
            }
        }

        private int Pop()
        {
            if (_stack.Count == 0) throw Bad();
            int v = _stack[^1];
            _stack.RemoveAt(_stack.Count - 1);
            return v;
        }

        private void CallOther()
        {
            int number = Pop() >> 16, count = Pop() >> 16;
            if ((uint)count > _stack.Count) throw Bad();
            int from = _stack.Count - count;
            _results.Clear();
            switch (number)
            {
                case 0 when count == 3:
                    if (_flex.Count == 7)
                        for (int i = 1; i < 7; i += 3) Curve(_flex[i], _flex[i + 1], _flex[i + 2]);
                    _flexing = false;
                    _results.AddRange([_y, _x]);
                    break;
                case 1:
                    _flexing = true;
                    _flex.Clear();
                    break;
                case 2:
                    if (_flex.Count < 7) _flex.Add((_x, _y));
                    break;
                case 3 when count == 1:
                    _group++;
                    _firstOfGroup = _separate ? _stems.Count : 0;
                    _results.Add(_stack[from]);
                    break;
                case 12 or 13: break;
                default:
                    for (int i = _stack.Count - 1; i >= from; i--) _results.Add(_stack[i]);
                    break;
            }
            _stack.RemoveRange(from, count);
        }

        private int this[int i] => i < _stack.Count ? _stack[i] : throw Bad();

        private void Execute(int op)
        {
            switch (op)
            {
                case 1: Stem(false, 0); break;
                case 3: Stem(true, 0); break;
                case 32 + 1: Stem(true, 0); Stem(true, 2); Stem(true, 4); break;
                case 32 + 2: Stem(false, 0); Stem(false, 2); Stem(false, 4); break;
                case 4: Move(0, this[0]); break;
                case 21: Move(this[0], this[1]); break;
                case 22: Move(this[0], 0); break;
                case 5: Line(this[0], this[1]); break;
                case 6: Line(this[0], 0); break;
                case 7: Line(0, this[0]); break;
                case 8: Curve(this[0], this[1], this[2], this[3], this[4], this[5]); break;
                case 30: Curve(0, this[0], this[1], this[2], this[3], 0); break;
                case 31: Curve(this[0], 0, this[1], this[2], 0, this[3]); break;
                case 13:
                    _bearingX = unchecked(_bearingX + this[0]);
                    _advance = this[1];
                    _x = unchecked(_x + this[0]);
                    break;
                case 32 + 7:
                    _advance = this[2];
                    (_bearingX, _bearingY) = unchecked((_bearingX + this[0], _bearingY + this[1]));
                    (_x, _y) = unchecked((_x + this[0], _y + this[1]));
                    break;
                case 32 + 6:
                    // asb adx ady bchar achar; the accent is placed relative to the side bearings.
                    _accent = (unchecked(this[1] - this[0] + _bearingX), this[2], this[3] >> 16, this[4] >> 16);
                    _ended = true;
                    break;
                case 14: _ended = true; break;
                case 32 + 33: (_x, _y) = (this[0], this[1]); break;
                case 9 or 32 or 15: break;
                default: throw Bad();
            }
        }

        /// <remarks>
        /// The hinter reuses the position of a stem it has placed before, but in Type 1 a hint replacement forgets the stems.
        /// Hence every group has stems of its own, as long as there is room for them.
        /// </remarks>
        private void Stem(bool vertical, int at)
        {
            (bool, int, int) stem = (vertical, unchecked(this[at] + (vertical ? _bearingX : _bearingY)), this[at + 1]);
            int i = _stems.IndexOf(stem, Math.Min(_firstOfGroup, _stems.Count));
            if (i < 0)
            {
                i = _stems.Count;
                _stems.Add(stem);
            }
            _uses.Add((i, _group));
        }

        private void Move(int dx, int dy)
        {
            (_x, _y) = unchecked((_x + dx, _y + dy));
            if (!_flexing) Add(21, [Dx(_x), Dy(_y)]);
        }

        private int Dx(int x)
        {
            int d = unchecked(x - _fromX);
            _fromX = x;
            return d;
        }

        private int Dy(int y)
        {
            int d = unchecked(y - _fromY);
            _fromY = y;
            return d;
        }

        private void Line(int dx, int dy)
        {
            (_x, _y) = unchecked((_x + dx, _y + dy));
            Add(5, [Dx(_x), Dy(_y)]);
        }

        private void Curve(int a, int b, int c, int d, int e, int f)
        {
            unchecked
            {
                (int x, int y) = (_x + a + c, _y + b + d);
                Curve((_x + a, _y + b), (x, y), (x + e, y + f));
            }
        }

        private void Curve((int X, int Y) a, (int X, int Y) b, (int X, int Y) c)
        {
            Add(8, [Dx(a.X), Dy(a.Y), Dx(b.X), Dy(b.Y), Dx(c.X), Dy(c.Y)]);
            (_x, _y) = c;
        }

        private void Add(byte op, int[] arguments) => _path.Add((op, _group, arguments));

        private byte[] Write()
        {
            ArrayBufferWriter<byte> w = new();
            Number(_advance);
            // Horizontal stems come first in the masks.
            int[] order = new int[_stems.Count];
            int stems = 0;
            bool replaced = _group > 0;
            if (_stems.Count <= MaxStems)
                foreach (bool vertical in (ReadOnlySpan<bool>)[false, true])
                {
                    int edge = 0, first = stems;
                    for (int i = 0; i < _stems.Count; i++)
                    {
                        if (_stems[i].Vertical != vertical) continue;
                        order[i] = stems++;
                        Number(unchecked(_stems[i].At - edge));
                        Number(_stems[i].Size);
                        edge = unchecked(_stems[i].At + _stems[i].Size);
                        // An operator takes at most 48 operands.
                        if ((stems - first) % 20 == 0) Finish();
                    }
                    if ((stems - first) % 20 != 0) Finish();

                    void Finish()
                    {
                        w.Write<byte>([(byte)((vertical, replaced) switch { (false, false) => 1, (true, false) => 3, (false, true) => 18, _ => 23 })]);
                    }
                }
            int current = -1;
            Span<byte> mask = stackalloc byte[MaxStems / 8];
            foreach ((byte op, int group, int[] arguments) in _path)
            {
                if (replaced && stems > 0 && group != current)
                {
                    current = group;
                    mask.Clear();
                    foreach ((int stem, int used) in _uses)
                        if (used == group) mask[order[stem] >> 3] |= (byte)(0x80 >> (order[stem] & 7));
                    w.Write<byte>([19]);
                    w.Write(mask[..((stems + 7) >> 3)]);
                }
                foreach (int v in arguments) Number(v);
                w.Write<byte>([op]);
            }
            w.Write<byte>([14]);
            return w.WrittenSpan.ToArray();

            void Number(int v)
            {
                Span<byte> s = w.GetSpan(5);
                if ((v & 0xFFFF) == 0)
                {
                    s[0] = 28;
                    BinaryPrimitives.WriteInt16BigEndian(s[1..], (short)(v >> 16));
                    w.Advance(3);
                    return;
                }
                s[0] = 255;
                BinaryPrimitives.WriteInt32BigEndian(s[1..], v);
                w.Advance(5);
            }
        }
    }
}
