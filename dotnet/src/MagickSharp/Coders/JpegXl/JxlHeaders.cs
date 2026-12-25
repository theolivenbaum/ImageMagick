// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Runtime.InteropServices;

namespace MagickSharp.Coders.JpegXl;

internal struct JxlBitDepth()
{
    internal bool IsFloat;
    internal int Bits = 8, ExponentBits;

    internal static JxlBitDepth Read(ref JxlBitReader br)
    {
        JxlBitDepth d = new() { IsFloat = br.Bool() };
        if (!d.IsFloat)
        {
            d.Bits = (int)br.U32(8, 0, 10, 0, 12, 0, 1, 6);
            if (d.Bits > 31) throw CoderSupport.Corrupt("sample depth");
            return d;
        }
        d.Bits = (int)br.U32(32, 0, 16, 0, 24, 0, 1, 6);
        d.ExponentBits = (int)br.Read(4) + 1;
        if (d.ExponentBits is < 2 or > 8 || d.Bits - d.ExponentBits - 1 is < 2 or > 23) throw CoderSupport.Corrupt("sample depth");
        return d;
    }
}

internal enum JxlExtraChannelType { Alpha, Depth, SpotColor, SelectionMask, Black, Cfa, Thermal, Unknown = 15, Optional }

internal sealed class JxlExtraChannel
{
    internal JxlExtraChannelType Type;
    internal JxlBitDepth Depth = new();
    internal int DimShift;
    internal bool IsPremultiplied;
    internal float[] SpotColor = [];

    internal static JxlExtraChannel Read(ref JxlBitReader br)
    {
        JxlExtraChannel e = new();
        if (br.Bool()) return e;
        e.Type = (JxlExtraChannelType)br.Enum(0x1FFFF);
        e.Depth = JxlBitDepth.Read(ref br);
        e.DimShift = (int)br.U32(0, 0, 3, 0, 4, 0, 1, 3);
        if (e.DimShift > 3) throw CoderSupport.Corrupt("extra channel size");
        br.Name();
        switch (e.Type)
        {
            case JxlExtraChannelType.Alpha: e.IsPremultiplied = br.Bool(); break;
            case JxlExtraChannelType.SpotColor: e.SpotColor = [br.F16(), br.F16(), br.F16(), br.F16()]; break;
            case JxlExtraChannelType.Cfa: br.U32(1, 0, 0, 2, 3, 4, 19, 8); break;
            case > JxlExtraChannelType.Thermal and <= JxlExtraChannelType.Unknown: throw CoderSupport.Corrupt("unknown extra channel");
        }
        return e;
    }
}

/// <summary>SizeHeader, and PreviewHeader.</summary>
internal static class JxlSize
{
    private static ReadOnlySpan<int> Ratios => [1, 1, 12, 10, 4, 3, 3, 2, 16, 9, 5, 4, 2, 1];

    internal static (int Width, int Height) Read(ref JxlBitReader br)
    {
        bool small = br.Bool();
        uint height = small ? (br.Read(5) + 1) * 8 : br.U32(1, 9, 1, 13, 1, 18, 1, 30);
        int ratio = (int)br.Read(3);
        uint width = ratio != 0 ? Width(ratio, height) : small ? (br.Read(5) + 1) * 8 : br.U32(1, 9, 1, 13, 1, 18, 1, 30);
        return Check(width, height, ref br);
    }

    internal static (int Width, int Height) ReadPreview(ref JxlBitReader br)
    {
        bool div8 = br.Bool();
        uint height = div8 ? br.U32(16, 0, 32, 0, 1, 5, 33, 9) * 8 : br.U32(1, 6, 65, 8, 321, 10, 1345, 12);
        int ratio = (int)br.Read(3);
        uint width = ratio != 0 ? Width(ratio, height) : div8 ? br.U32(16, 0, 32, 0, 1, 5, 33, 9) * 8 : br.U32(1, 6, 65, 8, 321, 10, 1345, 12);
        return Check(width, height, ref br);
    }

    private static (int, int) Check(uint width, uint height, ref JxlBitReader br)
    {
        br.Check();
        if (width == 0 || height == 0 || width > int.MaxValue / 8 || height > int.MaxValue / 8) throw CoderSupport.Corrupt("image size");
        return ((int)width, (int)height);
    }

