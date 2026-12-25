// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MagickSharp.Coders.JpegXl;

/// <summary>The compact coding of ICC profiles in a codestream.</summary>
internal static partial class JxlIcc
{
    private const int HeaderSize = 128;
    internal const int Contexts = 41;

    private static readonly string[] Tags =
    [
        "cprt", "wtpt", "bkpt", "rXYZ", "gXYZ", "bXYZ", "kXYZ", "rTRC", "gTRC", "bTRC", "kTRC", "chad", "desc", "chrm", "dmnd", "dmdd", "lumi",
    ];
    private static readonly string[] Types = ["XYZ ", "desc", "text", "mluc", "para", "curv", "sf32", "gbd "];

    internal static byte[] Read(ref JxlBitReader br)
    {
        ulong size = br.U64();
        if (size > 268435456) throw CoderSupport.Corrupt("ICC profile size");
        JxlHistograms code = JxlHistograms.Decode(ref br, Contexts);
        JxlSymbolReader reader = new(code, ref br);
        List<byte> data = [];
        long start = br.BitsConsumed;
        for (int i = 0; i < (int)size; i++)
        {
            data.Add((byte)reader.Read(Context(i, i > 0 ? data[i - 1] : (byte)0, i > 1 ? data[i - 2] : (byte)0), ref br));
            if ((i & 0xFFFF) != 0) continue;
            br.Check();
            // Nothing sensible compresses this well.
            if (i > 0 && i > (br.BitsConsumed - start) / 8f * 256) throw CoderSupport.Corrupt("ICC profile");
        }
        br.Check();
        reader.Finish();
        return Unpredict(data.ToArray());
    }

    internal static int Context(int i, byte b1, byte b2)
    {
        if (i <= 128) return 0;
        return 1 + Kind1(b1) + Kind2(b2) * 8;

        static int Kind1(byte b) => char.IsAsciiLetter((char)b) ? 0 : char.IsAsciiDigit((char)b) || b is (byte)'.' or (byte)',' ? 1
            : b == 0 ? 2 : b == 1 ? 3 : b < 16 ? 4 : b == 255 ? 6 : b > 240 ? 5 : 7;
        static int Kind2(byte b) => char.IsAsciiLetter((char)b) ? 0 : char.IsAsciiDigit((char)b) || b is (byte)'.' or (byte)',' ? 1
            : b < 16 ? 2 : b > 240 ? 3 : 4;
    }

    private ref struct Cursor(ReadOnlySpan<byte> data, int position, int end)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        internal int Position = position;
        internal readonly bool AtEnd => Position >= end;

        internal byte Byte() => Take(1)[0];

        internal ReadOnlySpan<byte> Take(uint count)
        {
            if (count > (uint)Math.Max(0, end - Position)) throw CoderSupport.Corrupt("ICC profile");
            Position += (int)count;
            return _data.Slice(Position - (int)count, (int)count);
        }

