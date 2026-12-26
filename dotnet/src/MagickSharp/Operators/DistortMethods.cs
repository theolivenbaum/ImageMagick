namespace MagickSharp.Operators;

public enum DistortMethod
{
    Undefined, Affine, AffineProjection, ScaleRotateTranslate, Perspective, PerspectiveProjection, BilinearForward,
    BilinearReverse, Polynomial, Arc, Polar, DePolar, Cylinder2Plane, Plane2Cylinder, Barrel, BarrelInverse, Shepards, Resize,
    RigidAffine,
}

public enum SparseColorMethod { Undefined, Barycentric, Bilinear, Polynomial, Shepards, Inverse, Voronoi, Manhattan }

/// <summary>
/// Turns the arguments of a distortion into the coefficients of its reverse mapping: GenerateCoefficients() and the
/// polynomial basis from MagickCore/distort.c.
/// </summary>
internal static class DistortCoefficients
{
    /// <param name="values">
    /// Values per control point for sparse colours, given as x,y,value...; 0 for distortions, given as u,v,x,y.
    /// </param>
    /// <param name="method">Replaced by the simpler method that carries the mapping out.</param>
    public static double[] Create(Image image, double offsetX, double offsetY, ref DistortMethod method, double[] a, int values)
    {
        // Where a control point has its destination and its values.
        (int cx, int cy, int cv) = values == 0 ? (2, 3, 0) : (0, 1, 2);
        if (values == 0) values = 2;
        int size = values + 2, n = a.Length;
        double w = image.Width, h = image.Height;
        if (n < 4 * size && method is DistortMethod.BilinearForward or DistortMethod.BilinearReverse or DistortMethod.Perspective)
            method = DistortMethod.Affine;
        foreach (double x in a) if (!double.IsFinite(x)) throw Bad(method, "Argument is not a finite number");
        switch (method)
        {
            case DistortMethod.Affine: return Affine(method, a, values, cx, cy, cv);
            case DistortMethod.RigidAffine:
            {
                if (n % size != 0 || n < 2 * size) throw Bad(method, "require at least 2 CPs");
                LeastSquares fit = new(4, 1);
                for (int i = 0; i < n; i += 4)
                {
                    fit.Add([a[i], -a[i + 1], 1, 0], a.AsSpan(i + 2, 1));
                    fit.Add([a[i + 1], a[i], 0, 1], a.AsSpan(i + 3, 1));
                }
                double[] r = Solve(method, fit);
                if (r[0] * r[0] + r[1] * r[1] < Quantum.Epsilon) throw Bad(method, "Unsolvable Matrix");
                method = DistortMethod.Affine;
                return InvertAffine([r[0], -r[1], r[2], r[1], r[0], r[3]]);
            }
            case DistortMethod.AffineProjection:
                if (n != 6) throw Bad(method, "Needs 6 coeff values");
                if (Math.Abs(a[0] * a[3] - a[1] * a[2]) < Quantum.Epsilon) throw Bad(method, "Unsolvable Matrix");
                method = DistortMethod.Affine;
                return InvertAffine([a[0], a[2], a[4], a[1], a[3], a[5]]);
            case DistortMethod.ScaleRotateTranslate:
            {
                double[] r = ScaleRotateTranslate(method, a, w / 2.0 + offsetX, h / 2.0 + offsetY);
                method = DistortMethod.Affine;
                return r;
            }
            case DistortMethod.Perspective:
            {
                if (n % size != 0 || n < 4 * size) throw Bad(method, "require at least 4 CPs");
                LeastSquares fit = new(8, 1);
                for (int i = 0; i < n; i += 4)
                {
                    double x = a[i + cx], y = a[i + cy], u = a[i + cv], v = a[i + cv + 1];
                    fit.Add([x, y, 1, 0, 0, 0, -x * u, -y * u], [u]);
                    fit.Add([0, 0, 0, x, y, 1, -x * v, -y * v], [v]);
                }
                double[] r = Solve(method, fit);
                // The sign of the denominator on the visible side of the horizon.
                return [.. r, r[6] * a[cx] + r[7] * a[cy] + 1.0 < 0.0 ? -1.0 : 1.0];
            }
            case DistortMethod.PerspectiveProjection:
            {
                if (n != 8) throw Bad(method, "Needs 8 coefficient values");
                if (Math.Abs(a[0] * a[4] - a[3] * a[1]) < Quantum.Epsilon) throw Bad(method, "Unsolvable Matrix");
                double[] r = InvertPerspective(a);
                method = DistortMethod.Perspective;
                return [.. r, r[6] * a[2] + r[7] * a[5] + 1.0 < 0.0 ? -1.0 : 1.0];
            }
            case DistortMethod.BilinearForward or DistortMethod.BilinearReverse:
            {
                if (n % size != 0 || n < 4 * size) throw Bad(method, "require at least 4 CPs");
                if (method == DistortMethod.BilinearForward) (cx, cy, cv) = (0, 1, 2);
                LeastSquares fit = new(4, values);
                for (int i = 0; i < n; i += size)
                    fit.Add([a[i + cx], a[i + cy], a[i + cx] * a[i + cy], 1], a.AsSpan(i + cv, values));
                double[] r = Solve(method, fit);
                return method == DistortMethod.BilinearReverse ? r
                    : [.. r, r[0] * r[5] - r[1] * r[4], 2 * (r[2] * r[5] - r[1] * r[6])];
            }
            case DistortMethod.Polynomial:
            {
                if (n < 1) throw Bad(method, "Needs at least 1 argument");
                int terms = PolynomialTerms(a[0]);
                if (terms == 0) throw Bad(method, "Invalid order, should be integer 1 to 5, or 1.5");
                if (n < 1 + terms * size || (n - 1) % size != 0) throw Bad(method, $"require at least {terms} CPs");
                LeastSquares fit = new(terms, values);
                double[] t = new double[terms];
                for (int i = 1; i < n; i += size)
                {
                    for (int j = 0; j < terms; j++) t[j] = Basis(j, a[i + cx], a[i + cy]);
                    fit.Add(t, a.AsSpan(i + cv, values));
                }
                return [a[0], terms, .. Solve(method, fit)];
            }
            case DistortMethod.Arc: return Arc(method, a, w, h);
            case DistortMethod.Polar or DistortMethod.DePolar: return Polar(method, a, w, h, offsetX, offsetY);
            case DistortMethod.Cylinder2Plane or DistortMethod.Plane2Cylinder:
            {
                if (n < 1) throw Bad(method, "Needs at least 1 argument");
                if (a[0] < Quantum.Epsilon || a[0] > 160.0) throw Bad(method, "Invalid FOV Angle");
                double fov = Radians(a[0]);
                double radius = method == DistortMethod.Cylinder2Plane ? w / fov : w / (2 * Math.Tan(fov / 2));
                double x = w / 2.0 + offsetX, y = h / 2.0 + offsetY;
                return [fov, radius, x, y, x, y];
            }
            case DistortMethod.Barrel or DistortMethod.BarrelInverse: return Barrel(method, a, w, h, offsetX, offsetY);
            case DistortMethod.Shepards:
            {
                if (n % size != 0 || n < size) throw Bad(method, "requires CP's (4 numbers each)");
                double power = 1.0;
                if (image.Attributes.Artifacts.TryGetValue("shepards:power", out string? text))
                {
                    power = OptionParser.Number(text) / 2.0;
                    if (power < Quantum.Epsilon) throw new MagickException("invalid argument -define shepards:power");
                }
                return [power];
            }
            default: throw Bad(method, "Unknown Distortion Method");
        }
    }

