using System.Buffers;
using System.Globalization;
using System.Runtime.Intrinsics;
using System.Text;
using MagickSharp.Operators.Drawing;
using V = System.Runtime.Intrinsics.Vector512<double>;

namespace MagickSharp.Operators;

/// <summary>HoughLineImage() of MagickCore/feature.c: finds lines through bright pixels and draws them on an empty canvas.</summary>
internal static class HoughLines
{
    private const int Angles = 180;

    /// <summary>
    /// A line is a local maximum among <paramref name="width"/> degrees by <paramref name="height"/> pixels of distance that
    /// at least <paramref name="threshold"/> pixels vote for.
    /// </summary>
    /// <returns>The drawing and, with "hough-lines:accumulator", the votes as an image.</returns>
    public static List<Image> Apply(Image image, int width, int height, int threshold, MagickSettings settings)
    {
        double reach = Math.Sqrt(2.0) * Math.Max(image.Width, image.Height) / 2.0;
        int bins = (int)(2.0 * reach);
        if (bins == 0) throw new MagickException("-hough-lines: image too small");
        int[] votes = Vote(image, reach, bins);
        string lines = Lines(image, votes, reach, bins, width, height, threshold);
        PixelColor background = image.Attributes.Background;
        Image canvas = new(image.Width, image.Height, Colorspace.sRGB, background.HasAlpha, clear: false);
        canvas.Attributes.Background = background;
        Canvas.Fill(canvas, background);
        DrawInfo info = new() { Primitive = lines };
        info.Fill = settings.Fill ?? info.Fill;
        info.Stroke = settings.Stroke ?? info.Stroke;
        if (settings.Option("strokewidth") is { } stroke) info.StrokeWidth = OptionParser.Number(stroke);
        MvgInterpreter.Draw(canvas, info);
        List<Image> result = [canvas];
        if (image.Attributes.Artifacts.GetValueOrDefault("hough-lines:accumulator")?.ToLowerInvariant() is "true" or "on" or "yes" or "1")
            result.Add(ToImage(votes, bins));
        return result;
    }

    private static double Radians(int degrees) => Math.PI * degrees / 180.0;

    /// <summary>Votes by distance, then angle.</summary>
    private static int[] Vote(Image image, double reach, int bins)
    {
        double[] cos = new double[Angles + V.Count], sin = new double[Angles + V.Count];
        for (int i = 0; i < Angles; i++) (sin[i], cos[i]) = (Math.Sin(Radians(i)), Math.Cos(Radians(i)));
        int[] votes = new int[bins * Angles];
        Lock gate = new();
        double centerX = image.Width / 2.0, centerY = image.Height / 2.0;
        RowParallel.ForRange(image.Height, image.Width * 40L, (from, to) =>
        {
            int[] own = ArrayPool<int>.Shared.Rent(votes.Length);
            double[] intensity = ArrayPool<double>.Shared.Rent(image.Width);
            Span<int> counts = own.AsSpan(0, votes.Length);
            counts.Clear();
            Span<double> rowPart = stackalloc double[Angles + V.Count];
            Span<int> bin = stackalloc int[V.Count * 2];
            for (int y = from; y < to; y++)
            {
                FilterIntensity.Row(image, y, intensity);
                double dy = y - centerY;
                for (int i = 0; i < rowPart.Length; i++) rowPart[i] = dy * sin[i];
                for (int x = 0; x < image.Width; x++)
                {
                    if (!(intensity[x] > Quantum.Range / 2.0)) continue;
                    V dx = Vector512.Create(x - centerX), offset = Vector512.Create(reach);
                    for (int i = 0; i < Angles; i += V.Count)
                    {
                        V r = Vector512.FusedMultiplyAdd(dx, Vector512.Create(cos.AsSpan(i)), Vector512.Create(rowPart[i..])) + offset;
                        // MagickRound(): halves go up.
                        V low = Vector512.Floor(r), high = Vector512.Ceiling(r);
                        V rounded = Vector512.ConditionalSelect(Vector512.LessThan(r - low, high - r), low, high);
                        Vector512.ConvertToInt64(rounded).AsInt32().CopyTo(bin);
                        int last = Math.Min(V.Count, Angles - i);
                        for (int k = 0; k < last; k++)
                        {
                            int b = bin[2 * k];
                            if ((uint)b < (uint)bins) counts[b * Angles + i + k]++;
                        }
                    }
                }
            }
            lock (gate) System.Numerics.Tensors.TensorPrimitives.Add(votes, counts, votes);
            ArrayPool<int>.Shared.Return(own);
            ArrayPool<double>.Shared.Return(intensity);
        });
        return votes;
    }

    /// <summary>The lines in the vector language of the draw operator.</summary>
    private static string Lines(Image image, int[] votes, double reach, int bins, int width, int height, int threshold)
    {
        StringBuilder s = new();
        s.Append(CultureInfo.InvariantCulture, $"# Hough line transform: {width}x{height}+{threshold}\n");
        s.Append(CultureInfo.InvariantCulture, $"viewbox 0 0 {image.Width} {image.Height}\n# x1,y1 x2,y2 # count angle distance\n");
        int least = threshold != 0 ? threshold : Math.Max(image.Width, image.Height) / 4;
        double centerX = image.Width / 2.0, centerY = image.Height / 2.0;
        for (int y = 0; y < bins; y++)
            for (int x = 0; x < Angles; x++)
            {
                int count = votes[y * Angles + x];
                if (count < least || HasGreater(votes, bins, x, y, width / 2, height / 2, count)) continue;
                double distance = y - reach, sin = Math.Sin(Radians(x)), cos = Math.Cos(Radians(x)), x1, y1, x2, y2;
                if (x is >= 45 and <= 135)
                {
                    (x1, x2) = (0.0, image.Width);
                    y1 = (distance - (x1 - centerX) * cos) / sin + centerY;
                    y2 = (distance - (x2 - centerX) * cos) / sin + centerY;
                }
                else
                {
                    (y1, y2) = (0.0, image.Height);
                    x1 = (distance - (y1 - centerY) * sin) / cos + centerX;
                    x2 = (distance - (y2 - centerY) * sin) / cos + centerX;
                }
                s.Append(CultureInfo.InvariantCulture,
                    $"line {CFormat.G(x1)},{CFormat.G(y1)} {CFormat.G(x2)},{CFormat.G(y2)}  # {count} {x} {y}\n");
            }
        return s.ToString();
    }

    private static bool HasGreater(int[] votes, int bins, int x, int y, int radiusX, int radiusY, int count)
    {
        // Beyond the edges the nearest votes repeat, so clipping the window is the same.
        int left = Math.Max(x - radiusX, 0), right = Math.Min(x + radiusX, Angles - 1);
        for (int v = Math.Max(y - radiusY, 0); v <= Math.Min(y + radiusY, bins - 1); v++)
            if (votes.AsSpan(v * Angles + left, right - left + 1).ContainsAnyExceptInRange(int.MinValue, count)) return true;
        return false;
    }

    /// <summary>MatrixToImage(): stretched to the full range.</summary>
    private static Image ToImage(int[] votes, int bins)
    {
        int min = votes.Min(), max = votes.Max();
        double scale = max == 0 ? 0.0 : Quantum.Range / (min == max ? min : max - min);
        if (min == max) min = 0;
        Image result = new(Angles, bins, Colorspace.Gray, clear: false);
        Span<float> d = result.MutablePixels;
        for (int i = 0; i < d.Length; i++) d[i] = Quantum.FromDouble(scale * (votes[i] - min));
        return result;
    }
}