        internal uint VarInt()
        {
            ulong v = 0;
            for (int shift = 0; shift <= 56; shift += 7)
            {
                byte b = Byte();
                v |= (ulong)(b & 127) << shift;
                if (b < 128) break;
            }
            return v > uint.MaxValue ? throw CoderSupport.Corrupt("ICC profile") : (uint)v;
        }
    }

    internal static byte[] PredictedHeader(uint size)
    {
        byte[] h = new byte[HeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(h, size);
        h[8] = 4;
        "mntrRGB XYZ "u8.CopyTo(h.AsSpan(12));
        "acsp"u8.CopyTo(h.AsSpan(36));
        (h[70], h[71], h[73], h[78], h[79]) = (246, 214, 1, 211, 45);
        return h;
    }

    /// <summary>Refines the prediction of byte <paramref name="i"/> from the bytes before it.</summary>
    internal static void PredictHeader(ReadOnlySpan<byte> icc, Span<byte> header, int i)
    {
        if (i == 8) icc[4..8].CopyTo(header[80..]);
        if (i == 41 && icc[40] == 'A') "PPL"u8.CopyTo(header[41..]);
        if (i == 41 && icc[40] == 'M') "SFT"u8.CopyTo(header[41..]);
        if (i == 42 && icc[40] == 'S' && icc[41] == 'G') "I "u8.CopyTo(header[42..]);
        if (i == 42 && icc[40] == 'S' && icc[41] == 'U') "NW"u8.CopyTo(header[42..]);
    }

    private static byte[] Unpredict(byte[] encoded)
    {
        Cursor data = new(encoded, 0, encoded.Length);
        uint size = data.VarInt(), commandSize = data.VarInt();
        if (size + 65536L < encoded.Length) throw CoderSupport.Corrupt("ICC profile");
        Cursor commands = new(encoded, data.Position, encoded.Length);
        commands.Take(commandSize);
        int commandEnd = commands.Position;
        commands = new(encoded, data.Position, commandEnd);
        data.Position = commandEnd;

        List<byte> result = [];
        byte[] header = PredictedHeader(size);
        Span<byte> start = stackalloc byte[HeaderSize];
        for (int i = 0; i < HeaderSize; i++)
        {
            if (i == size) return End(result, ref commands, ref data);
            PredictHeader(start, header, i);
            start[i] = (byte)(data.Byte() + header[i]);
            result.Add(start[i]);
        }
        if (size == HeaderSize) return End(result, ref commands, ref data);

        uint tags = commands.VarInt();
        if (tags != 0) ReadTags(result, tags - 1, size, ref commands, ref data);
        while (!commands.AtEnd)
        {
            byte command = commands.Byte();
            switch (command)
            {
                case 1: result.AddRange(data.Take(commands.VarInt())); break;
                case 2: result.AddRange(Shuffle(data.Take(commands.VarInt()), 2)); break;
                case 3: result.AddRange(Shuffle(data.Take(commands.VarInt()), 4)); break;
                case 4: Predict(result, ref commands, ref data); break;
                case 10:
                    result.AddRange("XYZ \0\0\0\0"u8);
                    result.AddRange(data.Take(12));
                    break;
                case >= 16 and < 24:
                    AddTag(result, Types[command - 16]);
                    result.AddRange("\0\0\0\0"u8);
                    break;
                default: throw CoderSupport.Corrupt("ICC profile");
            }
            if (result.Count > size) throw CoderSupport.Corrupt("ICC profile");
        }
        if (result.Count != size) throw CoderSupport.Corrupt("ICC profile");
        return End(result, ref commands, ref data);

        static byte[] End(List<byte> result, ref Cursor commands, ref Cursor data)
            => commands.AtEnd && data.AtEnd ? result.ToArray() : throw CoderSupport.Corrupt("ICC profile");
    }

    private static void AddTag(List<byte> result, string tag) { foreach (char c in tag) result.Add((byte)c); }

    private static void AddU32(List<byte> result, uint v) => result.AddRange([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);

    private static void ReadTags(List<byte> result, uint count, uint size, ref Cursor commands, ref Cursor data)
    {
        AddU32(result, count);
        ulong previousStart = HeaderSize + count * 12UL, previousSize = 0;
        while (!commands.AtEnd)
        {
            if (result.Count > size) throw CoderSupport.Corrupt("ICC profile");
            byte command = commands.Byte();
            int code = command & 63;
            if (code == 0) break;
            string tag = code switch
            {
                1 => Encoding.Latin1.GetString(data.Take(4)),
                2 => "rTRC",
                3 => "rXYZ",
                _ => code - 4 < Tags.Length ? Tags[code - 4] : throw CoderSupport.Corrupt("ICC profile"),
            };
            AddTag(result, tag);
            ulong tagSize = tag is "rXYZ" or "gXYZ" or "bXYZ" or "kXYZ" or "wtpt" or "bkpt" or "lumi" ? 20 : previousSize;
            ulong tagStart = (command & 64) != 0 ? commands.VarInt() : previousStart + previousSize;
            AddU32(result, Check(tagStart));
            if ((command & 128) != 0) tagSize = commands.VarInt();
            AddU32(result, Check(tagSize));
            (previousStart, previousSize) = (tagStart, tagSize);
            if (code == 2)
            {
                Repeat("gTRC", tagStart);
                Repeat("bTRC", tagStart);
            }
            else if (code == 3)
            {
                Repeat("gXYZ", tagStart + tagSize);
                Repeat("bXYZ", tagStart + tagSize * 2);
            }

            void Repeat(string name, ulong at)
            {
                AddTag(result, name);
                AddU32(result, Check(at));
                AddU32(result, (uint)tagSize);
            }
        }

        static uint Check(ulong v) => v > uint.MaxValue ? throw CoderSupport.Corrupt("ICC profile") : (uint)v;
    }

    /// <summary>Undoes the split of numbers into planes of bytes.</summary>
    private static byte[] Shuffle(ReadOnlySpan<byte> data, int width)
    {
        byte[] result = new byte[data.Length];
        int height = (data.Length + width - 1) / width, s = 0, j = 0;
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = data[j];
            j += height;
            if (j >= data.Length) j = ++s;
        }
        return result;
    }

    private static void Predict(List<byte> result, ref Cursor commands, ref Cursor data)
    {
        byte flags = commands.Byte();
        int width = (flags & 3) + 1, order = flags >> 2 & 3;
        if (width == 3 || order == 3) throw CoderSupport.Corrupt("ICC profile");
        uint stride = (flags & 16) != 0 ? commands.VarInt() : (uint)width;
        if (stride < width || result.Count == 0 || result.Count - 1 >> 2 < stride) throw CoderSupport.Corrupt("ICC profile");
        ReadOnlySpan<byte> bytes = data.Take(commands.VarInt());
        if (width > 1) bytes = Shuffle(bytes, width);
        int start = result.Count, step = (int)stride;
        for (int i = 0; i < bytes.Length; i++)
        {
            int at = start + (i & -width), shift = (width - 1 - (i & width - 1)) * 8;
            uint p1 = Number(result, at - step, width), p2 = Number(result, at - step * 2, width), p3 = Number(result, at - step * 3, width);
            uint p = order switch { 0 => p1, 1 => 2 * p1 - p2, _ => 3 * p1 - 3 * p2 + p3 };
            result.Add((byte)((p >> shift) + bytes[i]));
        }

        static uint Number(List<byte> d, int at, int width)
        {
            uint v = 0;
            for (int k = 0; k < width; k++) v = v << 8 | d[at + k];
            return v;
        }
    }

    // ---- Profiles for enumerated color encodings ----

    /// <summary>MaybeCreateProfile(): the profile libjxl describes an encoding with, byte for byte.</summary>
    internal static byte[]? Create(JxlColorEncoding c)
    {
        if (c.Space is not (JxlColorSpace.Rgb or JxlColorSpace.Gray) || c.GammaUnits == 0 && c.Transfer == JxlTransfer.Unknown) return null;
        List<byte> tags = [];
        List<(string Name, int Offset, int Size)> table = [];
        int offset = 0;

        AddText(Describe(c));
        Finish("desc");
        AddText("Copyright 2019 Google LLC, CC-BY-SA 3.0 Unported license(https://creativecommons.org/licenses/by-sa/3.0/legalcode)");
        Finish("cprt");
        (double wx, double wy) = c.White;
        if (c.IsGray)
        {
            if (Math.Abs(wy) < 1e-12) throw CoderSupport.Corrupt("white point");
            float factor = (float)(1 / wy);
            AddXyz((float)(wx * factor), 1, (float)((1 - wx - wy) * factor));
        }
        else AddXyz(0.964203f, 1, 0.824905f);
        Finish("wtpt");
        if (!c.IsGray)
        {
            float[] chad = JxlColor.AdaptToD50((float)wx, (float)wy);
            double[] p = c.PrimariesXy;
            float[] m = JxlColor.PrimariesToXyzD50(p, (float)wx, (float)wy);
            AddTag(tags, "sf32");
            AddU32(tags, 0);
            foreach (float f in chad) AddFixed(f);
            Finish("chad");
            AddXyz(m[0], m[3], m[6]);
            Finish("rXYZ");
            AddXyz(m[1], m[4], m[7]);
            Finish("gXYZ");
            AddXyz(m[2], m[5], m[8]);
            Finish("bXYZ");
        }
        if (c.GammaUnits != 0) AddParametric((float)(1.0 / c.Gamma), 1, 0, 1, 0);
        else
        {
            switch (c.Transfer)
            {
                case JxlTransfer.Hlg or JxlTransfer.Pq: AddTable(c.Transfer == JxlTransfer.Hlg); break;
                case JxlTransfer.Srgb: AddParametric(2.4f, (float)(1.0 / 1.055), (float)(0.055 / 1.055), (float)(1.0 / 12.92), 0.04045f); break;
                case JxlTransfer.Bt709: AddParametric((float)(1.0 / 0.45), (float)(1.0 / 1.099), (float)(0.099 / 1.099), (float)(1.0 / 4.5), 0.081f); break;
                case JxlTransfer.Dci: AddParametric(2.6f, 1, 0, 1, 0); break;
                default: AddParametric(1, 1, 0, 1, 0); break;
            }
        }
        if (c.IsGray) Finish("kTRC");
        else
        {
            Finish("rTRC");
            table.Add(("gTRC", table[^1].Offset, table[^1].Size));
            table.Add(("bTRC", table[^1].Offset, table[^1].Size));
        }

        int prefix = 128 + 4 + 12 * table.Count;
        List<byte> icc = new(prefix + tags.Count);
        AddU32(icc, (uint)(prefix + tags.Count));
        AddTag(icc, "jxl ");
        AddU32(icc, 0x04300000);
        AddTag(icc, c.IsGray ? "mntrGRAYXYZ " : "mntrRGB XYZ ");
        icc.AddRange([2019 >> 8, 2019 & 255, 0, 12, 0, 1, 0, 0, 0, 0, 0, 0]);
        AddTag(icc, "acspAPPL");
        for (int i = 0; i < 5; i++) AddU32(icc, 0);
        AddU32(icc, (uint)c.Intent);
        AddU32(icc, 0x0000f6d6);
        AddU32(icc, 0x00010000);
        AddU32(icc, 0x0000d32d);
        AddTag(icc, "jxl ");
        while (icc.Count < 128) icc.Add(0);
        AddU32(icc, (uint)table.Count);
        foreach ((string name, int at, int length) in table)
        {
            AddTag(icc, name);
            AddU32(icc, (uint)(at + prefix));
            AddU32(icc, (uint)length);
        }
        icc.AddRange(tags);
        byte[] result = icc.ToArray(), copy = [.. result];
        copy.AsSpan(44, 4).Clear();
        copy.AsSpan(64, 4).Clear();
        MD5.HashData(copy).CopyTo(result, 84);
        return result;

        void Finish(string name)
        {
            while ((tags.Count & 3) != 0) tags.Add(0);
            table.Add((name, offset, tags.Count - offset));
            offset = tags.Count;
        }

        void AddText(string text)
        {
            AddTag(tags, "mluc");
            AddU32(tags, 0);
            AddU32(tags, 1);
            AddU32(tags, 12);
            AddTag(tags, "enUS");
            AddU32(tags, (uint)text.Length * 2);
            AddU32(tags, 28);
            foreach (char ch in text)
            {
                tags.Add(0);
                tags.Add((byte)ch);
            }
        }

        void AddFixed(float v)
        {
            if (!(v is >= -32767.995f and <= 32767.995f)) throw CoderSupport.Corrupt("color encoding");
            AddU32(tags, (uint)(int)(v * 65536f + 0.5f));
        }

        void AddXyz(float x, float y, float z)
        {
            AddTag(tags, "XYZ ");
            AddU32(tags, 0);
            AddFixed(x);
            AddFixed(y);
            AddFixed(z);
        }

        void AddParametric(params ReadOnlySpan<float> values)
        {
            AddTag(tags, "para");
            AddU32(tags, 0);
            AddU32(tags, 3 << 16);
            foreach (float v in values) AddFixed(v);
        }

        void AddTable(bool hlg)
        {
            AddTag(tags, "curv");
            AddU32(tags, 0);
            AddU32(tags, 4096);
            for (int i = 0; i < 4096; i++)
            {
                double x = i / 4095f, y = Math.Min(hlg ? JxlColor.HlgToScene(x) : JxlColor.PqToDisplay(x), 1);
                int v = (int)MathF.Round((float)(y * 65535.0), MidpointRounding.AwayFromZero);
                tags.Add((byte)(v >> 8));
                tags.Add((byte)v);
            }
        }
    }

    /// <summary>Description(): a name such as "RGB_D65_SRG_Rel_SRG".</summary>
    internal static string Describe(JxlColorEncoding c)
    {
        StringBuilder s = new(c.IsGray ? "Gra_" : "RGB_");
        (double wx, double wy) = c.White;
        s.Append(c.WhitePoint switch { JxlWhitePoint.D65 => "D65", JxlWhitePoint.E => "EER", JxlWhitePoint.Dci => "DCI", _ => $"{Text(wx)};{Text(wy)}" });
        if (!c.IsGray)
        {
            s.Append('_').Append(c.Primaries switch
            {
                JxlPrimaries.Srgb => "SRG", JxlPrimaries.Bt2100 => "202", JxlPrimaries.P3 => "DCI", _ => string.Join(';', c.PrimariesXy.Select(Text)),
            });
        }
        s.Append('_').Append(c.Intent switch { 0 => "Per", 1 => "Rel", 2 => "Sat", _ => "Abs" }).Append('_');
        s.Append(c.GammaUnits != 0 ? "g" + Text(c.Gamma) : c.Transfer switch
        {
            JxlTransfer.Srgb => "SRG", JxlTransfer.Linear => "Lin", JxlTransfer.Bt709 => "709", JxlTransfer.Pq => "PeQ", JxlTransfer.Hlg => "HLG", _ => "DCI",
        });
        return s.ToString();

        static string Text(double v) => CFormat.G(v);
    }
}