    internal static uint Width(int ratio, uint height) => (uint)((ulong)height * (uint)Ratios[ratio * 2 - 2] / (uint)Ratios[ratio * 2 - 1]);
}

internal enum JxlColorSpace { Rgb, Gray, Xyb, Unknown }
internal enum JxlWhitePoint { D65 = 1, Custom = 2, E = 10, Dci = 11 }
internal enum JxlPrimaries { Srgb = 1, Custom = 2, Bt2100 = 9, P3 = 11 }
internal enum JxlTransfer { Bt709 = 1, Unknown = 2, Linear = 8, Srgb = 13, Pq = 16, Dci = 17, Hlg = 18 }

/// <summary>ColorEncoding: what the samples mean, by enumerated values or by an ICC profile.</summary>
internal sealed class JxlColorEncoding
{
    internal const double GammaScale = 1e7;

    internal bool WantsIcc;
    internal JxlColorSpace Space;
    internal JxlWhitePoint WhitePoint = JxlWhitePoint.D65;
    internal JxlPrimaries Primaries = JxlPrimaries.Srgb;
    internal JxlTransfer Transfer = JxlTransfer.Srgb;
    /// <summary>In units of 1e-7, or 0 when <see cref="Transfer"/> applies.</summary>
    internal int GammaUnits;
    internal int Intent = 1;
    /// <summary>In millionths: white, red, green, blue.</summary>
    internal int[] Custom = new int[8];
    internal byte[] Icc = [];

    internal bool IsGray => Space == JxlColorSpace.Gray;
    internal bool HasPrimaries => Space is not (JxlColorSpace.Gray or JxlColorSpace.Xyb);
    internal double Gamma => GammaUnits / GammaScale;
    internal bool IsLinear => GammaUnits == 0 && Transfer == JxlTransfer.Linear;

    internal static JxlColorEncoding Create(bool gray, bool linear) => new()
    {
        Space = gray ? JxlColorSpace.Gray : JxlColorSpace.Rgb,
        Transfer = linear ? JxlTransfer.Linear : JxlTransfer.Srgb,
    };

    internal static JxlColorEncoding Read(ref JxlBitReader br)
    {
        JxlColorEncoding c = new();
        if (br.Bool()) return c;
        c.WantsIcc = br.Bool();
        c.Space = (JxlColorSpace)br.Enum(0xF);
        if (c.WantsIcc) return c;
        if (c.Space != JxlColorSpace.Xyb)
        {
            c.WhitePoint = (JxlWhitePoint)br.Enum(1 << 1 | 1 << 2 | 1 << 10 | 1 << 11);
            if (c.WhitePoint == JxlWhitePoint.Custom) ReadCustom(ref br, c.Custom.AsSpan(0, 2));
        }
        if (c.HasPrimaries)
        {
            c.Primaries = (JxlPrimaries)br.Enum(1 << 1 | 1 << 2 | 1 << 9 | 1 << 11);
            if (c.Primaries == JxlPrimaries.Custom) ReadCustom(ref br, c.Custom.AsSpan(2, 6));
        }
        if (c.Space == JxlColorSpace.Xyb) c.GammaUnits = 3333333;
        else if (br.Bool())
        {
            c.GammaUnits = (int)br.Read(24);
            if (c.GammaUnits > GammaScale || c.GammaUnits * 8192L < GammaScale) throw CoderSupport.Corrupt("gamma");
            c.Transfer = JxlTransfer.Unknown;
        }
        else c.Transfer = (JxlTransfer)br.Enum(1 << 1 | 1 << 2 | 1 << 8 | 1 << 13 | 1 << 16 | 1 << 17 | 1 << 18);
        c.Intent = br.Enum(0xF);
        if (c.Space is JxlColorSpace.Unknown or JxlColorSpace.Xyb || c.GammaUnits == 0 && c.Transfer == JxlTransfer.Unknown)
            throw CoderSupport.Corrupt("color encoding");
        return c;
    }

    private static void ReadCustom(ref JxlBitReader br, Span<int> values)
    {
        foreach (ref int v in values) v = JxlBitReader.UnpackSigned(br.U32(0, 19, 524288, 19, 1048576, 20, 2097152, 21));
    }

