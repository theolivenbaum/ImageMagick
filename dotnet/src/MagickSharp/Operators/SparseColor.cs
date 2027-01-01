namespace MagickSharp.Operators;

/// <summary>SparseColorImage(): fills an image with colours interpolated between a few given points.</summary>
public static class SparseColor
{
    /// <param name="points">"x,y color x,y color ..."; colours may also be one number (0..1) per channel.</param>
    public static void Apply(Image image, SparseColorMethod method, string points)
        => Apply(image, method, Parse(points, GivenChannels(image), Math.Max(image.ColorChannels, 3)));

    /// <param name="points">x, y and one value from 0 to 1 per updated channel, repeated.</param>
    public static void Apply(Image image, SparseColorMethod method, ReadOnlySpan<double> points)
    {
        int n = GivenChannels(image).Length, size = n + 2;
        int[] channels = UpdatedChannels(image);
        double[] p = points.ToArray();
        DistortMethod fit = method switch
        {
            SparseColorMethod.Barycentric => DistortMethod.Affine,
            SparseColorMethod.Bilinear => DistortMethod.BilinearReverse,
            SparseColorMethod.Polynomial => DistortMethod.Polynomial,
            _ => DistortMethod.Shepards,
        };
        if (n == 0) throw new MagickException($"invalid argument {method} : 'No color channels selected'");
        double[] c = DistortCoefficients.Create(image, 0, 0, ref fit, p, n);
        // Too few points for a bilinear fit leave an affine one.
        if (fit == DistortMethod.Affine) method = SparseColorMethod.Barycentric;
        if (method == SparseColorMethod.Inverse) c[0] = 0.5;

        if (image.IsGray) Transform.GrayToColor(image);
        image.Attributes.StorageClass = StorageClass.Direct;
        image.Attributes.Colormap = null;
        int stride = image.Channels, width = image.Width;
        _ = image.MutablePixels; // unshare before the rows are written in parallel
        RowParallel.ForRange(image.Height, (long)width * n * (fit == DistortMethod.Shepards ? p.Length : 4), (first, last) =>
        {
            Span<double> value = stackalloc double[5];
            value = value[..n];
            for (int y = first; y < last; y++)
            {
                Span<float> q = image.MutableRow(y);
                for (int x = 0; x < width; x++, q = q[stride..])
                {
                    switch (method)
                    {
                        case SparseColorMethod.Barycentric:
                            for (int k = 0; k < value.Length; k++) value[k] = c[3 * k] * x + c[3 * k + 1] * y + c[3 * k + 2];
                            break;
                        case SparseColorMethod.Bilinear:
                            for (int k = 0; k < value.Length; k++)
                                value[k] = c[4 * k] * x + c[4 * k + 1] * y + c[4 * k + 2] * x * y + c[4 * k + 3];
                            break;
                        case SparseColorMethod.Polynomial:
                        {
                            int terms = (int)c[1];
                            value.Clear();
                            for (int t = 0; t < terms; t++)
                            {
                                double term = DistortCoefficients.Basis(t, x, y);
                                for (int k = 0; k < value.Length; k++) value[k] += term * c[2 + t + k * terms];
                            }
                            break;
                        }
                        case SparseColorMethod.Shepards or SparseColorMethod.Inverse: Blend(p, size, x, y, c[0], value); break;
                        default:
                        {
                            int nearest = Nearest(p, size, x, y, method == SparseColorMethod.Manhattan);
                            p.AsSpan(nearest + 2, n).CopyTo(value);
                            break;
                        }
                    }
                    for (int k = 0; k < channels.Length; k++) q[channels[k]] = Quantum.ClampPixel(Quantum.Range * value[k]);
                }
            }
        });
    }

