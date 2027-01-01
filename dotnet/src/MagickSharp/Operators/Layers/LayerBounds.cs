namespace MagickSharp.Operators;

/// <summary>What counts as a difference between two frames.</summary>
internal enum LayerDifference
{
    /// <summary>Any visible change.</summary>
    Any,
    /// <summary>Pixels that went from opaque to transparent.</summary>
    Clear,
    /// <summary>Changes that drawing the second frame over the first can produce.</summary>
    Overlay,
}

/// <summary>Finds and erases the areas in which animation frames differ (first part of MagickCore/layer.c).</summary>
internal static class LayerBounds
{
    private const float Half = Quantum.Range / 2f;

    /// <summary>The result for frames without a difference, as in CompareImagesBounds().</summary>
    public static readonly Rect None = new(-1, -1, 1, 1);

    /// <summary>Smallest rectangle holding every difference between two frames of the same size.</summary>
    public static Rect Compare(Image a, Image b, LayerDifference kind)
    {
        double fuzz = FuzzyColor.Distance(a, b);
        bool sameLayout = a.Channels == b.Channels && a.HasAlpha == b.HasAlpha;
        int height = Math.Min(a.Height, b.Height), width = Math.Min(a.Width, b.Width);
        int top = 0, bottom = height - 1, left = width, right = -1;
        while (top < height && Scan(top, 0, width, 1) < 0) top++;
        if (top == height) return None;
        while (Scan(bottom, 0, width, 1) < 0) bottom--;
        for (int y = top; y <= bottom; y++)
        {
            int x = Scan(y, 0, left, 1);
            if (x >= 0) left = x;
            x = Scan(y, width - 1, right, -1);
            if (x >= 0) right = x;
        }
        return new(left, top, right - left + 1, bottom - top + 1);

        // First differing column going from 'from' towards 'to' (exclusive), or -1.
        int Scan(int y, int from, int to, int step)
        {
            ReadOnlySpan<float> p = a.Row(y), q = b.Row(y);
            int low = Math.Min(from, to + 1), high = Math.Max(from + 1, to), ch = a.Channels;
            if (low >= high) return -1;
            if (sameLayout)
            {
                // Identical samples are never a difference: jump to the first one that is not.
                ReadOnlySpan<float> s = p[(low * ch)..(high * ch)], t = q[(low * ch)..(high * ch)];
                int same = s.CommonPrefixLength(t);
                if (same == s.Length) return -1;
                if (step > 0) from = low + same / ch;
                else to = low + same / ch - 1;
            }
            for (int x = from; x != to; x += step) if (Differs(x, y)) return x;
            return -1;
        }

        bool Differs(int x, int y)
        {
            PixelColor p = a.GetPixel(x, y), q = b.GetPixel(x, y);
            return kind switch
            {
                LayerDifference.Clear => p.Alpha >= Quantum.Range / 2.0 && q.Alpha < Quantum.Range / 2.0,
                LayerDifference.Overlay when q.Alpha < Quantum.Range / 2.0 => false,
                _ => !FuzzyColor.Matches(p, q, fuzz),
            };
        }
    }

    /// <summary>IsBoundsCleared(): whether some pixel in the area turns from opaque to transparent.</summary>
    public static bool IsCleared(Image a, Image b, Rect bounds)
    {
        if (bounds.X < 0 || bounds.Y < 0 || !b.HasAlpha) return false;
        int right = Math.Min(bounds.X + bounds.Width, Math.Min(a.Width, b.Width));
        int bottom = Math.Min(bounds.Y + bounds.Height, Math.Min(a.Height, b.Height));
        for (int y = bounds.Y; y < bottom; y++)
        {
            ReadOnlySpan<float> p = a.Row(y), q = b.Row(y);
            for (int x = bounds.X; x < right; x++)
                if (q[x * b.Channels + b.AlphaIndex] < Half && (!a.HasAlpha || p[x * a.Channels + a.AlphaIndex] >= Half)) return true;
        }
        return false;
    }

    /// <summary>ClearBounds(): makes the area transparent, keeping its colours.</summary>
    public static void Clear(Image image, Rect bounds)
    {
        if (bounds.X < 0 || bounds.Y < 0 || bounds.X >= image.Width || bounds.Y >= image.Height) return;
        int right = Math.Min(bounds.X + bounds.Width, image.Width), bottom = Math.Min(bounds.Y + bounds.Height, image.Height);
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        AlphaChannel.Require(image);
        for (int y = bounds.Y; y < bottom; y++)
        {
            Span<float> row = image.MutableRow(y);
            for (int i = bounds.X * image.Channels + image.AlphaIndex; i < right * image.Channels; i += image.Channels) row[i] = 0f;
        }
    }
}