    private static MagickException Bad(DistortMethod method, string why) => new($"invalid argument {method} : '{why}'");

    private static double[] Solve(DistortMethod method, LeastSquares fit) => fit.Solve() ?? throw Bad(method, "Unsolvable Matrix");

    internal static double Radians(double degrees) => Math.PI * degrees / 180.0;

    private static double[] Affine(DistortMethod method, double[] a, int values, int cx, int cy, int cv)
    {
        int size = values + 2, n = a.Length;
        if (n % size != 0 || n < size) throw Bad(method, "require at least 1 CPs");
        if (n == size)
        {
            // One point only translates, or gives one flat colour.
            if (cv == 0) return [1, 0, a[0] - a[2], 0, 1, a[1] - a[3]];
            double[] flat = new double[values * 3];
            for (int i = 0; i < values; i++) flat[i * 3 + 2] = a[cv + i];
            return flat;
        }
        LeastSquares fit = new(3, values);
        for (int i = 0; i < n; i += size) fit.Add([a[i + cx], a[i + cy], 1], a.AsSpan(i + cv, values));
        if (n == 2 * size)
        {
            // Two points: add a third at a right angle, which allows only scaling and rotation.
            double x = a[cx] - (a[size + cy] - a[cy]), y = a[cy] + (a[size + cx] - a[cx]);
            if (cv == 0) fit.Add([x, y, 1], [a[0] - a[5] + a[1], a[1] + a[4] - a[0]]);
            else fit.Add([x, y, 1], a.AsSpan(cv, values));
        }
        return Solve(method, fit);
    }

