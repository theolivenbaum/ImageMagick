using System.Buffers.Binary;

namespace MagickSharp.Coders;

/// <summary>
/// QuantumInfo: how samples are stored in files without a description of their own. Any number of bits up to 64, as one stream of
/// bits per row, or floating-point numbers that "-define quantum:minimum", "maximum" and "scale" map to quanta.
/// </summary>
internal readonly struct QuantumFormat
{
    private readonly bool _isBigEndian, _isDefaultScale;
    private readonly double _minimum, _scale, _inverse;

    /// <param name="scale">Instead of what "quantum:scale" says.</param>
    /// <param name="isFloat">Instead of what "quantum:format" says.</param>
    public QuantumFormat(MagickSettings settings, int depth, bool isBigEndian, bool? isFloat = null, double? scale = null)
    {
        IsFloat = isFloat ?? AsksForFloat(settings);
        // SetQuantumDepth()
        depth = Math.Clamp(depth, 1, 64);
        Depth = !IsFloat ? depth : depth > 32 ? 64 : depth > 24 ? 32 : depth > 16 ? 24 : 16;
        _isBigEndian = isBigEndian;
        double maximum = Number("quantum:maximum", 1);
        _minimum = Number("quantum:minimum", 0);
        if (_minimum == 0 && maximum == 0) _scale = 0;
        else if (_minimum == maximum) (_scale, _minimum) = (Quantum.Range / _minimum, 0);
        else _scale = Quantum.Range / (maximum - _minimum);
        _scale = scale ?? Number("quantum:scale", _scale);
        _inverse = Math.Abs(_scale) >= 1e-12 ? 1 / _scale : 1;
        _isDefaultScale = _minimum == 0 && _scale == Quantum.Range;
        IsMinWhite = AsksForMinWhite(settings);

        double Number(string key, double otherwise)
        {
            int at = 0;
            return settings.Option(key) is { } text ? Geometry.ReadDouble(text, ref at) : otherwise;
        }
    }

    public int Depth { get; }
    public bool IsFloat { get; }

    /// <summary>The floating-point numbers that stand for no light and for the most.</summary>
    public double Black => _minimum;
    public double White => Quantum.Range * _inverse + _minimum;

    /// <summary>Gray samples are inverted.</summary>
    public bool IsMinWhite { get; }

    public static bool AsksForMinWhite(MagickSettings settings) => "min-is-white".Equals(settings.Option("quantum:polarity"), StringComparison.OrdinalIgnoreCase);

    /// <summary>The image that a writer of gray samples of 1, 8 or 16 bits takes: inverted, if "quantum:polarity" says so.</summary>
    public static Image Polarize(Image image, MagickSettings settings)
    {
        if (!AsksForMinWhite(settings)) return image.Clone();
        Image result = image.CloneEmpty(image.Width, image.Height);
        RowParallel.ForRange(image.Height, image.Stride, (from, to) =>
        {
            for (int y = from; y < to; y++)
            {
                Span<float> t = result.MutableRow(y);
                image.Row(y).CopyTo(t);
                for (int c = 0; c < image.ColorChannels; c++) Invert(t[c..], image.Channels);
            }
        });
        return result;
    }

    /// <summary>The same for an image that was read.</summary>
    public static void PolarizeGray(Image image, MagickSettings settings)
    {
        if (!image.IsGray || !AsksForMinWhite(settings)) return;
        for (int y = 0; y < image.Height; y++) Invert(image.MutableRow(y), image.Channels);
    }

    public static bool AsksForFloat(MagickSettings settings)
        => settings.Option("quantum:format")?.Replace("-", "").Replace("_", "").Equals("FloatingPoint", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>GetQuantumExtent() for packed samples.</summary>
    public long RowBytes(long samples) => (samples * Depth + 7) / 8;

    /// <summary>Inverts the gray samples of a row, which stand in front of an alpha sample if <paramref name="channels"/> is 2.</summary>
    public static void Invert(Span<float> gray, int channels)
    {
        for (int i = 0; i < gray.Length; i += channels) gray[i] = Quantum.Range - gray[i];
    }

    public void Unpack(ReadOnlySpan<byte> s, Span<float> t)
    {
        s = s[..(int)RowBytes(t.Length)];
        switch (Depth)
        {
            case 8: SampleConversion.FromBytes(s, t); return;
            case 16 when IsFloat: SampleConversion.FromHalf(s, t, _isBigEndian); return;
            case 16: SampleConversion.FromUInt16(s, t, _isBigEndian); return;
            case 24 when IsFloat:
                for (; s.Length >= 3; s = s[3..], t = t[1..])
                    t[0] = (float)FromDouble(Single24(_isBigEndian ? s[0] << 16 | s[1] << 8 | s[2] : s[2] << 16 | s[1] << 8 | s[0]));
                return;
            case 32 when IsFloat && _isDefaultScale: SampleConversion.FromSingle(s, t, _isBigEndian); return;
            case 32 when IsFloat:
                for (; s.Length >= 4; s = s[4..], t = t[1..])
                    t[0] = (float)FromDouble(_isBigEndian ? BinaryPrimitives.ReadSingleBigEndian(s) : BinaryPrimitives.ReadSingleLittleEndian(s));
                return;
            case 32: SampleConversion.FromUInt32(s, t, _isBigEndian); return;
            case 64:
                for (; s.Length >= 8; s = s[8..], t = t[1..])
                {
                    ulong v = _isBigEndian ? BinaryPrimitives.ReadUInt64BigEndian(s) : BinaryPrimitives.ReadUInt64LittleEndian(s);
                    t[0] = IsFloat ? Quantum.FromDouble((BitConverter.UInt64BitsToDouble(v) - _minimum) * _scale)
                        : (float)((double)Quantum.Range * (v * Quantum.SafeReciprocal(ulong.MaxValue)));
                }
                return;
        }
        ulong max = (1UL << Depth) - 1;
        double scale = Quantum.SafeReciprocal(max);
        int at = 0, have = 0;
        uint current = 0;
        foreach (ref float q in t)
        {
            ulong v = 0;
            for (int need = Depth; need > 0;)
            {
                if (have == 0) (current, have) = (s[at++], 8);
                int n = Math.Min(need, have);
                have -= n;
                need -= n;
                v = v << n | current >> have & (1u << n) - 1;
            }
            q = (float)((double)Quantum.Range * (v * scale));
        }
    }

    /// <summary>ScaleFloatPixel() and ClampToQuantum().</summary>
    private double FromDouble(float value)
    {
        double v = (value - _minimum) * _scale;
        return double.IsNaN(v) ? 0 : Math.Clamp(v, -float.MaxValue, float.MaxValue);
    }

    /// <summary>PushQuantumFloat24Pixel(): one bit for the sign, seven for the exponent, sixteen for the fraction.</summary>
    private static float Single24(int value)
    {
        uint exponent = (uint)value >> 16 & 0x7f, fraction = (uint)value & 0xffff;
        if (exponent != 0) exponent = exponent == 127 ? 255 : exponent + 64;
        else if (fraction != 0)
        {
            for (exponent = 65; (fraction & 0x10000) == 0; exponent--) fraction <<= 1;
            fraction &= 0xffff;
        }
        return BitConverter.UInt32BitsToSingle(((uint)value & 0x800000) << 8 | exponent << 23 | fraction << 7);
    }

    public void Pack(ReadOnlySpan<float> s, Span<byte> t)
    {
        t = t[..(int)RowBytes(s.Length)];
        switch (Depth)
        {
            case 8: SampleConversion.ToBytes(s, t); return;
            case 16 when IsFloat: SampleConversion.ToHalf(s, t, _isBigEndian); return;
            case 16: SampleConversion.ToUInt16(s, t, _isBigEndian); return;
            case 24 when IsFloat:
                for (; s.Length > 0; s = s[1..], t = t[3..])
                {
                    uint v = Bits24((float)(s[0] * _inverse + _minimum));
                    (t[0], t[1], t[2]) = _isBigEndian ? ((byte)(v >> 16), (byte)(v >> 8), (byte)v) : ((byte)v, (byte)(v >> 8), (byte)(v >> 16));
                }
                return;
            case 32 when IsFloat && _isDefaultScale: SampleConversion.ToSingle(s, t, _isBigEndian); return;
            case 32 when IsFloat:
                for (; s.Length > 0; s = s[1..], t = t[4..])
                {
                    float v = (float)Math.FusedMultiplyAdd(s[0], _inverse, _minimum);
                    if (_isBigEndian) BinaryPrimitives.WriteSingleBigEndian(t, v); else BinaryPrimitives.WriteSingleLittleEndian(t, v);
                }
                return;
            case 32: SampleConversion.ToUInt32(s, t, _isBigEndian); return;
            case 64:
                for (; s.Length > 0; s = s[1..], t = t[8..])
                {
                    ulong v = IsFloat ? BitConverter.DoubleToUInt64Bits(Math.FusedMultiplyAdd(s[0], _inverse, _minimum)) : ToLevel(s[0], ulong.MaxValue);
                    if (_isBigEndian) BinaryPrimitives.WriteUInt64BigEndian(t, v); else BinaryPrimitives.WriteUInt64LittleEndian(t, v);
                }
                return;
        }
        t.Clear();
        ulong max = (1UL << Depth) - 1;
        int at = 0, free = 8;
        foreach (float q in s)
        {
            ulong v = ToLevel(q, max);
            for (int need = Depth; need > 0;)
            {
                int n = Math.Min(need, free);
                need -= n;
                free -= n;
                t[at] |= (byte)((v >> need & (1u << n) - 1) << free);
                if (free == 0) (at, free) = (at + 1, 8);
            }
        }
    }

    /// <summary>ScaleQuantumToAny()</summary>
    private static ulong ToLevel(float q, ulong max)
    {
        if (!(q > 0)) return 0;
        if (q >= Quantum.Range) return max;
        double v = (double)max * q / Quantum.Range + 0.5;
        return v >= max ? max : (ulong)v;
    }

    /// <summary>PopQuantumFloat24Pixel()</summary>
    private static uint Bits24(float value)
    {
        uint bits = BitConverter.SingleToUInt32Bits(value), sign = bits >> 8 & 0x800000, exponent = bits >> 23 & 0xff, fraction = bits & 0x7fffff, v;
        if (exponent == 255)
        {
            v = 0x7f0000 | fraction >> 7;
            if (fraction != 0 && (v & 0xffff) == 0) v |= 1;
        }
        else if (exponent <= 64)
        {
            v = 0;
            if (exponent >= 48)
            {
                fraction |= 0x800000;
                int shift = 72 - (int)exponent;
                v = fraction + ((1u << (shift - 1)) - 1) + (fraction >> shift & 1) >> shift;
            }
        }
        else
        {
            exponent -= 64;
            fraction = fraction + 0x3f + (fraction >> 7 & 1) >> 7;
            if (fraction == 0x10000) (fraction, exponent) = (0, exponent + 1);
            v = exponent >= 127 ? 0x7f0000 : exponent << 16 | fraction;
        }
        return sign | v;
    }
}
