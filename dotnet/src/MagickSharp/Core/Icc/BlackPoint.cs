namespace MagickSharp.Icc;

/// <summary>Finds the darkest colour of a profile, for black point compensation (cmssamp.c).</summary>
internal static class BlackPoint
{
    private const int Steps = 256;

    /// <summary>cmsDetectBlackPoint()</summary>
    public static Xyz OfSource(IccProfile p, IccIntent intent)
    {
        if (p.IsLink || intent == IccIntent.Absolute) return default;
        if (OfVersion4(p, intent) is { } known) return known;
        if (intent == IccIntent.Relative && p is { Class: IccClass.Output, Space: IccSpace.Cmyk })
        {
            // What becomes of Lab black on the way to the device and back.
            if (!Supports(p, IccIntent.Perceptual)) return default;
            return FromLightness(RoundTrip(p, IccIntent.Perceptual).Lightness(0, 0, 0));
        }
        return OfDarkestColorant(p, intent);
    }

    /// <summary>cmsDetectDestinationBlackPoint()</summary>
    public static Xyz OfDestination(IccProfile p, IccIntent intent)
    {
        if (p.IsLink || intent == IccIntent.Absolute) return default;
        if (OfVersion4(p, intent) is { } known) return known;
        if (!p.Has("B2A" + (int)intent) || p.Space is not (IccSpace.Gray or IccSpace.Rgb or IccSpace.Cmyk)) return OfSource(p, intent);
        (double L, double A, double B) start = default;
        if (intent == IccIntent.Relative) start = OfSource(p, intent).ToLab();
        IccPipeline roundTrip = RoundTrip(p, intent);
        double[] input = new double[Steps], output = new double[Steps];
        double a = Math.Clamp(start.A, -50, 50), b = Math.Clamp(start.B, -50, 50);
        for (int i = 0; i < Steps; i++)
        {
            input[i] = i * 100.0 / 255.0;
            output[i] = roundTrip.Lightness(input[i], a, b);
        }
        for (int i = Steps - 2; i > 0; i--) output[i] = Math.Min(output[i], output[i + 1]);
        double low = output[0], high = output[^1];
        if (!(low < high)) return default;
        if (intent == IccIntent.Relative)
        {
            bool straight = true;
            for (int i = 0; i < Steps; i++) if (!(input[i] <= low + 0.2 * (high - low) || Math.Abs(input[i] - output[i]) < 4.0)) straight = false;
            if (straight) return Xyz.FromLab(start.L, start.A, start.B);
        }
        // A parabola through the dark part of the curve; its foot is the black point.
        (double from, double to) = intent == IccIntent.Relative ? (0.1, 0.5) : (0.03, 0.25);
        List<(double X, double Y)> points = [];
        for (int i = 0; i < Steps; i++)
        {
            double y = (output[i] - low) / (high - low);
            if (y >= from && y < to) points.Add((input[i], y));
        }
        return points.Count < 3 ? default : Xyz.FromLab(Math.Max(RootOfParabola(points), 0), start.A, start.B);
    }

    private static Xyz? OfVersion4(IccProfile p, IccIntent intent)
    {
        if (!p.IsVersion4 || intent is not (IccIntent.Perceptual or IccIntent.Saturation)) return null;
        return p.IsMatrixShaper ? OfDarkestColorant(p, IccIntent.Relative) : Xyz.PerceptualBlack;
    }

    /// <summary>cmsIsIntentSupported() for use as a source.</summary>
    private static bool Supports(IccProfile p, IccIntent intent) => p.Has("A2B" + (int)intent) || p.IsMatrixShaper;

    /// <summary>BlackPointAsDarkerColorant()</summary>
    private static Xyz OfDarkestColorant(IccProfile p, IccIntent intent)
    {
        if (!Supports(p, intent)) return default;
        ReadOnlySpan<float> black = p.Space switch
        {
            IccSpace.Gray => [0f],
            IccSpace.Rgb => [0f, 0f, 0f],
            IccSpace.Cmyk => [1f, 1f, 1f, 1f],
            IccSpace.Lab => [0f, 0x8080 / 65535f, 0x8080 / 65535f],
            _ => [],
        };
        if (black.IsEmpty) return default;
        return FromLightness(IccPipeline.Link([(p, intent), (null, intent)], false).Run(black).Item1 * 100.0);
    }

    private static Xyz FromLightness(double l) => Xyz.FromLab(Math.Clamp(l, 0, 50), 0, 0);

    /// <summary>CreateRoundtripXForm(): Lab to the device and back.</summary>
    private static IccPipeline RoundTrip(IccProfile p, IccIntent intent)
        => IccPipeline.Link([(null, IccIntent.Relative), (p, intent), (p, IccIntent.Relative), (null, IccIntent.Relative)], false);

    private static double Lightness(this IccPipeline p, double l, double a, double b)
        => p.Run([(float)(l / 100.0), (float)((a + 128) / 255.0), (float)((b + 128) / 255.0)]).Item1 * 100.0;

    /// <summary>RootOfLeastSquaresFitQuadraticCurve(), including its odd treatment of straight lines.</summary>
    private static double RootOfParabola(List<(double X, double Y)> points)
    {
        if (points.Count < 4) return 0;
        double x1 = 0, x2 = 0, x3 = 0, x4 = 0, y0 = 0, y1 = 0, y2 = 0;
        foreach ((double x, double y) in points)
        {
            x1 += x;
            x2 += x * x;
            x3 += x * x * x;
            x4 += x * x * x * x;
            y0 += y;
            y1 += y * x;
            y2 += y * x * x;
        }
        if (new Matrix3(points.Count, x1, x2, x1, x2, x3, x2, x3, x4).Invert() is not { } inverse) return 0;
        Xyz r = inverse * new Xyz(y0, y1, y2);
        (double a, double b, double c) = (r.Z, r.Y, r.X);
        if (Math.Abs(a) < 1.0E-10) return 0;
        double d = b * b - 4.0 * a * c;
        return d <= 0 ? 0 : Math.Clamp((-b + Math.Sqrt(d)) / (2.0 * a), 0, 50);
    }
}
