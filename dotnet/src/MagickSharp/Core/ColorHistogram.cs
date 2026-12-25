using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Text;

namespace MagickSharp;

/// <summary>GetNumberColors() with a file: how often every colour occurs.</summary>
internal static class ColorHistogram
{
    /// <summary>IsHistogramImage(): few enough colours for a listing.</summary>
    public static bool IsSmall(Image image)
    {
        const int limit = 1024;
        if (image.Attributes is { StorageClass: StorageClass.Pseudo, Colormap: { } map }) return map.Length <= limit;
        using ColorSet colors = new(image, limit);
        return colors.Count <= limit;
    }

    /// <summary>GetNumberColors()</summary>
    public static int Count(Image image)
    {
        using ColorSet colors = new(image, int.MaxValue);
        return colors.Count;
    }

    /// <summary>One line per colour, by red, green and blue.</summary>
    public static void Append(StringBuilder text, Image image, int precision)
    {
        Dictionary<Vector256<float>, int> counts = [];
        ReadOnlySpan<float> pixels = image.Pixels;
        int n = image.Channels, depth = image.Attributes.Depth;
        Span<float> key = stackalloc float[Vector256<float>.Count];
        for (int i = 0; i < pixels.Length;)
        {
            ReadOnlySpan<float> pixel = pixels.Slice(i, n);
            int run = 1;
            for (i += n; i < pixels.Length && pixels.Slice(i, n).SequenceEqual(pixel); i += n) run++;
            pixel.CopyTo(key);
            // + 0 turns -0 into 0
            CollectionsMarshal.GetValueRefOrAddDefault(counts, Vector256.Create<float>(key) + Vector256<float>.Zero, out _) += run;
        }
        (PixelColor Color, int Count)[] all = new (PixelColor, int)[counts.Count];
        int k = 0;
        foreach ((Vector256<float> v, int count) in counts)
        {
            v.CopyTo(key);
            all[k++] = (ColorText.Pixel(image, key[..n]), count);
        }
        Array.Sort(all, static (a, b) =>
        {
            int c = a.Color.Red.CompareTo(b.Color.Red);
            if (c == 0) c = a.Color.Green.CompareTo(b.Color.Green);
            if (c == 0) c = a.Color.Blue.CompareTo(b.Color.Blue);
            if (c == 0) c = b.Count.CompareTo(a.Count);
            if (c == 0) c = a.Color.Black.CompareTo(b.Color.Black);
            return c != 0 ? c : a.Color.Alpha.CompareTo(b.Color.Alpha);
        });
        foreach ((PixelColor color, int count) in all)
            text.Append(CultureInfo.InvariantCulture, $"    {count,10}: {ColorText.Components(color, depth, standard: false, precision)} {ColorText.Hex(color, depth)} {ColorText.Name(color, depth, precision)}\n");
    }
}