    private static double[] ScaleRotateTranslate(DistortMethod method, double[] a, double x, double y)
    {
        double nx = x, ny = y, sx = 1, sy = 1, angle;
        if (a.Length >= 3) (nx, ny) = (x, y) = (a[0], a[1]);
        switch (a.Length)
        {
            case 0: throw Bad(method, "Needs at least 1 argument");
            case 1: angle = a[0]; break;
            case 2: (sx, sy, angle) = (a[0], a[0], a[1]); break;
            case 3: angle = a[2]; break;
            case 4: (sx, sy, angle) = (a[2], a[2], a[3]); break;
            case 5: (sx, sy, angle) = (a[2], a[3], a[4]); break;
            case 6: (sx, sy, angle, nx, ny) = (a[2], a[2], a[3], a[4], a[5]); break;
            case 7: (sx, sy, angle, nx, ny) = (a[2], a[3], a[4], a[5], a[6]); break;
            default: throw Bad(method, "Too Many Arguments (7 or less)");
        }
        if (Math.Abs(sx) < Quantum.Epsilon || Math.Abs(sy) < Quantum.Epsilon) throw Bad(method, "Zero Scale Given");
        (double sine, double cosine) = Math.SinCos(Radians(angle));
        double[] r = [cosine / sx, sine / sx, 0, -sine / sy, cosine / sy, 0];
        r[2] = Math.FusedMultiplyAdd(-ny, r[1], Math.FusedMultiplyAdd(-nx, r[0], x));
        r[5] = Math.FusedMultiplyAdd(-ny, r[4], Math.FusedMultiplyAdd(-nx, r[3], y));
        return r;
    }

    private static double[] Arc(DistortMethod method, double[] a, double w, double h)
    {
        int n = a.Length;
        if (n >= 1 && a[0] < Quantum.Epsilon) throw Bad(method, "Arc Angle Too Small");
        if (n >= 3 && a[2] < Quantum.Epsilon) throw Bad(method, "Outer Radius Too Small");
        double[] c = new double[5];
        c[0] = -Math.PI / 2;
        c[1] = n >= 1 ? Radians(a[0]) : Math.PI / 2;
        if (n >= 2) c[0] += Radians(a[1]);
        c[0] /= 2 * Math.PI;
        c[0] -= Round(c[0]);
        c[0] *= 2 * Math.PI;
        c[3] = h > 1 ? h - 1.0 : 1.0;
        c[2] = w / c[1] + c[3] / 2.0;
        if (n >= 3)
        {
            if (n >= 4) c[3] = a[2] - a[3];
            else c[3] *= a[2] / c[2];
            c[2] = a[2];
        }
        if (n >= 4 && Math.Abs(c[3]) < Quantum.Epsilon) throw Bad(method, "Inner and Outer Radius Are Equal");
        c[4] = (w - 1.0) / 2.0;
        return c;
    }

    private static double[] Polar(DistortMethod method, double[] a, double w, double h, double offsetX, double offsetY)
    {
        int n = a.Length;
        if (n == 3 || n > 6 && method == DistortMethod.Polar || n > 8) throw Bad(method, "number of arguments");
        double[] c = new double[8];
        c[0] = n >= 1 ? a[0] : 0;
        c[1] = n >= 2 ? a[1] : 0;
        (c[2], c[3]) = n >= 4 ? (a[2], a[3]) : (w / 2.0 + offsetX, h / 2.0 + offsetY);
        c[4] = n >= 5 ? Radians(a[4]) : -Math.PI;
        c[5] = n >= 6 ? Radians(a[5]) : c[4];
        if (Math.Abs(c[4] - c[5]) < Quantum.Epsilon) c[5] += 2 * Math.PI;
        if (c[0] < Quantum.Epsilon)
        {
            double left = c[2] - offsetX, top = c[3] - offsetY;
            // Radius 0 reaches the closest edge, -1 the farthest corner.
            if (Math.Abs(c[0]) < Quantum.Epsilon)
                c[0] = Math.Min(Math.Min(Math.Abs(left), Math.Abs(top)), Math.Min(Math.Abs(left - w), Math.Abs(top - h)));
            if (Math.Abs(-1.0 - c[0]) < Quantum.Epsilon)
            {
                double right = left - w, bottom = top - h;
                c[0] = Math.Sqrt(Math.Max(left * left, right * right) + Math.Max(top * top, bottom * bottom));
            }
        }
        if (c[0] < Quantum.Epsilon || c[1] < -Quantum.Epsilon || c[0] - c[1] < Quantum.Epsilon) throw Bad(method, "Invalid Radius");
        (c[6], c[7]) = method == DistortMethod.Polar ? (w / (c[5] - c[4]), h / (c[0] - c[1])) : ((c[5] - c[4]) / w, (c[0] - c[1]) / h);
        return c;
    }

