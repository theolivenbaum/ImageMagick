using System.Globalization;

namespace MagickSharp.Operators;

public enum KernelType
{
    Undefined, Unity, Gaussian, DoG, LoG, Blur, Comet, Binomial, Laplacian, Sobel, FreiChen, Roberts, Prewitt, Compass,
    Kirsch, Diamond, Square, Rectangle, Octagon, Disk, Plus, Cross, Ring, Peaks, Edges, Corners, Diagonals, LineEnds,
    LineJunctions, Ridges, ConvexHull, ThinSE, Skeleton, Chebyshev, Manhattan, Octagonal, Euclidean, UserDefined,
}

/// <summary>
/// A morphology/convolution kernel, possibly the head of a list. Port of KernelInfo and its helpers in
/// MagickCore/morphology.c. NaN elements are not part of the neighbourhood.
/// </summary>
public sealed class Kernel
{
    /// <summary>Upper bound on elements, so a hostile specification cannot exhaust memory.</summary>
    private const long MaxElements = 1L << 27;
    private const double Nan = double.NaN;
    private static readonly double Sqrt2 = Math.Sqrt(2.0);

    public KernelType Type { get; private set; }
    public int Width { get; private set; }
    public int Height { get; private set; }
    /// <summary>Origin column.</summary>
    public int X { get; private set; }
    /// <summary>Origin row.</summary>
    public int Y { get; private set; }
    public double[] Values { get; private set; } = [];
    public double Minimum { get; private set; }
    public double Maximum { get; private set; }
    public double NegativeRange { get; private set; }
    public double PositiveRange { get; private set; }
    public double Angle { get; private set; }
    public Kernel? Next { get; private set; }

    /// <summary>Convolve in double precision, for results that a later step is sensitive to.</summary>
    internal bool Precise { get; set; }

    private Kernel(KernelType type) => Type = type;

    /// <summary>A kernel from explicit values, with its origin in the middle.</summary>
    public Kernel(int width, int height, double[] values) : this(width, height, values, (width - 1) / 2, (height - 1) / 2) { }