    /// <summary>x and y of the white point.</summary>
    internal (double X, double Y) White => WhitePoint switch
    {
        JxlWhitePoint.Custom => (Custom[0] * 1E-6, Custom[1] * 1E-6),
        JxlWhitePoint.Dci => (0.314, 0.351),
        JxlWhitePoint.E => (1.0 / 3, 1.0 / 3),
        _ => (0.3127, 0.3290),
    };

    /// <summary>x and y of red, green and blue.</summary>
    internal double[] PrimariesXy => Primaries switch
    {
        JxlPrimaries.Custom => [Custom[2] * 1E-6, Custom[3] * 1E-6, Custom[4] * 1E-6, Custom[5] * 1E-6, Custom[6] * 1E-6, Custom[7] * 1E-6],
        JxlPrimaries.Bt2100 => [0.708, 0.292, 0.170, 0.797, 0.131, 0.046],
        JxlPrimaries.P3 => [0.680, 0.320, 0.265, 0.690, 0.150, 0.060],
        _ => [0.639998686, 0.330010138, 0.300003784, 0.600003357, 0.150002046, 0.059997204],
    };

    /// <summary>SameColorEncoding(): the space, white point, primaries and transfer function are the same.</summary>
    internal bool IsSameSpace(JxlColorEncoding o)
    {
        if (Space != o.Space || WhitePoint != o.WhitePoint || WhitePoint == JxlWhitePoint.Custom && !Custom.AsSpan(0, 2).SequenceEqual(o.Custom.AsSpan(0, 2))) return false;
        if (HasPrimaries && (Primaries != o.Primaries || Primaries == JxlPrimaries.Custom && !Custom.AsSpan(2).SequenceEqual(o.Custom.AsSpan(2)))) return false;
        return GammaUnits == o.GammaUnits && (GammaUnits != 0 || Transfer == o.Transfer);
    }
}

/// <summary>Everything ahead of the frames: SizeHeader, ImageMetadata and CustomTransformData.</summary>
internal sealed class JxlMetadata
{
    internal int Width, Height;
    internal int Orientation = 1;
    internal (int Width, int Height)? Preview;
    internal bool HasAnimation, HasTimecodes;
    internal int TicksNumerator = 100, TicksDenominator = 1, Loops;
    internal JxlBitDepth Depth = new();
    internal bool Is16BitSufficient = true;
    internal JxlExtraChannel[] ExtraChannels = [];
    internal bool IsXyb = true;
    internal JxlColorEncoding Color = new();
    internal float IntensityTarget = 255, MinNits;
    internal bool HasDefaultTransform = true;
    internal float[] InverseMatrix = [.. DefaultInverseMatrix];
    internal float[] OpsinBiases = [-Bias, -Bias, -Bias];
    internal float[] QuantBiases = [1f - 0.05465007330715401f, 1f - 0.07005449891748593f, 1f - 0.049935103337343655f, 0.145f];
    internal float[] Upsampling2 = [.. JxlUpsampling.Weights2], Upsampling4 = [.. JxlUpsampling.Weights4], Upsampling8 = [.. JxlUpsampling.Weights8];

    internal const float Bias = 0.0037930732552754493f;
    internal static ReadOnlySpan<float> DefaultInverseMatrix =>
    [
        11.031566901960783f, -9.866943921568629f, -0.16462299647058826f,
        -3.254147380392157f, 4.418770392156863f, -0.16462299647058826f,
        -3.6588512862745097f, 2.7129230470588235f, 1.9459282392156863f,
    ];

    /// <summary>Position of the first alpha channel among the extra channels, or -1.</summary>
    internal int AlphaChannel => Array.FindIndex(ExtraChannels, static e => e.Type == JxlExtraChannelType.Alpha);