    /// <summary>Average of all points weighted by a power of the inverse distance.</summary>
    private static void Blend(ReadOnlySpan<double> p, int size, double x, double y, double power, Span<double> value)
    {
        double nearest = double.MaxValue, sum = 0;
        for (int i = 0; i + size <= p.Length; i += size) nearest = Math.Min(nearest, (x - p[i]) * (x - p[i]) + (y - p[i + 1]) * (y - p[i + 1]));
        nearest = Math.Max(nearest, 1.0);
        value.Clear();
        for (int i = 0; i + size <= p.Length; i += size)
        {
            double w = nearest / Math.Max((x - p[i]) * (x - p[i]) + (y - p[i + 1]) * (y - p[i + 1]), 1.0);
            if (power == 0.5) w = Math.Sqrt(w);
            else if (power != 1.0) w = Math.Pow(w, power);
            ReadOnlySpan<double> color = p.Slice(i + 2, value.Length);
            for (int k = 0; k < value.Length; k++) value[k] += color[k] * w;
            sum += w;
        }
        if (sum > Quantum.Epsilon) for (int k = 0; k < value.Length; k++) value[k] /= sum;
    }

    private static int Nearest(ReadOnlySpan<double> p, int size, double x, double y, bool manhattan)
    {
        double minimum = double.MaxValue;
        int best = 0;
        for (int i = 0; i + size <= p.Length; i += size)
        {
            double dx = x - p[i], dy = y - p[i + 1], distance = manhattan ? Math.Abs(dx) + Math.Abs(dy) : dx * dx + dy * dy;
            if (distance < minimum) (minimum, best) = (distance, i);
        }
        return best;
    }

    /// <summary>
    /// The channels that there are values for. -channel does not rule the green and blue of a gray image. As the result is not
    /// gray, its channels then take the first of the values, which are those of others.
    /// </summary>
    private static int[] GivenChannels(Image image)
    {
        int[] channels = UpdatedChannels(image);
        return image.IsGray ? [.. channels.Where(static c => c == 0), 1, 2, .. channels.Where(static c => c > 2)] : channels;
    }

    /// <summary>The samples to set, as offsets into a pixel of the result, which is never gray.</summary>
    private static int[] UpdatedChannels(Image image)
    {
        ChannelMask mask = image.Attributes.ChannelMask;
        int colors = Math.Max(image.ColorChannels, 3);
        List<int> list = [];
        for (int c = 0; c < colors; c++) if (((int)mask & (1 << c)) != 0) list.Add(c);
        if (image.HasAlpha && (mask & ChannelMask.Alpha) != 0) list.Add(colors);
        return [.. list];
    }

    private static double[] Parse(string text, int[] channels, int alpha)
    {
        List<string> tokens = [];
        int p = 0, count = 0, size = channels.Length + 2;
        while (Token() is { } token)
        {
            tokens.Add(token);
            count += IsColor(token) ? channels.Length : 1;
        }
        if (count == 0 || count % size != 0) throw new MagickException("invalid argument 'sparse-color': Invalid number of Arguments");
        List<double> values = new(count);
        foreach (string token in tokens)
        {
            if (!IsColor(token))
            {
                values.Add(OptionParser.Number(token));
                continue;
            }
            int place = values.Count % size;
            if (place != 2) throw new MagickException($"invalid argument 'sparse-color': Color found, instead of {(place == 1 ? 'Y' : 'X')}-coord");
            PixelColor color = ColorParser.Parse(token);
            foreach (int c in channels)
                values.Add(Quantum.Scale * (c == 0 ? color.Red : c == 1 ? color.Green : c == 2 ? color.Blue
                    : c == alpha ? color.Alpha : color.Black));
        }
        return [.. values];

        static bool IsColor(string token) => char.IsAsciiLetter(token[0]) || token[0] == '#';

        string? Token()
        {
            while (p < text.Length && (char.IsWhiteSpace(text[p]) || text[p] == ',')) p++;
            if (p == text.Length) return null;
            int start = p, depth = 0;
            for (; p < text.Length && (depth > 0 || !char.IsWhiteSpace(text[p]) && text[p] != ','); p++)
                depth += text[p] == '(' ? 1 : text[p] == ')' ? -1 : 0;
            return text[start..p];
        }
    }
}
