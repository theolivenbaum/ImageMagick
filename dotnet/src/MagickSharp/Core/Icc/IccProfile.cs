using System.Buffers.Binary;

namespace MagickSharp.Icc;

/// <summary>Colour spaces of profiles that images can have, with the signatures of the ICC specification.</summary>
internal enum IccSpace : uint
{
    Xyz = 0x58595A20, Lab = 0x4C616220, Rgb = 0x52474220, Gray = 0x47524159, Cmyk = 0x434D594B,
}

internal enum IccClass : uint
{
    Input = 0x73636E72, Display = 0x6D6E7472, Output = 0x70727472, Link = 0x6C696E6B, Abstract = 0x61627374,
    ColorSpace = 0x73706163, NamedColor = 0x6E6D636C,
}

/// <summary>Numbered as in the profile header and in tag names.</summary>
internal enum IccIntent { Perceptual, Relative, Saturation, Absolute }

/// <summary>A parsed ICC profile. The data is checked where it is used.</summary>
internal sealed class IccProfile
{
    private const uint Magic = 0x61637370, Curve = 0x63757276, Parametric = 0x70617261;
    private const uint Lut8 = 0x6D667431, Lut16 = 0x6D667432, LutAToB = 0x6D414220, LutBToA = 0x6D424120;
    private const uint Elements = 0x6D706574;
    private const int MaxTags = 100;

    private readonly byte[] _data;
    private readonly Dictionary<uint, (int Offset, int Size)> _tags = [];

    public IccClass Class { get; }
    public IccSpace Space { get; }
    /// <summary>The space the profile connects to (PCS); for device links the output space.</summary>
    public IccSpace Connection { get; }
    public int Version { get; }
    public bool IsVersion4 => Version >= 0x4000000;
    /// <summary>Device links and abstract profiles transform on their own.</summary>
    public bool IsLink => Class is IccClass.Link or IccClass.Abstract;

    public static bool Matches(ReadOnlySpan<byte> data) => data.Length >= 132 && BinaryPrimitives.ReadUInt32BigEndian(data[36..]) == Magic;

