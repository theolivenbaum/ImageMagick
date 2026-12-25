namespace MagickSharp.Operators.Drawing;

internal struct PointD(double x, double y)
{
    public double X = x, Y = y;
}

/// <summary>x' = Sx*x + Ry*y + Tx, y' = Rx*x + Sy*y + Ty (MagickCore's AffineMatrix).</summary>
internal record struct Affine(double Sx, double Rx, double Ry, double Sy, double Tx, double Ty)
{
    public static readonly Affine Identity = new(1, 0, 0, 1, 0, 0);

    /// <summary>ExpandAffine(): the mean scale factor.</summary>
    public readonly double Expansion => Math.Sqrt(Math.Abs(Sx * Sy - Rx * Ry));

    /// <remarks>
    /// Fused as GCC contracts the original here and in the tracers: shapes often end exactly on a pixel boundary, where the
    /// last bit decides whether a row or column is painted.
    /// </remarks>
    public readonly PointD Transform(PointD p) => new(Dot(Sx, p.X, Ry, p.Y) + Tx, Dot(Rx, p.X, Sy, p.Y) + Ty);

    /// <summary>a * b + c * d with one rounding fewer.</summary>
    internal static double Dot(double a, double b, double c, double d) => Math.FusedMultiplyAdd(a, b, c * d);

    public readonly bool IsIdentity =>
        Math.Abs(Sx - 1.0) < Quantum.Epsilon && Math.Abs(Rx) < Quantum.Epsilon && Math.Abs(Ry) < Quantum.Epsilon
        && Math.Abs(Sy - 1.0) < Quantum.Epsilon && Math.Abs(Tx) < Quantum.Epsilon && Math.Abs(Ty) < Quantum.Epsilon;

    /// <summary>This transform with <paramref name="a"/> applied first.</summary>
    public readonly Affine Compose(in Affine a) => new(
        Dot(Sx, a.Sx, Ry, a.Rx), Dot(Rx, a.Sx, Sy, a.Rx), Dot(Sx, a.Ry, Ry, a.Sy), Dot(Rx, a.Ry, Sy, a.Sy),
        Dot(Sx, a.Tx, Ry, a.Ty) + Tx, Dot(Rx, a.Tx, Sy, a.Ty) + Ty);

    public readonly Affine Inverse()
    {
        double d = Quantum.SafeReciprocal(Sx * Sy - Rx * Ry);
        double sx = d * Sy, rx = d * -Rx, ry = d * -Ry, sy = d * Sx;
        return new(sx, rx, ry, sy, -Tx * sx - Ty * ry, -Tx * rx - Ty * sy);
    }
}

internal enum PrimitiveType : byte
{
    Undefined, Alpha, Arc, Bezier, Circle, Color, Ellipse, Image, Line, Path, Point, Polygon, Polyline, Rectangle,
    RoundRectangle, Text,
}

internal enum PaintMethod : byte { Undefined, Point, Replace, Floodfill, FillToBorder, Reset }

internal enum FillRule : byte { Undefined, EvenOdd, NonZero }

internal enum LineCap : byte { Undefined, Butt, Round, Square }

internal enum LineJoin : byte { Undefined, Miter, Round, Bevel }

internal enum TextAlign : byte { Undefined, Left, Center, Right, Start = Left, Middle = Center, End = Right }

internal enum TextDecoration : byte { Undefined, None, Underline, Overline, LineThrough }

internal enum GradientType : byte { Undefined, Linear, Radial }

internal enum ClipUnits : byte { Undefined, UserSpace, UserSpaceOnUse, ObjectBoundingBox }

internal enum Compliance : byte { Undefined, No, CSS, SVG, X11, XPM, MVG }

internal enum TextDirection : byte
{
    Undefined, RightToLeft, LeftToRight, TopToBottom, RTL = RightToLeft, LTR = LeftToRight, TTB = TopToBottom,
}

/// <summary>One traced point. The first point of a subpath carries its point count and closed flag.</summary>
internal struct PrimitiveInfo
{
    public PointD Point;
    public int Coordinates;
    public PrimitiveType Primitive;
    public PaintMethod Method;
    public bool Closed;
}

internal struct Bounds
{
    public double X1, Y1, X2, Y2;
}

/// <summary>Drawing state (MagickCore's DrawInfo). Clone() makes a graphic context; pattern images are shared, never edited.</summary>
internal sealed class DrawInfo
{
    public const int MaxRecursionDepth = 400;

    public static readonly PixelColor Black = new(0, 0, 0);
    public static readonly PixelColor TransparentWhite = new(Quantum.Range, Quantum.Range, Quantum.Range, 0);
    public static readonly PixelColor TransparentBlack = new(0, 0, 0, 0);

    public string? Id, Primitive, Text, Geometry, Font, Family, Density, ClipMask;
    public Compliance Compliance;
    public Affine Affine = Affine.Identity;
    public Gravity Gravity;
    public PixelColor Fill = Black, Stroke = TransparentWhite, Undercolor = TransparentBlack;
    public PixelColor BorderColor = PixelColor.FromBytes(223, 223, 223);
    public double FillAlpha = Quantum.Range, StrokeAlpha = Quantum.Range;
    public Image? FillPattern, StrokePattern;

    /// <summary>False when the image has the property type:hinting=off.</summary>
    public bool Hinting = true;
    public FontStyle Style;
    public FontStretch Stretch;

    /// <summary>100 to 900, or 0 for normal.</summary>
    public int Weight;

    /// <summary>The font found for the settings above, with those it was found for.</summary>
    public SelectedFont? Type;
    public double StrokeWidth = 1.0;
    public bool StrokeAntialias = true, TextAntialias = true;
    public FillRule FillRule = FillRule.EvenOdd;
    public LineCap LineCap = LineCap.Butt;
    public LineJoin LineJoin = LineJoin.Miter;
    public ulong MiterLimit = 10;

    /// <summary>Dash lengths ending with a 0, or null.</summary>
    public double[]? DashPattern;
    public double DashOffset;
    public TextDecoration Decorate = TextDecoration.None;
    public string Compose = "over";
    public double PointSize = 12.0, Kerning, InterlineSpacing, InterwordSpacing;
    public TextDirection Direction;

    /// <summary>-word-break break-word: captions break anywhere.</summary>
    public bool WordBreak;
    public TextAlign Align;
    public GradientType GradientType;
    public Bounds Bounds;
    public bool ClipPath, Render = true;
    public float[]? ClippingMask, CompositeMask;

    /// <summary>Shared budget of nested macro, mask and pattern renders, bounding the work a small MVG can ask for.</summary>
    public ExpansionBudget Budget = new();

    /// <summary>True for primitives that come from a document: they may not name files.</summary>
    public bool Untrusted;

    public DrawInfo Clone() => (DrawInfo)MemberwiseClone();
}

internal sealed record SelectedFont(string? Font, string? Family, FontStyle Style, FontStretch Stretch, int Weight, string File, int Index);

internal sealed class ExpansionBudget
{
    private const int Limit = 262144, MaskCost = 64;
    private const double MaskArea = 262144.0;
    private int _used;

    public void ChargeMacro(string name)
    {
        if (_used++ >= Limit) throw new MagickException($"vector graphics expanded too much `{name}'");
    }

    public void ChargeArea(string name, double area)
    {
        double units = !double.IsFinite(area) || area < 0 ? Limit : Math.Max(Math.Ceiling(area / MaskArea), 1.0);
        double cost = units * MaskCost;
        if (cost > Limit || _used > Limit - cost) throw new MagickException($"vector graphics expanded too much `{name}'");
        _used += (int)cost;
    }
}