    internal static JxlMetadata Read(ref JxlBitReader br)
    {
        if (br.Read(16) != 0x0AFF) throw CoderSupport.Corrupt("not a JPEG XL codestream");
        JxlMetadata m = new();
        (m.Width, m.Height) = JxlSize.Read(ref br);
        if (!br.Bool())
        {
            bool extra = br.Bool();
            if (extra)
            {
                m.Orientation = (int)br.Read(3) + 1;
                if (br.Bool()) JxlSize.Read(ref br);
                if (br.Bool()) m.Preview = JxlSize.ReadPreview(ref br);
                m.HasAnimation = br.Bool();
                if (m.HasAnimation)
                {
                    m.TicksNumerator = (int)br.U32(100, 0, 1000, 0, 1, 10, 1, 30);
                    m.TicksDenominator = (int)br.U32(1, 0, 1001, 0, 1, 8, 1, 10);
                    m.Loops = (int)br.U32(0, 0, 0, 3, 0, 16, 0, 32);
                    m.HasTimecodes = br.Bool();
                }
            }
            m.Depth = JxlBitDepth.Read(ref br);
            m.Is16BitSufficient = br.Bool();
            m.ExtraChannels = new JxlExtraChannel[br.U32(0, 0, 1, 0, 2, 4, 1, 12)];
            foreach (ref JxlExtraChannel e in m.ExtraChannels.AsSpan())
            {
                e = JxlExtraChannel.Read(ref br);
                br.Check();
            }
            m.IsXyb = br.Bool();
            m.Color = JxlColorEncoding.Read(ref br);
            if (extra && !br.Bool())
            {
                m.IntensityTarget = br.F16();
                m.MinNits = br.F16();
                bool relative = br.Bool();
                float below = br.F16();
                if (m.IntensityTarget <= 0 || m.MinNits < 0 || m.MinNits > m.IntensityTarget || below < 0 || relative && below > 1)
                    throw CoderSupport.Corrupt("tone mapping");
            }
            br.Extensions();
        }
        m.ReadTransform(ref br);
        br.Check();
        if (m.Color.WantsIcc) m.Color.Icc = JxlIcc.Read(ref br);
        return m;
    }

    private void ReadTransform(ref JxlBitReader br)
    {
        if (br.Bool()) return;
        if (IsXyb && !br.Bool())
        {
            HasDefaultTransform = false;
            ReadFloats(ref br, InverseMatrix);
            ReadFloats(ref br, OpsinBiases);
            ReadFloats(ref br, QuantBiases);
        }
        uint mask = br.Read(3);
        if ((mask & 1) != 0) ReadFloats(ref br, Upsampling2);
        if ((mask & 2) != 0) ReadFloats(ref br, Upsampling4);
        if ((mask & 4) != 0) ReadFloats(ref br, Upsampling8);

        static void ReadFloats(ref JxlBitReader br, float[] values)
        {
            foreach (ref float f in values.AsSpan()) f = br.F16();
        }
    }
}

internal enum JxlBlendMode { Replace, Add, Blend, AlphaWeightedAdd, Multiply }
internal enum JxlFrameType { Regular, Dc, ReferenceOnly, SkipProgressive }
internal enum JxlColorTransform { Xyb, None, YCbCr }

[Flags]
internal enum JxlFrameFlags { Noise = 1, Patches = 2, Splines = 16, UseDcFrame = 32, SkipDcSmoothing = 128 }

internal struct JxlBlending
{
    internal JxlBlendMode Mode;
    internal int Alpha, Source;
    internal bool Clamp;

    internal static JxlBlending Read(ref JxlBitReader br, int extraChannels, bool partial)
    {
        JxlBlending b = default;
        uint mode = br.U32(0, 0, 1, 0, 2, 0, 3, 2);
        if (mode > 4) throw CoderSupport.Corrupt("blend mode");
        b.Mode = (JxlBlendMode)mode;
        bool usesAlpha = extraChannels > 0 && b.Mode is JxlBlendMode.Blend or JxlBlendMode.AlphaWeightedAdd;
        if (usesAlpha)
        {
            b.Alpha = (int)br.U32(0, 0, 1, 0, 2, 0, 3, 3);
            if (b.Alpha >= extraChannels) throw CoderSupport.Corrupt("alpha channel");
        }
        if (usesAlpha || b.Mode == JxlBlendMode.Multiply) b.Clamp = br.Bool();
        if (b.Mode != JxlBlendMode.Replace || partial) b.Source = (int)br.Read(2);
        return b;
    }
}