    /// <summary>Why Little CMS would not open a profile, in its words; null if it would.</summary>
    public static string? WhyInvalid(byte[] data)
    {
        if (data.Length < 128) return $"Read from memory error. Got {Math.Max(data.Length, 1)} bytes, block should be of 128 bytes (#5)";
        if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(36)) != Magic) return "not an ICC profile, invalid signature (#11)";
        // The table of tags, whose entries have three numbers.
        uint count = data.Length < 132 ? 1 : BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(128));
        if (count <= MaxTags && data.Length < 132 + 12 * (int)count)
            return $"Read from memory error. Got {data.Length % 4} bytes, block should be of 4 bytes (#5)";
        try
        {
            _ = new IccProfile(data);
            return null;
        }
        catch (MagickException e) { return e.Message; }
    }

    public IccProfile(byte[] data)
    {
        if (!Matches(data)) throw Invalid("not an ICC profile");
        _data = data;
        // Digits beyond 9 count as 9 (_validatedVersion).
        Version = Math.Min(data[8], (byte)9) << 24 | Math.Min(data[9] & 0xf0, 0x90) << 16 | Math.Min(data[9] & 15, 9) << 16;
        if (Version > 0x5000000) throw Invalid("unsupported version");
        Class = (IccClass)U32(12);
        Space = (IccSpace)U32(16);
        Connection = (IccSpace)U32(20);
        if (!Enum.IsDefined(Class)) throw Invalid("unsupported device class");
        long size = Math.Min(U32(0), (uint)data.Length);
        uint count = U32(128);
        if (count > MaxTags) throw Invalid("too many tags");
        for (int i = 0; i < count; i++)
        {
            int entry = 132 + 12 * i;
            uint offset = U32(entry + 4), length = U32(entry + 8);
            if (offset == 0 || length == 0 || (long)offset + length > size) continue;
            if (!_tags.TryAdd(U32(entry), ((int)offset, (int)length))) throw Invalid("duplicate tag");
        }
    }

    public bool Has(string tag) => _tags.ContainsKey(Signature(tag));

    public static int ChannelsOf(IccSpace space) => space switch
    {
        IccSpace.Gray => 1, IccSpace.Cmyk => 4, IccSpace.Rgb or IccSpace.Lab or IccSpace.Xyz => 3,
        _ => throw new MagickException("color profile operates on another colorspace `icc'"),
    };

    /// <summary>cmsIsMatrixShaper()</summary>
    public bool IsMatrixShaper => Space switch
    {
        IccSpace.Gray => Has("kTRC"),
        IccSpace.Rgb => Has("rXYZ") && Has("gXYZ") && Has("bXYZ") && Has("rTRC") && Has("gTRC") && Has("bTRC"),
        _ => false,
    };

    /// <summary>_cmsReadMediaWhitePoint()</summary>
    public Xyz WhitePoint => ReadXyz("wtpt") is { } white && (IsVersion4 || Class != IccClass.Display) ? white : Xyz.D50;

    /// <summary>_cmsReadCHAD()</summary>
    public Matrix3 ChromaticAdaptation
    {
        get
        {
            if (Has("chad"))
            {
                int at = Open("chad", out int end, 0x73663332);
                if (end - at < 36) throw Invalid("damaged tag");
                return ReadMatrix(at);
            }
            if (IsVersion4 || Class != IccClass.Display || ReadXyz("wtpt") is not { } white) return Matrix3.Identity;
            return Matrix3.Adaptation(white, Xyz.D50) ?? throw Invalid("unusable white point");
        }
    }

    public Xyz? ReadXyz(string tag)
    {
        if (!Has(tag)) return null;
        int at = Open(tag, out _, 0x58595A20);
        return new(Fixed(at), Fixed(at + 4), Fixed(at + 8));
    }

    public ToneCurve ReadCurve(string tag)
    {
        int at = Open(tag, out _, Curve, Parametric) - 8;
        return ReadCurve(ref at);
    }

    /// <summary>The stages of a colour table tag, and whether it is of the 16-bit type, which encodes Lab as version 2 does.</summary>
    public List<IccStage> ReadTable(string tag, out bool isLut16)
    {
        int at = Open(tag, out _, Lut8, Lut16, tag.StartsWith('A') ? LutAToB : LutBToA);
        uint type = U32(at - 8);
        isLut16 = type == Lut16;
        int inputs = U8(at), outputs = U8(at + 1);
        if (inputs is not (1 or 3 or 4) || outputs is not (1 or 3 or 4)) throw Invalid("unsupported number of channels");
        return type is Lut8 or Lut16 ? ReadLut(at, inputs, outputs, isLut16) : ReadLutAToB(at, inputs, outputs, type == LutAToB);
    }

    /// <summary>Type_MPE_Read(): floating-point curves, matrices and tables in any order (multiProcessElementsType).</summary>
    public List<IccStage> ReadElements(string tag)
    {
        int at = Open(tag, out _, Elements), start = at - 8;
        int inputs = Channels(at), outputs = Channels(at + 2);
        uint count = U32(at + 4);
        List<IccStage> stages = [];
        for (int i = 0, field = at + 8; i < count; i++, field += 8)
        {
            int p = Position(start, field);
            switch (U32(p))
            {
                case 0x62414353 or 0x65414353: break; // Placeholders of the specification: bACS and eACS.
                case 0x63767374: stages.Add(ReadElementCurves(p)); break;
                case 0x6D617466: stages.Add(ReadElementMatrix(p + 8)); break;
                case 0x636C7574: stages.Add(ReadElementTable(p + 8)); break;
                default: throw Invalid("unknown processing element");
            }
            // The file bounds the count, but elements may share their data.
            if (stages.Count > MaxElements) throw Invalid("too many processing elements");
        }
        int channels = inputs;
        foreach (IccStage s in stages)
        {
            if (s.Inputs != channels) throw Invalid("damaged processing elements");
            channels = s.Outputs;
        }
        return stages.Count > 0 && channels == outputs ? stages : throw Invalid("damaged processing elements");
    }

    private const int MaxElements = 1024;
    private long _spent;

    /// <summary>Elements may share data in the file, but not so often that a small file fills the memory.</summary>
    private void Charge(int numbers)
    {
        if ((_spent += numbers) > 4L * _data.Length) throw Invalid("processing elements overlap too much");
    }

    private int Channels(int at) => U16(at) is > 0 and < IccStage.MaxChannels and int n ? n : throw Invalid("unsupported number of channels");

    private int Position(int start, int field)
        => U32(field) is < int.MaxValue / 2 and uint offset ? start + (int)offset : throw Invalid("damaged profile");

    /// <summary>Type_MPEcurve_Read()</summary>
    private CurvesStage ReadElementCurves(int start)
    {
        ToneCurve[] curves = new ToneCurve[Channels(start + 8)];
        if (U16(start + 10) != curves.Length) throw Invalid("damaged curve");
        for (int i = 0; i < curves.Length; i++) curves[i] = ReadSegments(Position(start, start + 12 + 8 * i));
        return new(curves);
    }

    /// <summary>ReadSegmentedCurve()</summary>
    private ToneCurve ReadSegments(int at)
    {
        if (U32(at) != 0x63757266 || U16(at + 8) is not (> 0 and int count)) throw Invalid("damaged curve");
        Take(at + 12, 4 * (count - 1) + 12 * count);
        ToneCurve.Segment[] segments = new ToneCurve.Segment[count];
        int breaks = at + 12;
        at = breaks + 4 * (count - 1);
        float from = -(float)ToneCurve.Infinity;
        for (int i = 0; i < count; i++)
        {
            float to = i + 1 < count ? Single(breaks + 4 * i) : (float)ToneCurve.Infinity;
            uint type = U32(at);
            Charge(3);
            if (type == 0x70617266)
            {
                int function = U16(at + 8);
                if (function > 2) throw Invalid("unsupported curve");
                double[] p = new double[5];
                at += 12;
                for (int k = 0; k < (function == 0 ? 4 : 5); k++, at += 4) p[k] = Single(at);
                segments[i] = new(from, to, function + 6, p, []);
            }
            else if (type == 0x73616D66)
            {
                uint n = U32(at + 8);
                if (n > _data.Length / 4) throw Invalid("damaged curve");
                float[] samples = new float[n + 1];
                at += 12;
                for (int k = 1; k < samples.Length; k++, at += 4) samples[k] = Single(at);
                segments[i] = new(from, to, 0, [], samples);
            }
            else throw Invalid("unsupported curve");
            from = to;
        }
        return new(segments);
    }

    /// <summary>Type_MPEmatrix_Read()</summary>
    private MatrixStage ReadElementMatrix(int at)
    {
        int inputs = Channels(at), outputs = Channels(at + 2);
        double[] matrix = new double[inputs * outputs], offset = new double[outputs];
        at += 4;
        foreach (double[] target in new[] { matrix, offset })
            for (int i = 0; i < target.Length; i++, at += 4) target[i] = Single(at);
        return new(StageKind.Matrix, inputs, outputs, matrix, offset);
    }

    /// <summary>Type_MPEclut_Read()</summary>
    private FloatClutStage ReadElementTable(int at)
    {
        int[] sides = new int[Channels(at)];
        int outputs = Channels(at + 2);
        for (int i = 0; i < sides.Length; i++) if ((sides[i] = U8(at + 4 + i)) < 2) throw Invalid("damaged table");
        float[] table = new float[Count(sides, outputs)];
        at += 20;
        Take(at, 4 * table.Length);
        for (int i = 0; i < table.Length; i++, at += 4) table[i] = Single(at);
        return new(sides, outputs, table);
    }

    /// <summary>_cmsReadFloat32Number()</summary>
    private float Single(int at)
    {
        Charge(1);
        float v = BinaryPrimitives.ReadSingleBigEndian(Take(at, 4));
        return v is >= -1E+20f and <= 1E+20f && (v == 0 || float.IsNormal(v)) ? v : throw Invalid("damaged number");
    }

    /// <summary>Type_LUT8_Read() and Type_LUT16_Read()</summary>
    private List<IccStage> ReadLut(int at, int inputs, int outputs, bool wide)
    {
        List<IccStage> stages = [];
        int grid = U8(at + 2);
        Matrix3 matrix = ReadMatrix(at + 4);
        if (inputs == 3 && !matrix.IsIdentity(1.0 / 65535.0)) stages.Add(MatrixStage.Square(matrix));
        at += 40;
        int before = 256, after = 256;
        if (wide)
        {
            (before, after) = (U16(at), U16(at + 2));
            at += 4;
        }
        if (grid == 1 || before == 1 || after == 1 || before > 0x7fff || after > 0x7fff) throw Invalid("damaged table");
        AddCurves(before, inputs);
        if (grid > 0)
        {
            int[] sides = [.. Enumerable.Repeat(grid, inputs)];
            stages.Add(new ClutStage(sides, outputs, ReadSamples(ref at, Count(sides, outputs), wide)));
        }
        AddCurves(after, outputs);
        return stages;

        void AddCurves(int entries, int channels)
        {
            if (entries == 0) return;
            ToneCurve[] curves = new ToneCurve[channels];
            for (int c = 0; c < channels; c++) curves[c] = new(ReadSamples(ref at, entries, wide));
            stages.Add(new CurvesStage(curves));
        }
    }

    /// <summary>Type_LUTA2B_Read() and Type_LUTB2A_Read(), which hold the same parts in opposite order.</summary>
    private List<IccStage> ReadLutAToB(int at, int inputs, int outputs, bool forward)
    {
        List<IccStage> stages = [];
        int start = at - 8, inner = forward ? outputs : inputs;
        Action[] parts = [() => Curves(at + 20, forward ? inputs : outputs), Clut, () => Curves(at + 12, inner), Matrix, () => Curves(at + 4, inner)];
        if (!forward) Array.Reverse(parts);
        foreach (Action read in parts) read();
        return stages;

        // An offset of 0 leaves a part out.
        bool Locate(int field, out int position)
        {
            uint offset = U32(field);
            if (offset > int.MaxValue / 2) throw Invalid("damaged table");
            position = start + (int)offset;
            return offset != 0;
        }

        void Curves(int field, int channels)
        {
            if (!Locate(field, out int p)) return;
            ToneCurve[] curves = new ToneCurve[channels];
            for (int c = 0; c < channels; c++)
            {
                curves[c] = ReadCurve(ref p);
                p = (p + 3) & ~3;
            }
            stages.Add(new CurvesStage(curves));
        }

        void Matrix()
        {
            if (!Locate(at + 8, out int p)) return;
            stages.Add(MatrixStage.Square(ReadMatrix(p), [Fixed(p + 36), Fixed(p + 40), Fixed(p + 44)]));
        }

        void Clut()
        {
            if (!Locate(at + 16, out int p)) return;
            int[] sides = new int[inputs];
            for (int i = 0; i < inputs; i++) sides[i] = U8(p + i);
            int precision = U8(p + 16);
            if (Array.Exists(sides, s => s < 2) || precision is not (1 or 2)) throw Invalid("damaged table");
            p += 20;
            stages.Add(new ClutStage(sides, outputs, ReadSamples(ref p, Count(sides, outputs), precision == 2)));
        }
    }

    private int Count(int[] sides, int outputs)
    {
        long count = outputs;
        foreach (int s in sides) if ((count *= s) > _data.Length) throw Invalid("damaged table");
        return (int)count;
    }

    private ushort[] ReadSamples(ref int at, int count, bool wide)
    {
        int bytes = wide ? 2 * count : count;
        ReadOnlySpan<byte> s = Take(at, bytes);
        at += bytes;
        ushort[] samples = new ushort[count];
        for (int i = 0; i < samples.Length; i++) samples[i] = wide ? BinaryPrimitives.ReadUInt16BigEndian(s[(2 * i)..]) : (ushort)(s[i] * 257);
        return samples;
    }

    /// <summary>Type_Curve_Read() and Type_ParametricCurve_Read(), leaving the position behind the curve.</summary>
    private ToneCurve ReadCurve(ref int at)
    {
        uint type = U32(at);
        at += 8;
        if (type == Curve)
        {
            uint count = U32(at);
            at += 4;
            if (count == 0) return new(1, [1.0]);
            if (count == 1)
            {
                at += 2;
                return new(1, [U16(at - 2) / 256.0]);
            }
            if (count > 0x7fff) throw Invalid("damaged curve");
            return new(ReadSamples(ref at, (int)count, true));
        }
        int function = U16(at);
        if (type != Parametric || function > 4) throw Invalid("unsupported curve");
        at += 4;
        double[] p = new double[7];
        int parameters = function switch { 0 => 1, 1 => 3, 2 => 4, 3 => 5, _ => 7 };
        for (int i = 0; i < parameters; i++, at += 4) p[i] = Fixed(at);
        return new(function + 1, p);
    }

    /// <summary>Returns the position after the type and its reserved bytes.</summary>
    private int Open(string tag, out int end, params ReadOnlySpan<uint> types)
    {
        if (!_tags.TryGetValue(Signature(tag), out (int Offset, int Size) entry)) throw Invalid($"missing tag '{tag}'");
        if (!types.Contains(U32(entry.Offset))) throw Invalid($"unsupported type of tag '{tag}'");
        end = entry.Offset + entry.Size;
        return entry.Offset + 8;
    }

    private Matrix3 ReadMatrix(int at)
    {
        Span<double> m = stackalloc double[9];
        for (int i = 0; i < 9; i++) m[i] = Fixed(at + 4 * i);
        return Matrix3.FromArray(m);
    }

    private static uint Signature(string tag) => (uint)(tag[0] << 24 | tag[1] << 16 | tag[2] << 8 | tag[3]);

    private ReadOnlySpan<byte> Take(int at, int count)
        => at >= 0 && count >= 0 && count <= _data.Length - at ? _data.AsSpan(at, count) : throw Invalid("damaged profile");

    private int U8(int at) => Take(at, 1)[0];
    private int U16(int at) => BinaryPrimitives.ReadUInt16BigEndian(Take(at, 2));
    private uint U32(int at) => BinaryPrimitives.ReadUInt32BigEndian(Take(at, 4));
    private double Fixed(int at) => BinaryPrimitives.ReadInt32BigEndian(Take(at, 4)) / 65536.0;

    private static MagickException Invalid(string reason) => new($"color profile cannot be used: {reason}");
}
