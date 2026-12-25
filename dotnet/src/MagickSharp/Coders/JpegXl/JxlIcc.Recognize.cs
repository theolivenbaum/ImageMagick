// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using MagickSharp.Icc;

namespace MagickSharp.Coders.JpegXl;

using Xyz = MagickSharp.Icc.Xyz;

internal static partial class JxlIcc
{
    /// <summary>
    /// SetFieldsFromICC() and DecideIfWantICC(): the enumerated encoding that means the same as a profile, or null. PQ and HLG
    /// are left out, as they imply another brightness.
    /// </summary>
    internal static JxlColorEncoding? Recognize(IccProfile p, byte[] icc)
    {
        if (p.Space is not (IccSpace.Rgb or IccSpace.Gray) || p.IsLink || icc[67] > 3 || icc[64] != 0 || icc[65] != 0 || icc[66] != 0) return null;
        JxlColorEncoding c = new() { Space = p.Space == IccSpace.Gray ? JxlColorSpace.Gray : JxlColorSpace.Rgb, Intent = icc[67] };
        try
        {
            IccPipeline own = IccPipeline.Link([(p, IccIntent.Relative)], false);
            Xyz white = UnadaptedWhite(p, own);
            if (!SetWhite(c, white) || !c.IsGray && !SetPrimaries(c, p, own, white)) return null;
            foreach (JxlTransfer t in (ReadOnlySpan<JxlTransfer>)[JxlTransfer.Bt709, JxlTransfer.Linear, JxlTransfer.Srgb, JxlTransfer.Dci])
            {
                c.Transfer = t;
                if (Create(c) is { } known && IsEquivalent(own, IccPipeline.Link([(new(known), IccIntent.Relative)], false), c.IsGray)) return c;
            }
        }
        catch (MagickException)
        {
            // Not a profile that can be looked into: it stays as it is.
        }
        return null;
    }

    private static Xyz ToXyz(IccPipeline p, params ReadOnlySpan<float> color)
    {
        (float x, float y, float z) = p.Run(color);
        return p.Output == IccSpace.Lab ? Xyz.FromLab(x * 100.0, y * 255.0 - 128, z * 255.0 - 128)
            : new(x * IccPipeline.MaxXyz, y * IccPipeline.MaxXyz, z * IccPipeline.MaxXyz);
    }

    private static Xyz UnadaptedWhite(IccProfile p, IccPipeline own)
    {
        if (!p.Has("chad") && p.ReadXyz("wtpt") is { } white) return white;
        Xyz v = p.Space == IccSpace.Gray ? ToXyz(own, 1) : ToXyz(own, 1, 1, 1), media = p.WhitePoint;
        if (p.ChromaticAdaptation.Invert() is not { } undo) return default;
        v = undo * v;
        return new(v.X * media.X / Xyz.D50.X, v.Y * media.Y / Xyz.D50.Y, v.Z * media.Z / Xyz.D50.Z);
    }

    /// <summary>ApproxEq() as built with Little CMS.</summary>
    private static bool IsNear(double a, double b) => Math.Abs(a - b) <= 8e-5;

    private static (double X, double Y) Chromaticity(Xyz v)
    {
        double sum = v.X + v.Y + v.Z;
        return (v.X / sum, v.Y / sum);
    }

    /// <summary>In millionths.</summary>
    private static bool Set(JxlColorEncoding c, int at, (double X, double Y) v)
    {
        if (!(Math.Abs(v.X) <= 4 && Math.Abs(v.Y) <= 4) || v.X == 0 || v.Y == 0) return false;
        c.Custom[at] = (int)Math.Round(v.X * 1e6, MidpointRounding.AwayFromZero);
        c.Custom[at + 1] = (int)Math.Round(v.Y * 1e6, MidpointRounding.AwayFromZero);
        // What the header can hold.
        return Math.Max(Math.Abs(c.Custom[at]), Math.Abs(c.Custom[at + 1])) < 1 << 21;
    }

    private static bool SetWhite(JxlColorEncoding c, Xyz white)
    {
        (double x, double y) = Chromaticity(white);
        c.WhitePoint = IsNear(x, 0.3127) && IsNear(y, 0.3290) ? JxlWhitePoint.D65 : IsNear(x, 1.0 / 3) && IsNear(y, 1.0 / 3) ? JxlWhitePoint.E
            : IsNear(x, 0.314) && IsNear(y, 0.351) ? JxlWhitePoint.Dci : JxlWhitePoint.Custom;
        return c.WhitePoint != JxlWhitePoint.Custom || Set(c, 0, (x, y));
    }

    private static bool SetPrimaries(JxlColorEncoding c, IccProfile p, IccPipeline own, Xyz white)
    {
        Xyz r, g, b;
        if (p.ReadXyz("rXYZ") is { } tr && p.ReadXyz("gXYZ") is { } tg && p.ReadXyz("bXYZ") is { } tb) (r, g, b) = (tr, tg, tb);
        else (r, g, b) = (ToXyz(own, 1, 0, 0), ToXyz(own, 0, 1, 0), ToXyz(own, 0, 0, 1));
        if (Matrix3.Adaptation(new(0.96420288, 1, 0.82490540), white) is not { } adapt) return false;
        (double X, double Y) xr = Chromaticity(adapt * r), xg = Chromaticity(adapt * g), xb = Chromaticity(adapt * b);
        if (Are(0.64, 0.33, 0.30, 0.60, 0.15, 0.06)) c.Primaries = JxlPrimaries.Srgb;
        else if (Are(0.708, 0.292, 0.170, 0.797, 0.131, 0.046)) c.Primaries = JxlPrimaries.Bt2100;
        else if (Are(0.680, 0.320, 0.265, 0.690, 0.150, 0.060)) c.Primaries = JxlPrimaries.P3;
        else
        {
            c.Primaries = JxlPrimaries.Custom;
            return Set(c, 2, xr) && Set(c, 4, xg) && Set(c, 6, xb);
        }
        return true;

        bool Are(double rx, double ry, double gx, double gy, double bx, double by)
            => IsNear(xr.X, rx) && IsNear(xr.Y, ry) && IsNear(xg.X, gx) && IsNear(xg.Y, gy) && IsNear(xb.X, bx) && IsNear(xb.Y, by);
    }

    /// <summary>ProfileEquivalentToICC(): both give the same colours for samples from dark to bright.</summary>
    private static bool IsEquivalent(IccPipeline a, IccPipeline b, bool gray)
    {
        const double First = 1e-3, Step = 0.2, Tolerance = 2e-4;
        if (gray)
        {
            for (double v = First; v < 1; v += Step / 8) if (!(Math.Abs(ToXyz(a, (float)v).X - ToXyz(b, (float)v).X) <= Tolerance)) return false;
            return true;
        }
        for (double r = First; r < 1; r += Step)
            for (double g = First; g < 1; g += Step)
                for (double v = First; v < 1; v += Step)
                {
                    Xyz x = ToXyz(a, (float)r, (float)g, (float)v), y = ToXyz(b, (float)r, (float)g, (float)v);
                    if (!(Math.Abs(x.X - y.X) <= Tolerance && Math.Abs(x.Y - y.Y) <= Tolerance && Math.Abs(x.Z - y.Z) <= Tolerance)) return false;
                }
        return true;
    }
}