internal sealed class JxlLoopFilter
{
    internal bool Gaborish = true;
    internal float[] GaborishWeights = [(float)(1.1 * 0.104699568f), (float)(1.1 * 0.055680538f), (float)(1.1 * 0.104699568f),
        (float)(1.1 * 0.055680538f), (float)(1.1 * 0.104699568f), (float)(1.1 * 0.055680538f)];
    internal int EpfIterations = 2;
    internal float[] SharpLut = [0f / 7, 1f / 7, 2f / 7, 3f / 7, 4f / 7, 5f / 7, 6f / 7, 1f];
    internal float[] ChannelScale = [40, 5, 3.5f];
    internal float QuantMul = 0.46f, Pass0SigmaScale = 0.9f, Pass2SigmaScale = 6.5f, BorderSadMul = 0.6666666666666666f, SigmaForModular = 1;

    internal static JxlLoopFilter Read(ref JxlBitReader br, bool modular)
    {
        JxlLoopFilter f = new();
        if (br.Bool()) return f;
        f.Gaborish = br.Bool();
        if (f.Gaborish && br.Bool())
        {
            for (int c = 0; c < 6; c += 2)
            {
                f.GaborishWeights[c] = br.F16();
                f.GaborishWeights[c + 1] = br.F16();
                if (Math.Abs(1f + (f.GaborishWeights[c] + f.GaborishWeights[c + 1]) * 4) < 1e-8) throw CoderSupport.Corrupt("filter weights");
            }
        }
        f.EpfIterations = (int)br.Read(2);
        if (f.EpfIterations > 0)
        {
            if (!modular && br.Bool()) foreach (ref float v in f.SharpLut.AsSpan()) v = br.F16();
            if (br.Bool())
            {
                foreach (ref float v in f.ChannelScale.AsSpan()) v = br.F16();
                // The flush levels are not used.
                br.F16();
                br.F16();
            }
            if (br.Bool())
            {
                if (!modular) f.QuantMul = br.F16();
                f.Pass0SigmaScale = br.F16();
                f.Pass2SigmaScale = br.F16();
                f.BorderSadMul = br.F16();
            }
            if (modular)
            {
                f.SigmaForModular = br.F16();
                if (f.SigmaForModular < 1e-8) throw CoderSupport.Corrupt("filter strength");
            }
        }
        br.Extensions();
        return f;
    }
}

internal sealed class JxlFrameHeader
{
    internal JxlFrameType Type;
    internal bool IsModular;
    internal JxlFrameFlags Flags;
    internal JxlColorTransform Transform;
    /// <summary>Of the three channels in the order Cb, Y, Cr.</summary>
    internal int[] HShift = new int[3], VShift = new int[3];
    internal int MaxHShift, MaxVShift;
    internal int Upsampling = 1;
    internal int[] ExtraUpsampling = [];
    internal int GroupSizeShift = 1;
    internal int XQmScale = 3, BQmScale = 2;
    internal int Passes = 1;
    internal int[] Downsample = [], LastPass = [], PassShift = [0];
    internal int DcLevel;
    internal bool HasCustomSize;
    internal int X0, Y0, Width, Height;
    internal JxlBlending Blending;
    internal JxlBlending[] ExtraBlending = [];
    internal uint Duration;
    internal bool IsLast = true;
    internal int SaveAsReference;
    internal bool SaveBeforeColorTransform;
    internal JxlLoopFilter Filter = new();

    internal bool Is444 => MaxHShift == 0 && MaxVShift == 0;
    internal bool Has(JxlFrameFlags flag) => (Flags & flag) != 0;
    internal bool IsShown => Type is JxlFrameType.Regular or JxlFrameType.SkipProgressive;
    internal bool CanBeReferenced => !IsLast && Type != JxlFrameType.Dc && (Duration == 0 || SaveAsReference != 0);