    /// <summary>A kernel from explicit values and an origin.</summary>
    public Kernel(int width, int height, double[] values, int x, int y)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(values.Length, checked(width * height));
        Type = KernelType.UserDefined;
        (Width, Height, Values) = (width, height, values);
        (X, Y) = (x, y);
        ComputeMetadata();
    }

    private Kernel Last
    {
        get
        {
            Kernel k = this;
            while (k.Next is not null) k = k.Next;
            return k;
        }
    }

    /// <summary>CloneKernelInfo(): copies the whole list.</summary>
    public Kernel Clone()
    {
        Kernel c = (Kernel)MemberwiseClone();
        c.Values = (double[])Values.Clone();
        c.Next = Next?.Clone();
        return c;
    }

    // ---------------------------------------------------------------- parsing

    /// <summary>AcquireKernelInfo(): "WxH+X+Y:v,v,..." arrays, old style square lists, named kernels, ';' lists.</summary>
    public static Kernel Parse(string text)
        => TryParse(text) ?? throw new MagickException($"unable to parse kernel '{text}'");

    public static Kernel? TryParse(string text)
    {
        if (text.StartsWith('@')) text = File.ReadAllText(text[1..]).TrimEnd('\n', '\r');
        Kernel? list = null;
        int p = 0;
        while (true)
        {
            int start = p, scan = p;
            string token = NextToken(text, ref scan);
            if (token.Length == 0) break;
            if (token != ";")
            {
                Kernel? k = char.IsAsciiLetter(token[0]) ? ParseName(text[start..]) : ParseArray(text[start..]);
                if (k is null) return null;
                if (list is null) list = k;
                else list.Last.Next = k;
            }
            p = text.IndexOf(';', start);
            if (p < 0) break;
            p++;
        }
        return list;
    }

    /// <summary>GetNextToken(), the subset that can occur in a kernel specification.</summary>
    internal static string NextToken(string s, ref int p)
    {
        while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
        int start = p;
        string token = "";
        if (p < s.Length)
        {
            if (s[p] is '"' or '\'' or '`' or '{')
            {
                char escape = s[p] switch { '`' => '\'', '{' => '}', _ => s[p] };
                int close = s.IndexOf(escape, p + 1);
                if (close < 0) close = s.Length;
                token = s[(p + 1)..close];
                p = Math.Min(close + 1, s.Length);
            }
            else
            {
                Geometry.ReadDouble(s, ref p);
                if (p != start)
                {
                    if (p < s.Length && s[p] == '%') p++;
                }
                else if (!char.IsAsciiLetter(s[p]) && s[p] is not ('#' or '<')) p++;
                else
                {
                    while (p < s.Length && !char.IsWhiteSpace(s[p]) && s[p] is not ('=' or ',' or ':' or ';')
                        && !(p > start && s[p] == '<'))
                        if (s[p++] == '>') break;
                }
                token = s[start..p];
            }
        }
        while (p < s.Length && char.IsWhiteSpace(s[p])) p++;
        return token;
    }

    private static Kernel? ParseArray(string s)
    {
        int end = s.IndexOf(';'), p = 0;
        if (end < 0) end = s.Length;
        Kernel k = new(KernelType.UserDefined);
        GeometryFlags flags = GeometryFlags.None;
        int colon = s.IndexOf(':');
        if (colon >= 0 && colon < end)
        {
            flags = Geometry.Parse(s[..colon], out GeometryInfo g);
            if ((flags & GeometryFlags.Rho) == 0) g.Rho = g.Sigma;
            if (g.Rho < 1.0) g.Rho = 1.0;
            if (g.Sigma < 1.0) g.Sigma = g.Rho;
            if (g.Xi < 0.0 || g.Psi < 0.0 || !k.Allocate(g.Rho, g.Sigma)) return null;
            k.X = (flags & GeometryFlags.Xi) != 0 ? ToInt(g.Xi) : (k.Width - 1) / 2;
            k.Y = (flags & GeometryFlags.Psi) != 0 ? ToInt(g.Psi) : (k.Height - 1) / 2;
            if (k.X >= k.Width || k.Y >= k.Height) return null;
            p = colon + 1;
        }
        else
        {
            while (p < s.Length && (char.IsWhiteSpace(s[p]) || s[p] == '\'')) p++;
            int first = p, count = 0;
            for (; p < end; count++) if (NextToken(s, ref p) == ",") NextToken(s, ref p);
            int side = (int)Math.Sqrt(count + 1.0);
            k.Allocate(side, side);
            k.X = k.Y = (side - 1) / 2;
            p = first;
        }
        (k.Minimum, k.Maximum) = (double.MaxValue, -double.MaxValue);
        int i = 0;
        string token;
        for (; i < k.Values.Length && p < end; i++)
        {
            token = NextToken(s, ref p);
            if (token == ",") token = NextToken(s, ref p);
            if (token == "-" || token.Equals("nan", StringComparison.OrdinalIgnoreCase)) { k.Values[i] = Nan; continue; }
            double v = OptionParser.Number(token);
            k.Values[i] = v;
            if (v < 0) k.NegativeRange += v; else k.PositiveRange += v;
            k.Minimum = Math.Min(k.Minimum, v);
            k.Maximum = Math.Max(k.Maximum, v);
        }
        token = NextToken(s, ref p);
        if (token.Length != 0 && token[0] is not (';' or '\'')) return null;
        if (i < k.Values.Length || k.Minimum == double.MaxValue) return null;
        k.ExpandByFlags(flags);
        return k;
    }

    private void ExpandByFlags(GeometryFlags flags)
    {
        if ((flags & GeometryFlags.Area) != 0) ExpandRotate(45.0);
        else if ((flags & GeometryFlags.Greater) != 0) ExpandRotate(90.0);
        else if ((flags & GeometryFlags.Less) != 0) ExpandMirror();
    }

    private static Kernel? ParseName(string s)
    {
        int p = 0;
        string name = NextToken(s, ref p);
        if (!OptionParser.TryEnum(name, out KernelType type) || type is KernelType.UserDefined or KernelType.Undefined)
            return null;
        while (p < s.Length && (char.IsWhiteSpace(s[p]) || s[p] is ',' or ':')) p++;
        int end = s.IndexOf(';', p);
        GeometryFlags f = Geometry.Parse(end < 0 ? s[p..] : s[p..end], out GeometryInfo g);
        switch (type)
        {
            case KernelType.Unity:
                if ((f & GeometryFlags.Rho) == 0) g.Rho = 1.0;
                break;
            case KernelType.Square or KernelType.Diamond or KernelType.Octagon or KernelType.Disk or KernelType.Plus
                or KernelType.Cross:
                if ((f & GeometryFlags.Sigma) == 0) g.Sigma = 1.0;
                break;
            case KernelType.Ring:
                if ((f & GeometryFlags.Xi) == 0) g.Xi = 1.0;
                break;
            case KernelType.Rectangle:
                if ((f & GeometryFlags.Rho) == 0) g.Rho = g.Sigma;
                if (g.Rho < 1.0) g.Rho = 3;
                if (g.Sigma < 1.0) g.Sigma = g.Rho;
                if ((f & GeometryFlags.Xi) == 0) g.Xi = (ToInt(g.Rho) - 1) / 2;
                if ((f & GeometryFlags.Psi) == 0) g.Psi = (ToInt(g.Sigma) - 1) / 2;
                break;
            case KernelType.Chebyshev or KernelType.Manhattan or KernelType.Octagonal or KernelType.Euclidean:
                if ((f & GeometryFlags.Sigma) == 0) g.Sigma = 100.0;
                else if ((f & GeometryFlags.Aspect) != 0) g.Sigma = Quantum.Range / (g.Sigma + 1);
                else if ((f & GeometryFlags.Percent) != 0) g.Sigma *= Quantum.Range / 100.0;
                break;
        }
        Kernel? k = BuiltIn(type, g);
        if (k is { Next: null }) k.ExpandByFlags(f);
        return k;
    }

    // ---------------------------------------------------------------- generation

    private static int ToInt(double v) => double.IsNaN(v) ? 0 : (int)Math.Clamp(v, int.MinValue, int.MaxValue);

    private bool Allocate(double width, double height)
    {
        if (!(width >= 1) || !(height >= 1) || width >= int.MaxValue || height >= int.MaxValue) return false;
        (Width, Height) = ((int)width, (int)height);
        if ((long)Width * Height > MaxElements) return false;
        Values = new double[Width * Height];
        return true;
    }

    /// <summary>Allocates a square of side 2*radius+1 around the origin.</summary>
    private bool AllocateSquare(double radius)
    {
        if (!Allocate(Math.Floor(radius) * 2 + 1, Math.Floor(radius) * 2 + 1)) return false;
        X = Y = (Width - 1) / 2;
        return true;
    }

    /// <summary>GetOptimalKernelWidth1D/2D(): the width beyond which a Gaussian falls below one quantum step.</summary>
    public static int OptimalWidth(double radius, double sigma, bool twoDimensional)
    {
        if (double.IsNaN(radius) || double.IsNaN(sigma)) return 3;
        if (radius > Quantum.Epsilon) return 2 * (int)Math.Min(Math.Ceiling(radius), 32767) + 1;
        double g = Math.Abs(sigma);
        if (g <= Quantum.Epsilon || double.IsInfinity(g)) return 3;
        double alpha = Quantum.SafeReciprocal(2.0 * g * g);
        double sum = 1.0 + 2.0 * Math.Exp(-alpha);
        int width = 5;
        for (; width < 65535; width += 2)
        {
            double j = (width - 1) / 2, term = Math.Exp(-j * j * alpha);
            sum += 2.0 * term;
            double value = twoDimensional ? term / sum * (1.0 / sum) : term / sum;
            if (value < Quantum.Scale || value < Quantum.Epsilon) break;
        }
        return width - 2;
    }

    /// <summary>The kernel pair used by BlurImage: a horizontal Gaussian followed by its transpose.</summary>
    public static Kernel Blur(double radius, double sigma)
    {
        Kernel k = BuiltIn(KernelType.Blur, new GeometryInfo(radius, sigma, 0, 0, 0))
            ?? throw new MagickException("invalid blur kernel");
        k.Next = BuiltIn(KernelType.Blur, new GeometryInfo(radius, sigma, 90, 0, 0));
        return k;
    }

    /// <summary>AcquireKernelBuiltIn().</summary>
    public static Kernel? BuiltIn(KernelType type, in GeometryInfo a)
    {
        Kernel k = new(type);
        int variant = ToInt(a.Rho);
        switch (type)
        {
            case KernelType.Unity:
                k.Allocate(1, 1);
                k.Values[0] = a.Rho;
                k.ComputeMetadata();
                return k;
            case KernelType.Gaussian or KernelType.DoG or KernelType.LoG:
                return k.MakeGaussian(a) ? k : null;
            case KernelType.Blur:
                return k.MakeBlur(a) ? k : null;
            case KernelType.Comet:
                return k.MakeComet(a) ? k : null;
            case KernelType.Binomial:
                return k.MakeBinomial(a) ? k : null;
            case KernelType.Laplacian:
                return Array(type, variant switch
                {
                    1 => "3: 0,-1,0  -1,4,-1  0,-1,0",
                    2 => "3: -2,1,-2  1,4,1  -2,1,-2",
                    3 => "3: 1,-2,1  -2,4,-2  1,-2,1",
                    5 => "5: -4,-1,0,-1,-4  -1,2,3,2,-1  0,3,4,3,0  -1,2,3,2,-1  -4,-1,0,-1,-4",
                    7 => "7:-10,-5,-2,-1,-2,-5,-10 -5,0,3,4,3,0,-5 -2,3,6,7,6,3,-2 -1,4,7,8,7,4,-1 -2,3,6,7,6,3,-2 "
                        + "-5,0,3,4,3,0,-5 -10,-5,-2,-1,-2,-5,-10",
                    15 => "5: 0,0,-1,0,0  0,-1,-2,-1,0  -1,-2,16,-2,-1  0,-1,-2,-1,0  0,0,-1,0,0",
                    19 => "9: 0,-1,-1,-2,-2,-2,-1,-1,0  -1,-2,-4,-5,-5,-5,-4,-2,-1  -1,-4,-5,-3,-0,-3,-5,-4,-1  "
                        + "-2,-5,-3,12,24,12,-3,-5,-2  -2,-5,-0,24,40,24,-0,-5,-2  -2,-5,-3,12,24,12,-3,-5,-2  "
                        + "-1,-4,-5,-3,-0,-3,-5,-4,-1  -1,-2,-4,-5,-5,-5,-4,-2,-1  0,-1,-1,-2,-2,-2,-1,-1,0",
                    _ => "3: -1,-1,-1  -1,8,-1  -1,-1,-1",
                });
            case KernelType.Sobel: return Array(type, "3: 1,0,-1  2,0,-2  1,0,-1").Rotate(a.Rho);
            case KernelType.Roberts: return Array(type, "3: 0,0,0  1,-1,0  0,0,0").Rotate(a.Rho);
            case KernelType.Prewitt: return Array(type, "3: 1,0,-1  1,0,-1  1,0,-1").Rotate(a.Rho);
            case KernelType.Compass: return Array(type, "3: 1,1,-1  1,-2,-1  1,1,-1").Rotate(a.Rho);
            case KernelType.Kirsch: return Array(type, "3: 5,-3,-3  5,0,-3  5,-3,-3").Rotate(a.Rho);
            case KernelType.FreiChen: return MakeFreiChen(variant, a);
            case KernelType.Diamond:
                return k.MakeShape(a.Rho < 1.0 ? 1 : a.Rho, a.Sigma, static (u, v, r) => Math.Abs(u) + Math.Abs(v) <= r);
            case KernelType.Octagon:
                return k.MakeShape(a.Rho < 1.0 ? 2 : a.Rho, a.Sigma,
                    static (u, v, r) => Math.Abs(u) + Math.Abs(v) <= r + r / 2);
            case KernelType.Plus:
                return k.MakeShape(a.Rho < 1.0 ? 2 : a.Rho, a.Sigma, static (u, v, _) => u == 0 || v == 0);
            case KernelType.Cross:
                return k.MakeShape(a.Rho < 1.0 ? 2 : a.Rho, a.Sigma, static (u, v, _) => u == v || u == -v);
            case KernelType.Disk:
            {
                long limit = a.Rho < 0.4 ? 18 : ToInt(a.Rho * a.Rho);
                return k.MakeShape(a.Rho < 0.4 ? 4 : a.Rho, a.Sigma, (u, v, _) => (long)u * u + (long)v * v <= limit);
            }
            case KernelType.Square or KernelType.Rectangle:
            {
                double scale = 1.0;
                if (type == KernelType.Square)
                {
                    double side = a.Rho < 1.0 ? 3 : Math.Floor(a.Rho * 2 + 1);
                    if (!k.Allocate(side, side)) return null;
                    k.X = k.Y = (k.Width - 1) / 2;
                    scale = a.Sigma;
                }
                else
                {
                    if (a.Rho < 1.0 || a.Sigma < 1.0 || !k.Allocate(a.Rho, a.Sigma)
                        || a.Xi < 0.0 || a.Xi >= k.Width || a.Psi < 0.0 || a.Psi >= k.Height) return null;
                    (k.X, k.Y) = ((int)a.Xi, (int)a.Psi);
                }
                k.Values.AsSpan().Fill(scale);
                k.Minimum = k.Maximum = scale;
                k.PositiveRange = scale * k.Values.Length;
                return k;
            }
            case KernelType.Ring or KernelType.Peaks:
            {
                double inner = Math.Min(a.Rho, a.Sigma), outer = Math.Max(a.Rho, a.Sigma);
                long limit1 = ToInt(inner * inner), limit2 = ToInt(outer * outer);
                outer = limit2 <= 0 ? 3.0 : Math.Max(outer, 0.0);
                if (limit2 <= 0) (limit1, limit2) = (7, 11);
                double scale = type == KernelType.Peaks ? 0.0 : a.Xi;
                Kernel? r = k.MakeShape(outer, scale, (u, v, _) =>
                {
                    long d = (long)u * u + (long)v * v;
                    return limit1 < d && d <= limit2;
                });
                if (r is not null && type == KernelType.Peaks)
                {
                    r.Values[r.X + r.Y * r.Width] = 1.0;
                    r.PositiveRange = r.Maximum = 1.0;
                }
                return r;
            }
            case KernelType.Edges:
                k = ThinSE(482, 0).WithType(type);
                k.ExpandMirror();
                return k;
            case KernelType.Corners:
                k = ThinSE(87, 0).WithType(type);
                k.ExpandRotate(90.0);
                return k;
            case KernelType.Diagonals:
            {
                const string First = "3: 0,0,0  0,-,1  1,1,-", Second = "3: 0,0,1  0,-,1  0,1,-";
                if (variant is 1 or 2) return Array(type, variant == 1 ? First : Second).Rotate(a.Sigma);
                k = Array(type, First);
                k.Next = Array(type, Second);
                k.ExpandMirror();
                return k;
            }
            case KernelType.LineEnds:
                return variant is < 1 or > 4 ? Parse("LineEnds:1>;LineEnds:2>") : Array(type, variant switch
                {
                    1 => "3: 0,0,-  0,1,1  0,0,-",
                    2 => "3: 0,0,0  0,1,0  0,0,1",
                    3 => "3: 0,0,0  0,1,1  0,0,0",
                    _ => "3: 0,0,0  0,1,-  0,0,-",
                }).Rotate(a.Sigma);
            case KernelType.LineJunctions:
                return variant is < 1 or > 5 ? Parse("LineJunctions:1@;LineJunctions:2>") : Array(type, variant switch
                {
                    1 => "3: 1,-,1  -,1,-  -,1,-",
                    2 => "3: 1,-,-  -,1,-  1,-,1",
                    3 => "3: -,-,-  1,1,1  -,1,-",
                    4 => "3: 1,-,1  -,1,-  1,-,1",
                    _ => "3: -,1,-  1,1,1  -,1,-",
                }).Rotate(a.Sigma);
            case KernelType.Ridges:
                k = Array(type, variant == 2 ? "4x1:0,1,1,0" : "3x1:0,1,0");
                k.ExpandRotate(90.0);
                if (variant != 2) return k;
                foreach (string s in (ReadOnlySpan<string>)[
                    "4x3+1+1:0,1,1,- -,1,1,- -,1,1,0", "4x3+2+1:0,1,1,- -,1,1,- -,1,1,0",
                    "4x3+1+1:-,1,1,0 -,1,1,- 0,1,1,-", "4x3+2+1:-,1,1,0 -,1,1,- 0,1,1,-",
                    "3x4+1+1:0,-,- 1,1,1 1,1,1 -,-,0", "3x4+1+2:0,-,- 1,1,1 1,1,1 -,-,0",
                    "3x4+1+1:-,-,0 1,1,1 1,1,1 0,-,-", "3x4+1+2:-,-,0 1,1,1 1,1,1 0,-,-"])
                    k.Last.Next = Array(type, s);
                return k;
            case KernelType.ConvexHull:
            {
                k = Array(type, "3: 1,1,-  1,0,-  1,-,0");
                k.ExpandRotate(90.0);
                Kernel mirror = Array(type, "3: 1,1,1  1,0,-  -,-,0");
                mirror.ExpandRotate(90.0);
                k.Last.Next = mirror;
                return k;
            }
            case KernelType.Skeleton:
                k = ThinSE(variant == 3 ? 41 : 482, 0).WithType(type);
                switch (variant)
                {
                    case 2:
                        k.Next = ThinSE(87, 90).WithType(type);
                        k.ExpandRotate(90.0);
                        break;
                    case 3:
                        k.Next = ThinSE(42, 0).WithType(type);
                        k.Next.Next = ThinSE(43, 0).WithType(type);
                        k.ExpandMirror();
                        break;
                    default: k.ExpandRotate(45.0); break;
                }
                return k;
            case KernelType.ThinSE: return ThinSE(variant, a.Sigma);
            case KernelType.Chebyshev:
                return k.MakeDistance(a.Rho < 1.0 ? 1 : a.Rho, a.Sigma, static (u, v) => Math.Max(Math.Abs(u), Math.Abs(v)));
            case KernelType.Manhattan:
                return k.MakeDistance(a.Rho < 1.0 ? 1 : a.Rho, a.Sigma, static (u, v) => Math.Abs(u) + Math.Abs(v));
            case KernelType.Octagonal:
                return k.MakeDistance(a.Rho < 2.0 ? 2 : a.Rho, a.Sigma, static (u, v) =>
                    Math.Max(Math.Max(Math.Abs(u), Math.Abs(v)), Math.Floor((Math.Abs(u) + Math.Abs(v) + 1) / 1.5)));
            case KernelType.Euclidean:
                return k.MakeDistance(a.Rho < 1.0 ? 1 : a.Rho, a.Sigma,
                    static (u, v) => Math.Sqrt((double)((long)u * u + (long)v * v)));
            default: return Array(KernelType.Undefined, "1:1");
        }
    }

    private static Kernel Array(KernelType type, string text) => ParseArray(text)!.WithType(type);

    private Kernel WithType(KernelType type)
    {
        Type = type;
        return this;
    }

    /// <summary>Bloomberg's connectivity preserving thinning elements.</summary>
    private static Kernel ThinSE(int variant, double angle) => Array(KernelType.ThinSE, variant switch
    {
        41 => "3: -,-,1  0,-,1  -,-,1",
        42 => "3: -,-,1  0,-,1  -,0,-",
        43 => "3: -,0,-  0,-,1  -,-,1",
        44 => "3: -,0,-  0,-,1  -,0,-",
        45 => "3: -,0,1  0,-,1  -,0,-",
        46 => "3: -,0,-  0,-,1  -,0,1",
        47 => "3: -,1,1  0,-,1  -,0,-",
        48 => "3: -,-,1  0,-,1  0,-,1",
        49 => "3: 0,-,1  0,-,1  -,-,1",
        81 => "3: -,1,-  0,-,1  -,1,-",
        82 => "3: -,1,-  0,-,1  0,-,-",
        83 => "3: 0,-,-  0,-,1  -,1,-",
        84 => "3: 0,-,-  0,-,1  0,-,-",
        85 => "3: 0,-,1  0,-,1  0,-,-",
        86 => "3: 0,-,-  0,-,1  0,-,1",
        87 => "3: -,1,-  0,-,1  0,0,-",
        88 => "3: -,1,-  0,-,1  0,1,-",
        89 => "3: 0,1,-  0,-,1  -,1,-",
        423 => "3: -,-,1  0,-,-  -,0,-",
        823 => "3: -,1,-  -,-,1  0,-,-",
        481 => "3: -,1,1  0,-,1  0,0,-",
        _ => "3: 0,-,1  0,-,1  0,-,1",
    }).Rotate(angle);

    private Kernel? MakeShape(double radius, double scale, Func<int, int, int, bool> inside)
    {
        if (!AllocateSquare(radius)) return null;
        int i = 0;
        for (int v = -Y; v <= Y; v++)
            for (int u = -X; u <= X; u++, i++)
            {
                if (!inside(u, v, X)) { Values[i] = Nan; continue; }
                Values[i] = scale;
                PositiveRange += scale;
            }
        Minimum = Maximum = scale;
        if (Type is KernelType.Plus or KernelType.Cross) PositiveRange = scale * (Width * 2.0 - 1.0);
        return this;
    }

    private Kernel? MakeDistance(double radius, double scale, Func<int, int, double> distance)
    {
        if (!AllocateSquare(radius)) return null;
        int i = 0;
        for (int v = -Y; v <= Y; v++)
            for (int u = -X; u <= X; u++, i++) PositiveRange += Values[i] = scale * distance(u, v);
        Maximum = Values[0];
        return this;
    }

    private bool MakeGaussian(in GeometryInfo a)
    {
        double sigma = Math.Abs(a.Sigma), sigma2 = Math.Abs(a.Xi);
        double side = a.Rho >= 1.0 ? Math.Floor(a.Rho) * 2 + 1
            : OptimalWidth(a.Rho, Type != KernelType.DoG || sigma >= sigma2 ? sigma : sigma2, twoDimensional: true);
        if (!Allocate(side, side)) return false;
        X = Y = (Width - 1) / 2;
        int center = X + Y * Width;
        if (Type == KernelType.LoG)
        {
            if (sigma > Quantum.Epsilon)
            {
                double alpha = 1.0 / (2.0 * sigma * sigma), beta = 1.0 / (Math.PI * sigma * sigma * sigma * sigma);
                for (int i = 0, v = -Y; v <= Y; v++)
                    for (int u = -X; u <= X; u++, i++)
                    {
                        double r = (u * u + v * v) * alpha;
                        Values[i] = (1 - r) * Math.Exp(-r) * beta;
                    }
            }
            else Values[center] = 1.0;
        }
        else
        {
            AddGaussian(sigma, 1.0, center);
            if (Type == KernelType.DoG) AddGaussian(sigma2, -1.0, center);
        }
        ComputeMetadata();
        Scale(1.0, GeometryFlags.Minimum);
        return true;
    }

    private void AddGaussian(double sigma, double sign, int center)
    {
        if (sigma <= Quantum.Epsilon) { Values[center] += sign; return; }
        double alpha = 1.0 / (2.0 * sigma * sigma), beta = sign / (2.0 * Math.PI * sigma * sigma);
        for (int i = 0, v = -Y; v <= Y; v++)
            for (int u = -X; u <= X; u++, i++) Values[i] += Math.Exp(-(double)(u * u + v * v) * alpha) * beta;
    }

    /// <summary>Oversampling of the 1-D curves (KernelRank).</summary>
    private const int Rank = 3;

    private bool MakeBlur(in GeometryInfo a)
    {
        double sigma = Math.Abs(a.Sigma);
        if (!Allocate(a.Rho >= 1.0 ? Math.Floor(a.Rho) * 2 + 1 : OptimalWidth(a.Rho, sigma, false), 1)) return false;
        X = (Width - 1) / 2;
        if (sigma > Quantum.Epsilon)
        {
            int v = (Width * Rank - 1) / 2;
            sigma *= Rank;
            double alpha = 1.0 / (2.0 * sigma * sigma), beta = 1.0 / (Math.Sqrt(2.0 * Math.PI) * sigma);
            for (int u = -v; u <= v; u++) Values[(u + v) / Rank] += Math.Exp(-((double)u * u) * alpha) * beta;
        }
        else Values[X] = 1.0;
        ComputeMetadata();
        Scale(1.0, GeometryFlags.Minimum);
        Rotate(a.Xi);
        return true;
    }

    private bool MakeComet(in GeometryInfo a)
    {
        double sigma = Math.Abs(a.Sigma);
        if (!Allocate(a.Rho < 1.0 ? (OptimalWidth(a.Rho, sigma, false) - 1) / 2 + 1 : a.Rho, 1)) return false;
        if (sigma > Quantum.Epsilon)
        {
            sigma *= Rank;
            double alpha = 1.0 / (2.0 * sigma * sigma);
            for (int u = 0; u < Width * Rank; u++) Values[u / Rank] += Math.Exp(-((double)u * u) * alpha);
            foreach (double v in Values) PositiveRange += v;
        }
        else
        {
            Values[0] = 1.0;
            PositiveRange = 1.0;
        }
        Maximum = Values[0];
        Scale(1.0, GeometryFlags.Aspect);
        Rotate(a.Xi);
        return true;
    }

    private bool MakeBinomial(in GeometryInfo a)
    {
        double side = a.Rho < 1.0 ? 3 : Math.Floor(a.Rho) * 2 + 1;
        if (side - 1 > 20 || !Allocate(side, side)) return false;
        X = Y = (Width - 1) / 2;
        ulong order = Factorial(Width - 1);
        for (int i = 0, v = 0; v < Height; v++)
        {
            double alpha = order / (Factorial(v) * Factorial(Height - v - 1));
            for (int u = 0; u < Width; u++, i++)
                PositiveRange += Values[i] = alpha * (order / (Factorial(u) * Factorial(Width - u - 1)));
        }
        Minimum = 1.0;
        Maximum = Values[X + Y * Width];
        return true;
    }

    private static ulong Factorial(int n)
    {
        ulong f = 1;
        for (int i = 2; i <= n; i++) f *= (ulong)i;
        return f;
    }

    private static Kernel MakeFreiChen(int variant, in GeometryInfo a)
    {
        double norm = 1.0 / (2.0 * Sqrt2);
        Kernel k;
        if (variant == 10)
        {
            k = Parse("FreiChen:11;FreiChen:12;FreiChen:13;FreiChen:14;FreiChen:15;FreiChen:16;FreiChen:17;"
                + "FreiChen:18;FreiChen:19");
        }
        else
        {
            k = Array(KernelType.FreiChen, variant switch
            {
                2 => "3: 1,2,0  2,0,-2  0,-2,-1",
                12 => "3: 1,2,1  0,0,0  -1,-2,-1",
                13 => "3: 2,-1,0  -1,0,1  0,1,-2",
                14 => "3: 0,1,-2  -1,0,1  2,-1,0",
                15 => "3: 0,-1,0  1,0,1  0,-1,0",
                16 => "3: 1,0,-1  0,0,0  -1,0,1",
                17 => "3: 1,-2,1  -2,4,-2  1,-2,1",
                18 => "3: -2,1,-2  1,4,1  -2,1,-2",
                19 => "3: 1,1,1  1,1,1  1,1,1",
                _ => "3: 1,0,-1  2,0,-2  1,0,-1",
            });
            if (variant is not (>= 15 and <= 19))
            {
                // The 2's stand for sqrt(2).
                foreach (ref double v in k.Values.AsSpan()) if (Math.Abs(v) == 2.0) v = Math.Sign(v) * Sqrt2;
                k.ComputeMetadata();
            }
            switch (variant)
            {
                case 1 or 2 or (>= 11 and <= 14): k.Scale(norm, GeometryFlags.None); break;
                case 15 or 16: k.Scale(1.0 / 2.0, GeometryFlags.None); break;
                case 17 or 18: k.Scale(1.0 / 6.0, GeometryFlags.None); break;
                case 19: k.Scale(1.0 / 3.0, GeometryFlags.None); break;
            }
        }
        if (Math.Abs(a.Sigma) >= Quantum.Epsilon) k.Rotate(a.Sigma);
        else if (a.Rho is > 30.0 or < -30.0) k.Rotate(a.Rho);
        return k;
    }

    // ---------------------------------------------------------------- transformation

    /// <summary>CalcKernelMetaData(): ranges of this kernel only; also flushes tiny values to zero.</summary>
    private void ComputeMetadata()
    {
        Minimum = Maximum = NegativeRange = PositiveRange = 0.0;
        foreach (ref double v in Values.AsSpan())
        {
            if (double.IsNaN(v)) continue;
            if (Math.Abs(v) < Quantum.Epsilon) v = 0.0;
            if (v < 0) NegativeRange += v; else PositiveRange += v;
            Minimum = Math.Min(Minimum, v);
            Maximum = Math.Max(Maximum, v);
        }
    }

    /// <summary>
    /// ScaleKernelInfo(): Aspect ('!') normalises by the sum, Minimum ('^') normalises the positive and negative parts
    /// separately so the kernel sums to zero.
    /// </summary>
    public void Scale(double factor, GeometryFlags normalize)
    {
        Next?.Scale(factor, normalize);
        double positive = 1.0;
        if ((normalize & GeometryFlags.Aspect) != 0)
        {
            double sum = Math.Abs(PositiveRange + NegativeRange);
            positive = sum >= Quantum.Epsilon ? sum : PositiveRange;
        }
        double negative = positive;
        if ((normalize & GeometryFlags.Minimum) != 0)
        {
            positive = Math.Abs(PositiveRange) >= Quantum.Epsilon ? PositiveRange : 1.0;
            negative = Math.Abs(NegativeRange) >= Quantum.Epsilon ? -NegativeRange : 1.0;
        }
        if (Math.Abs(positive) < Quantum.Epsilon) positive = 1.0;
        if (Math.Abs(negative) < Quantum.Epsilon) negative = 1.0;
        positive = factor / positive;
        negative = factor / negative;
        foreach (ref double v in Values.AsSpan()) if (!double.IsNaN(v)) v *= v >= 0 ? positive : negative;
        PositiveRange *= positive;
        NegativeRange *= negative;
        Maximum *= Maximum >= 0.0 ? positive : negative;
        Minimum *= Minimum >= 0.0 ? positive : negative;
        if (factor < 0.0)
        {
            (PositiveRange, NegativeRange) = (NegativeRange, PositiveRange);
            (Maximum, Minimum) = (Minimum, Maximum);
        }
    }

    /// <summary>
    /// Forgets the sums of the values: the original fills in the kernels of some effects by hand and leaves these at 0, so
    /// that "convolve:scale" cannot normalise them.
    /// </summary>
    internal Kernel WithoutRange()
    {
        PositiveRange = NegativeRange = 0;
        return this;
    }
    /// <summary>ScaleGeometryKernelInfo(): "scale[!^][%],unity".</summary>
    public void Scale(string geometry)
    {
        GeometryFlags f = Geometry.Parse(geometry, out GeometryInfo g);
        if ((f & GeometryFlags.Percent) != 0) { g.Rho *= 0.01; g.Sigma *= 0.01; }
        if ((f & GeometryFlags.Rho) == 0) g.Rho = 1.0;
        Scale(g.Rho, f);
        if ((f & GeometryFlags.Sigma) == 0) return;
        for (Kernel? k = this; k is not null; k = k.Next)
        {
            ref double origin = ref k.Values[k.X + k.Y * k.Width];
            origin = double.IsNaN(origin) ? g.Sigma : origin + g.Sigma;
            k.ComputeMetadata();
        }
    }

    /// <summary>A copy of the list rotated by 180 degrees.</summary>
    public Kernel Reflected() => Clone().Rotate(180.0);

    /// <summary>RotateKernelInfo(): multiples of 90 degrees, or 45 for 3x3 kernels; applied to the whole list.</summary>
    public Kernel Rotate(double angle)
    {
        Next?.Rotate(angle);
        angle %= 360.0;
        if (angle < 0) angle += 360.0;
        if (!(angle is > 22.5 and <= 337.5)) return this;
        switch (Type)
        {
            case KernelType.Gaussian or KernelType.DoG or KernelType.LoG or KernelType.Disk or KernelType.Peaks
                or KernelType.Laplacian or KernelType.Chebyshev or KernelType.Manhattan or KernelType.Euclidean
                or KernelType.Square or KernelType.Diamond or KernelType.Plus or KernelType.Cross:
                return this;
            case KernelType.Blur:
                if (angle is > 135.0 and <= 225.0) return this;
                if (angle is > 225.0 and <= 315.0) angle -= 180;
                break;
        }
        Span<double> k = Values;
        if (angle % 90.0 is > 22.5 and <= 67.5 && Width == 3 && Height == 3)
        {
            (k[0], k[3], k[6], k[7], k[8], k[5], k[2], k[1]) = (k[3], k[6], k[7], k[8], k[5], k[2], k[1], k[0]);
            if (X != 1 || Y != 1)
            {
                int x = X - 1, y = Y - 1;
                if (x == y) x = 0;
                else if (x == 0) x = -y;
                else if (x == -y) y = 0;
                else if (y == 0) y = x;
                (X, Y) = (x + 1, y + 1);
            }
            angle = (angle + 315.0) % 360.0;
            Angle = (Angle + 45.0) % 360.0;
        }
        if (angle % 180.0 is > 45.0 and <= 135.0)
        {
            if (Width == 1 || Height == 1)
            {
                (Width, Height) = (Height, Width);
                (X, Y) = (Y, X);
                bool vertical = Width == 1;
                angle = (angle + (vertical ? 270.0 : 90.0)) % 360.0;
                Angle = (Angle + (vertical ? 90.0 : 270.0)) % 360.0;
            }
            else if (Width == Height)
            {
                int n = Width;
                for (int i = 0, x = n - 1; i <= x; i++, x--)
                    for (int j = 0, y = n - 1; j < y; j++, y--)
                        (k[i + j * n], k[j + x * n], k[x + y * n], k[y + i * n]) =
                            (k[j + x * n], k[x + y * n], k[y + i * n], k[i + j * n]);
                int ox = X * 2 - n + 1, oy = Y * 2 - n + 1;
                (X, Y) = ((-oy + n - 1) / 2, (ox + n - 1) / 2);
                angle = (angle + 270.0) % 360.0;
                Angle = (Angle + 90.0) % 360.0;
            }
        }
        if (angle is > 135.0 and <= 225.0)
        {
            k.Reverse();
            (X, Y) = (Width - X - 1, Height - Y - 1);
            Angle = (Angle + 180.0) % 360.0;
        }
        return this;
    }

    private void ExpandMirror()
    {
        Kernel last = this;
        foreach (double angle in (ReadOnlySpan<double>)[180.0, 90.0, 180.0])
        {
            Kernel clone = last.Clone().Rotate(angle);
            last.Last.Next = clone;
            last = clone;
        }
    }

    private void ExpandRotate(double angle)
    {
        Kernel last = this;
        // A rotation repeats after at most 8 steps; the bound only guards against an endless list.
        for (int i = 0; i < 16; i++)
        {
            Kernel clone = last.Clone().Rotate(angle);
            if (SameAs(clone)) return;
            last.Last.Next = clone;
            last = clone;
        }
    }

    private bool SameAs(Kernel o)
    {
        if (Width != o.Width || Height != o.Height || X != o.X || Y != o.Y) return false;
        for (int i = 0; i < Values.Length; i++)
            if (double.IsNaN(Values[i]) != double.IsNaN(o.Values[i]) || Math.Abs(Values[i] - o.Values[i]) >= Quantum.Epsilon)
                return false;
        return true;
    }

    public override string ToString()
        => string.Create(CultureInfo.InvariantCulture, $"{Type}@{Angle} {Width}x{Height}+{X}+{Y}");
}