    private static double[] Barrel(DistortMethod method, double[] a, double w, double h, double offsetX, double offsetY)
    {
        int n = a.Length;
        if (n < 3 || n is 7 or 9 or > 10) throw Bad(method, "number of arguments");
        double scale = 2.0 / Math.Min(w, h);
        double[] c = new double[10];
        c[0] = a[0] * Math.Pow(scale, 3.0);
        c[1] = a[1] * (scale * scale);
        c[2] = a[2] * scale;
        c[3] = n is 3 or 5 ? 1.0 - a[0] - a[1] - a[2] : a[3];
        if (n >= 8) (c[4], c[5], c[6], c[7]) = (a[4] * Math.Pow(scale, 3.0), a[5] * scale * scale, a[6] * scale, a[7]);
        else (c[4], c[5], c[6], c[7]) = (c[0], c[1], c[2], c[3]);
        (c[8], c[9]) = n switch
        {
            5 => (a[3], a[4]),
            6 => (a[4], a[5]),
            10 => (a[8], a[9]),
            _ => (w / 2.0 + offsetX, h / 2.0 + offsetY),
        };
        return c;
    }

    /// <summary>MagickRound(): to the nearest whole number, halves up.</summary>
    internal static double Round(double x)
    {
        double floor = Math.Floor(x), ceiling = Math.Ceiling(x);
        return x - floor < ceiling - x ? floor : ceiling;
    }

    internal static double[] InvertAffine(ReadOnlySpan<double> c)
    {
        double d = Quantum.SafeReciprocal(Cross(c[0], c[4], c[1], c[3]));
        return [d * c[4], d * -c[1], d * Cross(c[1], c[5], c[2], c[4]), d * -c[3], d * c[0], d * Cross(c[2], c[3], c[0], c[5])];
    }

    internal static double[] InvertPerspective(ReadOnlySpan<double> c)
    {
        double d = Quantum.SafeReciprocal(Cross(c[0], c[4], c[3], c[1]));
        return
        [
            d * Math.FusedMultiplyAdd(-c[7], c[5], c[4]), d * Math.FusedMultiplyAdd(c[7], c[2], -c[1]), d * Cross(c[1], c[5], c[4], c[2]),
            d * Math.FusedMultiplyAdd(c[6], c[5], -c[3]), d * Math.FusedMultiplyAdd(-c[6], c[2], c[0]), d * Cross(c[3], c[2], c[0], c[5]),
            d * Cross(c[3], c[7], c[6], c[4]), d * Cross(c[6], c[1], c[0], c[7]),
        ];
    }

    /// <summary>a*b - c*d, fused.</summary>
    private static double Cross(double a, double b, double c, double d) => Math.FusedMultiplyAdd(a, b, -(c * d));

    internal static int PolynomialTerms(double order)
        => order is < 1.0 or > 5.0 || order != Math.Floor(order) && Math.Abs(order - 1.5) > Quantum.Epsilon
            ? 0 : (int)Math.Floor((order + 1.0) * (order + 2.0) / 2.0);

    internal static double Basis(int n, double x, double y) => n switch
    {
        0 => 1.0, 1 => x, 2 => y,
        3 => x * y, 4 => x * x, 5 => y * y,
        6 => x * x * x, 7 => x * x * y, 8 => x * y * y, 9 => y * y * y,
        10 => x * x * x * x, 11 => x * x * x * y, 12 => x * x * y * y, 13 => x * y * y * y, 14 => y * y * y * y,
        15 => x * x * x * x * x, 16 => x * x * x * x * y, 17 => x * x * x * y * y, 18 => x * x * y * y * y,
        19 => x * y * y * y * y, 20 => y * y * y * y * y,
        _ => 0,
    };

    internal static double BasisDx(int n, double x, double y) => n switch
    {
        1 => 1.0, 3 => y, 4 => 2.0 * x,
        6 => 3.0 * x * x, 7 => 2.0 * x * y, 8 => y * y,
        10 => 4.0 * x * x * x, 11 => 3.0 * x * x * y, 12 => 2.0 * x * y * y, 13 => y * y * y,
        15 => 5.0 * x * x * x * x, 16 => 4.0 * x * x * x * y, 17 => 3.0 * x * x * y * y, 18 => 2.0 * x * y * y * y, 19 => y * y * y * y,
        _ => 0,
    };

    internal static double BasisDy(int n, double x, double y) => n switch
    {
        2 => 1.0, 3 => x, 5 => 2.0 * y,
        7 => x * x, 8 => 2.0 * x * y, 9 => 3.0 * y * y,
        11 => x * x * x, 12 => 2.0 * x * x * y, 13 => 3.0 * x * y * y, 14 => 4.0 * y * y * y,
        16 => x * x * x * x, 17 => 2.0 * x * x * x * y, 18 => 3.0 * x * x * y * y, 19 => 4.0 * x * y * y * y, 20 => 5.0 * y * y * y * y,
        _ => 0,
    };
}