    internal static JxlFrameHeader Read(ref JxlBitReader br, JxlMetadata m, bool preview)
    {
        int width = preview ? m.Preview!.Value.Width : m.Width, height = preview ? m.Preview!.Value.Height : m.Height;
        int extras = m.ExtraChannels.Length;
        JxlFrameHeader h = new() { Width = width, Height = height, Transform = m.IsXyb ? JxlColorTransform.Xyb : JxlColorTransform.None };
        h.ExtraUpsampling = new int[extras];
        h.ExtraBlending = new JxlBlending[extras];
        for (int i = 0; i < extras; i++) h.ExtraUpsampling[i] = 1 << m.ExtraChannels[i].DimShift;
        if (br.Bool()) return h;
        h.Type = (JxlFrameType)br.Read(2);
        if (preview && h.Type != JxlFrameType.Regular) throw CoderSupport.Corrupt("preview frame");
        h.IsModular = br.Bool();
        h.Flags = (JxlFrameFlags)(br.U64() & 0xFF);
        if (!m.IsXyb && br.Bool()) h.Transform = JxlColorTransform.YCbCr;
        bool ownDc = !h.Has(JxlFrameFlags.UseDcFrame);
        if (h.Transform == JxlColorTransform.YCbCr && ownDc) h.ReadSubsampling(ref br);
        if (ownDc)
        {
            h.Upsampling = 1 << (int)br.Read(2);
            for (int i = 0; i < extras; i++)
            {
                int up = 1 << (int)br.Read(2) << m.ExtraChannels[i].DimShift;
                if (up < h.Upsampling || up > 8) throw CoderSupport.Corrupt("extra channel upsampling");
                h.ExtraUpsampling[i] = up;
            }
        }
        if (h.IsModular) h.GroupSizeShift = (int)br.Read(2);
        if (!h.IsModular && h.Transform == JxlColorTransform.Xyb) (h.XQmScale, h.BQmScale) = ((int)br.Read(3), (int)br.Read(3));
        else h.XQmScale = h.BQmScale = 2;
        if (h.Type != JxlFrameType.ReferenceOnly) h.ReadPasses(ref br);
        if (h.Type == JxlFrameType.Dc) h.DcLevel = (int)br.Read(2) + 1;
        bool partial = false;
        if (h.Type != JxlFrameType.Dc)
        {
            h.HasCustomSize = br.Bool();
            if (h.HasCustomSize)
            {
                if (h.IsShown)
                {
                    h.X0 = JxlBitReader.UnpackSigned(FrameNumber(ref br));
                    h.Y0 = JxlBitReader.UnpackSigned(FrameNumber(ref br));
                }
                uint w = FrameNumber(ref br), t = FrameNumber(ref br);
                if (w == 0 || t == 0 || w > int.MaxValue / 8 || t > int.MaxValue / 8) throw CoderSupport.Corrupt("frame size");
                (h.Width, h.Height) = ((int)w, (int)t);
                if (h.IsShown) partial = h.X0 > 0 || h.Y0 > 0 || (long)h.Width + h.X0 < width || (long)h.Height + h.Y0 < height;
            }
        }
        if (h.IsShown)
        {
            h.Blending = JxlBlending.Read(ref br, extras, partial);
            bool replaces = h.Blending.Mode == JxlBlendMode.Replace;
            for (int i = 0; i < extras; i++)
            {
                h.ExtraBlending[i] = JxlBlending.Read(ref br, extras, partial);
                replaces &= h.ExtraBlending[i].Mode == JxlBlendMode.Replace;
            }
            if (preview && (!replaces || h.HasCustomSize)) throw CoderSupport.Corrupt("preview frame");
            if (m.HasAnimation)
            {
                h.Duration = br.U32(0, 0, 1, 0, 0, 8, 0, 32);
                if (m.HasTimecodes) br.Read(32);
            }
            h.IsLast = br.Bool();
        }
        if (h.Type != JxlFrameType.Regular) h.IsLast = false;
        if (h.Type != JxlFrameType.Dc && !h.IsLast) h.SaveAsReference = (int)br.Read(2);
        if (h.Type == JxlFrameType.Dc) h.SaveBeforeColorTransform = true;
        else if (h.CanBeReferenced && h.Blending.Mode == JxlBlendMode.Replace && !partial && h.IsShown) h.SaveBeforeColorTransform = br.Bool();
        else if (h.Type == JxlFrameType.ReferenceOnly)
        {
            h.SaveBeforeColorTransform = br.Bool();
            if (!h.SaveBeforeColorTransform && (h.Width < width || h.Height < height)) throw CoderSupport.Corrupt("reference frame size");
        }
        br.Name();
        h.Filter = JxlLoopFilter.Read(ref br, h.IsModular);
        br.Extensions();
        br.Check();
        return h;
    }

