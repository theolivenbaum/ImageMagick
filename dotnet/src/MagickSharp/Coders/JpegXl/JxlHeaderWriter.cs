// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
namespace MagickSharp.Coders.JpegXl;

/// <summary>Writes what <see cref="JxlMetadata"/> and <see cref="JxlFrameHeader"/> read.</summary>
internal static class JxlHeaderWriter
{
    private static void Write(JxlBitWriter w, JxlBitDepth d)
    {
        w.Write(d.IsFloat);
        if (!d.IsFloat)
        {
            w.U32((uint)d.Bits, 8, 0, 10, 0, 12, 0, 1, 6);
            return;
        }
        w.U32((uint)d.Bits, 32, 0, 16, 0, 24, 0, 1, 6);
        w.Write(4, (uint)d.ExponentBits - 1);
    }

    private static void WriteSize(JxlBitWriter w, int width, int height)
    {
        int ratio = 0;
        for (int i = 1; i <= 7 && ratio == 0; i++) if (JxlSize.Width(i, (uint)height) == width) ratio = i;
        bool small = height <= 256 && height % 8 == 0 && (ratio != 0 || width <= 256 && width % 8 == 0);
        w.Write(small);
        WriteOne(height);
        w.Write(3, (uint)ratio);
        if (ratio == 0) WriteOne(width);

        void WriteOne(int v)
        {
            if (small) w.Write(5, (uint)v / 8 - 1);
            else w.U32((uint)v, 1, 9, 1, 13, 1, 18, 1, 30);
        }
    }

    private static bool IsDefault(JxlColorEncoding c) => !c.WantsIcc && c.Intent == 1 && c.IsSameSpace(new());

    private static void Write(JxlBitWriter w, JxlColorEncoding c)
    {
        w.Write(IsDefault(c));
        if (IsDefault(c)) return;
        w.Write(c.WantsIcc);
        w.Enum((int)c.Space);
        if (c.WantsIcc) return;
        w.Enum((int)c.WhitePoint);
        if (c.WhitePoint == JxlWhitePoint.Custom) WriteCustom(c.Custom.AsSpan(0, 2));
        if (c.HasPrimaries)
        {
            w.Enum((int)c.Primaries);
            if (c.Primaries == JxlPrimaries.Custom) WriteCustom(c.Custom.AsSpan(2, 6));
        }
        w.Write(c.GammaUnits != 0);
        if (c.GammaUnits != 0) w.Write(24, (uint)c.GammaUnits);
        else w.Enum((int)c.Transfer);
        w.Enum(c.Intent);

        void WriteCustom(ReadOnlySpan<int> values)
        {
            foreach (int v in values) w.U32(JxlBitWriter.PackSigned(v), 0, 19, 524288, 19, 1048576, 20, 2097152, 21);
        }
    }

    /// <summary>The headers of the codestream, with the profile.</summary>
    internal static void Write(JxlBitWriter w, JxlMetadata m)
    {
        w.Write(16, 0x0AFF);
        WriteSize(w, m.Width, m.Height);
        bool extra = m.Orientation != 1 || m.HasAnimation;
        if (!extra && m.IsXyb && m.Is16BitSufficient && m.ExtraChannels.Length == 0 && m.Depth is { IsFloat: false, Bits: 8 } && IsDefault(m.Color))
        {
            // All default, and so is the transform.
            w.Write(2, 3);
            w.Align();
            return;
        }
        w.Write(false);
        w.Write(extra);
        if (extra)
        {
            w.Write(3, (uint)m.Orientation - 1);
            // Neither an intrinsic size nor a preview.
            w.Write(2, 0);
            w.Write(m.HasAnimation);
            if (m.HasAnimation)
            {
                w.U32((uint)m.TicksNumerator, 100, 0, 1000, 0, 1, 10, 1, 30);
                w.U32((uint)m.TicksDenominator, 1, 0, 1001, 0, 1, 8, 1, 10);
                w.U32((uint)m.Loops, 0, 0, 0, 3, 0, 16, 0, 32);
                w.Write(m.HasTimecodes);
            }
        }
        Write(w, m.Depth);
        w.Write(m.Is16BitSufficient);
        w.U32((uint)m.ExtraChannels.Length, 0, 0, 1, 0, 2, 4, 1, 12);
        foreach (JxlExtraChannel e in m.ExtraChannels)
        {
            bool isDefault = e.Depth is { IsFloat: false, Bits: 8 };
            w.Write(isDefault);
            if (isDefault) continue;
            w.Enum((int)e.Type);
            Write(w, e.Depth);
            w.U32((uint)e.DimShift, 0, 0, 3, 0, 4, 0, 1, 3);
            // No name.
            w.Write(2, 0);
            w.Write(e.IsPremultiplied);
        }
        w.Write(m.IsXyb);
        Write(w, m.Color);
        // Default tone mapping, no extensions, default transform.
        if (extra) w.Write(true);
        w.U64(0);
        w.Write(true);
        if (m.Color.WantsIcc) JxlIcc.Write(w, m.Color.Icc);
        w.Align();
    }

    private static void Write(JxlBitWriter w, JxlBlending b, int extras, bool partial)
    {
        w.U32((uint)b.Mode, 0, 0, 1, 0, 2, 0, 3, 2);
        bool usesAlpha = extras > 0 && b.Mode is JxlBlendMode.Blend or JxlBlendMode.AlphaWeightedAdd;
        if (usesAlpha) w.U32((uint)b.Alpha, 0, 0, 1, 0, 2, 0, 3, 3);
        if (usesAlpha || b.Mode == JxlBlendMode.Multiply) w.Write(b.Clamp);
        if (b.Mode != JxlBlendMode.Replace || partial) w.Write(2, (uint)b.Source);
    }

    /// <summary>The header of a regular frame of one pass.</summary>
    internal static void Write(JxlBitWriter w, JxlFrameHeader h, JxlMetadata m)
    {
        int extras = m.ExtraChannels.Length;
        w.Write(false);
        w.Write(2, (uint)h.Type);
        w.Write(h.IsModular);
        w.U64((ulong)h.Flags);
        if (!m.IsXyb) w.Write(h.Transform == JxlColorTransform.YCbCr);
        // No upsampling.
        if (!h.Has(JxlFrameFlags.UseDcFrame)) w.Write(2 + 2 * extras, 0);
        if (h.IsModular) w.Write(2, (uint)h.GroupSizeShift);
        else if (h.Transform == JxlColorTransform.Xyb) w.Write(6, (uint)(h.XQmScale | h.BQmScale << 3));
        w.U32(1, 1, 0, 2, 0, 3, 0, 4, 3);
        if (h.Type == JxlFrameType.Dc) w.Write(2, (uint)h.DcLevel - 1);
        else
        {
            w.Write(h.HasCustomSize);
            if (h.HasCustomSize)
            {
                FrameNumber(JxlBitWriter.PackSigned(h.X0));
                FrameNumber(JxlBitWriter.PackSigned(h.Y0));
                FrameNumber((uint)h.Width);
                FrameNumber((uint)h.Height);
            }
            bool partial = h.HasCustomSize && (h.X0 > 0 || h.Y0 > 0 || (long)h.Width + h.X0 < m.Width || (long)h.Height + h.Y0 < m.Height);
            Write(w, h.Blending, extras, partial);
            foreach (JxlBlending b in h.ExtraBlending) Write(w, b, extras, partial);
            if (m.HasAnimation) w.U32(h.Duration, 0, 0, 1, 0, 0, 8, 0, 32);
            w.Write(h.IsLast);
            if (!h.IsLast) w.Write(2, (uint)h.SaveAsReference);
            if (h.CanBeReferenced && h.Blending.Mode == JxlBlendMode.Replace && !partial) w.Write(h.SaveBeforeColorTransform);
        }
        // No name.
        w.Write(2, 0);
        JxlLoopFilter f = h.Filter;
        bool isDefault = f.Gaborish && f.EpfIterations == 2 && !h.IsModular;
        w.Write(isDefault);
        if (!isDefault)
        {
            w.Write(f.Gaborish);
            if (f.Gaborish) w.Write(false);
            w.Write(2, (uint)f.EpfIterations);
            // Default levels, weights and strength.
            if (f.EpfIterations > 0) w.Write(3, 0);
            w.U64(0);
        }
        w.U64(0);

        void FrameNumber(uint v) => w.U32(v, 0, 8, 256, 11, 2304, 14, 18688, 30);
    }

    /// <summary>WriteGroupOffsets().</summary>
    internal static void WriteToc(JxlBitWriter w, JxlBitWriter[] sections)
    {
        w.Write(false);
        w.Align();
        foreach (JxlBitWriter s in sections) w.U32((uint)s.Written.Length, 0, 10, 1024, 14, 17408, 22, 4211712, 30);
        w.Align();
    }
}