    private static uint FrameNumber(ref JxlBitReader br) => br.U32(0, 8, 256, 11, 2304, 14, 18688, 30);

    private void ReadSubsampling(ref JxlBitReader br)
    {
        for (int c = 0; c < 3; c++)
        {
            uint mode = br.Read(2);
            (HShift[c], VShift[c]) = (mode is 1 or 2 ? 1 : 0, mode is 1 or 3 ? 1 : 0);
            MaxHShift = Math.Max(MaxHShift, HShift[c]);
            MaxVShift = Math.Max(MaxVShift, VShift[c]);
        }
        for (int c = 0; c < 3; c++) (HShift[c], VShift[c]) = (MaxHShift - HShift[c], MaxVShift - VShift[c]);
    }

    private void ReadPasses(ref JxlBitReader br)
    {
        Passes = (int)br.U32(1, 0, 2, 0, 3, 0, 4, 3);
        PassShift = new int[Passes];
        if (Passes == 1) return;
        int count = (int)br.U32(0, 0, 1, 0, 2, 0, 3, 1);
        if (count > Passes) throw CoderSupport.Corrupt("passes");
        for (int i = 0; i < Passes - 1; i++) PassShift[i] = (int)br.Read(2);
        Downsample = new int[count];
        LastPass = new int[count];
        for (int i = 0; i < count; i++)
        {
            Downsample[i] = 1 << (int)br.Read(2);
            if (i > 0 && Downsample[i] >= Downsample[i - 1]) throw CoderSupport.Corrupt("passes");
        }
        for (int i = 0; i < count; i++)
        {
            LastPass[i] = (int)br.U32(0, 0, 1, 0, 2, 0, 0, 3);
            if (i > 0 && LastPass[i] <= LastPass[i - 1] || LastPass[i] >= Passes) throw CoderSupport.Corrupt("passes");
        }
    }

    /// <summary>The range of channel shifts that a pass of modular data carries.</summary>
    internal (int Min, int Max) DownsamplingBracket(int pass)
    {
        int max = 2, min = 3;
        for (int i = 0; ; i++)
        {
            for (int j = 0; j < Downsample.Length; j++)
                if (i == LastPass[j]) min = System.Numerics.BitOperations.Log2((uint)Downsample[j]);
            if (i == Passes - 1) min = 0;
            if (i == pass) return (min, max);
            max = min - 1;
        }
    }
}

/// <summary>FrameDimensions.</summary>
internal readonly struct JxlFrameSize
{
    internal readonly int GroupDim, DcGroupDim, FullWidth, FullHeight, Width, Height, WidthPadded, HeightPadded;
    internal readonly int BlocksX, BlocksY, GroupsX, GroupsY, DcGroupsX, DcGroupsY;

    internal int Groups => GroupsX * GroupsY;
    internal int DcGroups => DcGroupsX * DcGroupsY;

    internal JxlFrameSize(int width, int height, int groupSizeShift, int maxHShift, int maxVShift, bool modular, int upsampling)
    {
        GroupDim = 128 << groupSizeShift;
        DcGroupDim = GroupDim * 8;
        (FullWidth, FullHeight) = (width, height);
        Width = DivCeil(width, upsampling);
        Height = DivCeil(height, upsampling);
        BlocksX = DivCeil(Width, 8 << maxHShift) << maxHShift;
        BlocksY = DivCeil(Height, 8 << maxVShift) << maxVShift;
        WidthPadded = modular ? Width : BlocksX * 8;
        HeightPadded = modular ? Height : BlocksY * 8;
        GroupsX = DivCeil(Width, GroupDim);
        GroupsY = DivCeil(Height, GroupDim);
        DcGroupsX = DivCeil(BlocksX, GroupDim);
        DcGroupsY = DivCeil(BlocksY, GroupDim);
        if ((long)GroupsX * GroupsY > 65536) throw CoderSupport.Corrupt("too many groups");
    }

    internal static int DivCeil(int a, int b) => (int)(((long)a + b - 1) / b);
}
