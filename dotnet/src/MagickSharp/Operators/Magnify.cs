using System.Buffers;
using System.Runtime.CompilerServices;

namespace MagickSharp.Operators;

/// <summary>MagnifyImage(): pixel-art scalers that enlarge without inventing intermediate colours along edges.</summary>
public static class Magnify
{
    private delegate void Scaler(in Neighborhood n);

    /// <summary>The square of pixels around the current one, numbered row by row, and the enlarged pixel to write.</summary>
    private readonly ref struct Neighborhood(Image image, int channels, ReadOnlySpan<float> pixels, Span<float> result)
    {
        private readonly ReadOnlySpan<float> _pixels = pixels;
        private readonly Span<float> _result = result;
        private readonly int _channels = channels;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ReadOnlySpan<float> Pixel(int i) => _pixels.Slice(i * _channels, _channels);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Same(int a, int b)
        {
            ReadOnlySpan<float> p = Pixel(a), q = Pixel(b);
            for (int c = 0; c < p.Length && c < q.Length; c++) if (p[c] != q[c]) return false;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Copy(int from, int to)
        {
            ReadOnlySpan<float> p = Pixel(from);
            Span<float> q = _result.Slice(to * _channels, _channels);
            for (int c = 0; c < p.Length && c < q.Length; c++) q[c] = p[c];
        }

        public void Fill(int count, int from)
        {
            for (int i = 0; i < count; i++) Copy(from, i);
        }

        /// <summary>Writes the mean of some pixels, repeats counting as weight.</summary>
        public void Mix(int to, params ReadOnlySpan<int> from)
        {
            for (int c = 0; c < _channels; c++)
            {
                double sum = 0;
                foreach (int i in from) sum += _pixels[i * _channels + c];
                _result[to * _channels + c] = (float)(sum / from.Length);
            }
        }

        /// <summary>A weighted mean of the centre and two neighbours; weights are fractions of 16, so sums stay exact.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Weigh(int to, double centre, int a, double wa, int b, double wb)
        {
            ReadOnlySpan<float> e = Pixel(4), p = Pixel(a), q = Pixel(b);
            Span<float> d = _result.Slice(to * _channels, _channels);
            for (int c = 0; c < d.Length && c < e.Length && c < p.Length && c < q.Length; c++)
                d[c] = (float)(e[c] * centre + p[c] * wa + q[c] * wb);
        }

        public float Intensity(int i)
        {
            ReadOnlySpan<float> p = Pixel(i);
            if (_channels == 1) return p[0];
            double r = p[0], g = image.IsGray ? r : p[1], b = image.IsGray ? r : p[2];
            if (image.Colorspace is Colorspace.RGB or Colorspace.LinearGray)
                (r, g, b) = (PixelGamma.Encode(r), PixelGamma.Encode(g), PixelGamma.Encode(b));
            return (float)(0.212656 * r + 0.715158 * g + 0.072186 * b);
        }
    }

    /// <param name="method">eagle2x, eagle3x, eagle3xb, epbx2x, fish2x, hq2x, scale2x, scale3x or xbr2x.</param>
    public static void Apply(Image image, string method = "scale2x")
    {
        (Scaler scaler, int factor, int size) = method.ToLowerInvariant() switch
        {
            "eagle2x" => ((Scaler)Eagle2X, 2, 3),
            "eagle3x" => (Eagle3X, 3, 3),
            "eagle3xb" => (Eagle3XB, 3, 3),
            "epbx2x" => (Epbx2X, 2, 3),
            "fish2x" => (Fish2X, 2, 3),
            "hq2x" => (Hq2X, 2, 3),
            "scale3x" => (Scale3X, 3, 3),
            "xbr2x" => (Xbr2X, 2, 5),
            _ => (Scale2X, 2, 3),
        };
        // The original works on a copy that has no masks.
        image.Synchronize();
        image.DropMasks();
        if (image.Colorspace is not (Colorspace.sRGB or Colorspace.RGB or Colorspace.scRGB or Colorspace.Adobe98
            or Colorspace.ProPhoto or Colorspace.DisplayP3 or Colorspace.Transparent or Colorspace.Gray or Colorspace.LinearGray))
            ColorspaceTransform.Convert(image, Colorspace.sRGB);
        Image result = Transform.NewCanvas(image, image.Width * factor, image.Height * factor);
        // Meta channels take part in comparing and in mixing: they join the pixels here.
        int own = image.Channels, meta = image.MetaChannels, ch = own + meta;
        int border = size / 2, columns = image.Width + 2 * border, padded = columns * ch;
        result.SetMetaChannels(meta);
        Image[] planes = new Image[meta];
        for (int m = 0; m < meta; m++) planes[m] = MetaPlanes.Plane(image, m, withAlpha: false);
        // Fetched anew for each pixel, random ones differ.
        bool random = image.Attributes.VirtualPixel == VirtualPixelMethod.Random && meta == 0;
        // Slices by result row: each image row owns `factor` of them.
        RowParallel.ForRange(image.Height, (long)result.Stride * factor * 4, (from, to) =>
        {
            float[] rows = ArrayPool<float>.Shared.Rent(padded * size + columns * own);
            try
            {
                Span<float> block = stackalloc float[25 * ch], enlarged = stackalloc float[9 * ch];
                for (int y = from; y < to; y++)
                {
                    for (int j = 0; j < size && !random; j++)
                    {
                        Span<float> line = rows.AsSpan(j * padded, padded);
                        if (meta == 0) VirtualPixels.CopyRow(image, -border, y - border + j, columns, line);
                        else Join(image, planes, -border, y - border + j, rows.AsSpan(padded * size, columns * own), line);
                    }
                    for (int x = 0; x < image.Width; x++)
                    {
                        for (int j = 0; j < size; j++)
                        {
                            Span<float> line = block.Slice(j * size * ch, size * ch);
                            if (random) VirtualPixels.CopyRow(image, x - border, y - border + j, size, line);
                            else rows.AsSpan(j * padded + x * ch, size * ch).CopyTo(line);
                        }
                        scaler(new Neighborhood(image, ch, block, enlarged));
                        if (meta == 0)
                        {
                            for (int j = 0; j < factor; j++)
                                enlarged.Slice(j * factor * ch, factor * ch).CopyTo(result.MutableRow(y * factor + j)[(x * factor * ch)..]);
                            continue;
                        }
                        for (int j = 0; j < factor * factor; j++)
                        {
                            int row = y * factor + j / factor, column = x * factor + j % factor;
                            enlarged.Slice(j * ch, own).CopyTo(result.MutableRow(row)[(column * own)..]);
                            for (int m = 0; m < meta; m++) result.MutableMetaRow(m, row)[column] = enlarged[j * ch + own + m];
                        }
                    }
                }
            }
            finally { ArrayPool<float>.Shared.Return(rows); }
        });
        foreach (Image plane in planes) plane.Dispose();
        Transform.Adopt(image, result);
        image.Attributes.StorageClass = StorageClass.Direct;
        image.Attributes.Colormap = null;
    }

    /// <summary>A row of pixels with their meta channels. <paramref name="row"/> is scratch for the pixels without.</summary>
    private static void Join(Image image, Image[] planes, int x, int y, Span<float> row, Span<float> joined)
    {
        int own = image.Channels, ch = own + planes.Length, columns = row.Length / own;
        VirtualPixels.CopyRow(image, x, y, columns, row);
        for (int i = 0; i < columns; i++) row.Slice(i * own, own).CopyTo(joined[(i * ch)..]);
        for (int m = 0; m < planes.Length; m++)
        {
            VirtualPixels.CopyRow(planes[m], x, y, columns, row);
            for (int i = 0; i < columns; i++) joined[i * ch + own + m] = row[i];
        }
    }

    private static void Scale2X(in Neighborhood n)
    {
        if (n.Same(1, 7) || n.Same(3, 5))
        {
            n.Fill(4, 4);
            return;
        }
        n.Copy(n.Same(1, 3) ? 3 : 4, 0);
        n.Copy(n.Same(1, 5) ? 5 : 4, 1);
        n.Copy(n.Same(3, 7) ? 3 : 4, 2);
        n.Copy(n.Same(5, 7) ? 5 : 4, 3);
    }

    private static void Scale3X(in Neighborhood n)
    {
        n.Fill(9, 4);
        if (n.Same(1, 7) || n.Same(3, 5)) return;
        bool upLeft = n.Same(3, 1), upRight = n.Same(5, 1), downLeft = n.Same(3, 7), downRight = n.Same(5, 7);
        if (upLeft) n.Copy(3, 0);
        if (upLeft && !n.Same(4, 2) || upRight && !n.Same(4, 0)) n.Copy(1, 1);
        if (upRight) n.Copy(5, 2);
        if (upLeft && !n.Same(4, 6) || downLeft && !n.Same(4, 0)) n.Copy(3, 3);
        if (upRight && !n.Same(4, 8) || downRight && !n.Same(4, 2)) n.Copy(5, 5);
        if (downLeft) n.Copy(3, 6);
        if (downLeft && !n.Same(4, 8) || downRight && !n.Same(4, 6)) n.Copy(7, 7);
        if (downRight) n.Copy(5, 8);
    }

    private static void Eagle2X(in Neighborhood n)
    {
        n.Fill(4, 4);
        if (n.Same(0, 1) && n.Same(1, 3)) n.Copy(0, 0);
        if (n.Same(1, 2) && n.Same(2, 5)) n.Copy(2, 1);
        if (n.Same(3, 6) && n.Same(6, 7)) n.Copy(6, 2);
        if (n.Same(5, 8) && n.Same(8, 7)) n.Copy(8, 3);
    }

    private static void Eagle3X(in Neighborhood n) => Eagle3(n, edges: true);

    private static void Eagle3XB(in Neighborhood n) => Eagle3(n, edges: false);

    private static void Eagle3(in Neighborhood n, bool edges)
    {
        bool topLeft = n.Same(0, 1) && n.Same(0, 3), topRight = n.Same(1, 2) && n.Same(2, 5);
        bool bottomLeft = n.Same(3, 6) && n.Same(6, 7), bottomRight = n.Same(5, 7) && n.Same(7, 8);
        n.Fill(9, 4);
        if (topLeft) n.Copy(0, 0);
        if (topRight) n.Copy(1, 2);
        if (bottomLeft) n.Copy(3, 6);
        if (bottomRight) n.Copy(5, 8);
        if (!edges) return;
        if (topLeft && topRight) n.Mix(1, 0, 2);
        if (topLeft && bottomLeft) n.Mix(3, 0, 6);
        if (topRight && bottomRight) n.Mix(5, 2, 8);
        if (bottomLeft && bottomRight) n.Mix(7, 6, 8);
    }

    private static void Epbx2X(in Neighborhood n)
    {
        n.Fill(4, 4);
        if (n.Same(3, 5) || n.Same(1, 7)) return;
        if (!(n.Same(4, 3) || n.Same(4, 7) || n.Same(4, 5) || n.Same(4, 1)
            || (!n.Same(0, 8) || n.Same(4, 6) || n.Same(3, 2)) && (!n.Same(6, 2) || n.Same(4, 0) || n.Same(4, 8))))
            return;
        if (Edge(n, 1, 3, 4, 0, 8, 2, 6)) n.Mix(0, 1, 3);
        if (Edge(n, 5, 1, 4, 2, 6, 8, 0)) n.Mix(1, 5, 1);
        if (Edge(n, 3, 7, 4, 6, 2, 0, 8)) n.Mix(2, 3, 7);
        if (Edge(n, 7, 5, 4, 8, 0, 6, 2)) n.Mix(3, 7, 5);

        static bool Edge(in Neighborhood n, int a, int b, int c, int d, int e, int f, int g)
            => n.Same(a, b) && (n.Same(c, d) || n.Same(c, e) || n.Same(a, f) || n.Same(b, g));
    }

    private static void Fish2X(in Neighborhood n)
    {
        float i0 = n.Intensity(0), i1 = n.Intensity(1), i3 = n.Intensity(3);
        n.Copy(0, 0);
        n.Copy(i0 > i1 ? 0 : 1, 1);
        n.Copy(i0 > i3 ? 0 : 3, 2);
        bool ae = n.Same(0, 4), bd = n.Same(1, 3), ab = n.Same(0, 1), de = n.Same(3, 4), ad = n.Same(0, 3), be = n.Same(1, 4);
        if (ae && bd && ab) n.Copy(0, 3);
        else if (ad && de && !ab) Corner(n, 1, 0, 4, 3);
        else if (be && de && !ab) Corner(n, 0, 1, 3, 4);
        else if (ad && ab && !be) Corner(n, 4, 3, 1, 0);
        else if (ab && be && !ad) Corner(n, 3, 0, 4, 1);
        else if (ae && (!bd || i1 > i0)) n.Mix(3, 0, 4);
        else if (bd && (!ae || i0 > i1)) n.Mix(3, 1, 3);
        else if (ab) Line(n, 0, 1, 3, 4);
        else if (de) Line(n, 3, 4, 0, 1);
        else if (ad) Line(n, 0, 3, 1, 4);
        else if (be) Line(n, 1, 4, 0, 3);
        else n.Mix(3, 0, 1, 3, 4);

        static void Corner(in Neighborhood n, int a, int b, int c, int d)
        {
            if (n.Intensity(b) > n.Intensity(a)) n.Mix(3, b, c, d);
            else n.Mix(3, a, b, c);
        }

        static void Line(in Neighborhood n, int a, int b, int c, int d)
        {
            if (n.Intensity(c) > n.Intensity(a)) n.Mix(3, c, d);
            else n.Mix(3, a, b);
        }
    }

    private static void Xbr2X(in Neighborhood n)
    {
        // Per quadrant: the nearer pair of neighbours and the pixels compared along and across the edge.
        Quadrant(n, 0, 11, 7, 16, 8, 6, 10, 2, 17, 5, 13, 1);
        Quadrant(n, 1, 7, 13, 18, 6, 8, 14, 2, 17, 9, 11, 3);
        Quadrant(n, 2, 11, 17, 6, 18, 16, 10, 22, 7, 15, 13, 21);
        // The last quadrant of the original pairs its comparisons differently from the others.
        int along = W(n, 12, 8) + W(n, 12, 16) + W(n, 18, 14) + W(n, 18, 22) + 4 * W(n, 13, 17);
        int across = W(n, 11, 17) + W(n, 17, 23) + W(n, 17, 19) + W(n, 7, 13) + 4 * W(n, 12, 18);
        Choose(n, 3, along < across, W(n, 12, 13) <= W(n, 12, 17) ? 13 : 17);

        static int W(in Neighborhood n, int a, int b) => n.Same(a, b) ? 0 : 1;

        static void Quadrant(in Neighborhood n, int to, int a, int b, int s, int t, int corner, int c1, int c2, int a1, int a2, int b1, int b2)
        {
            int along = W(n, 12, s) + W(n, 12, t) + W(n, corner, c1) + W(n, corner, c2) + 4 * W(n, a, b);
            // a's outer neighbours are compared with a, b's with b.
            int across = to == 0 ? W(n, 11, a1) + W(n, 11, a2) + W(n, 7, b1) + W(n, 7, b2)
                : to == 1 ? W(n, 13, a1) + W(n, 13, a2) + W(n, 7, b1) + W(n, 7, b2)
                : W(n, 11, a1) + W(n, 11, a2) + W(n, 17, b1) + W(n, 17, b2);
            Choose(n, to, along < across + 4 * W(n, 12, corner), W(n, 12, a) <= W(n, 12, b) ? a : b);
        }

        static void Choose(in Neighborhood n, int to, bool mix, int with)
        {
            if (mix) n.Mix(to, with, 12);
            else n.Copy(12, to);
        }
    }

    /// <summary>The blending rule for each pattern of differing neighbours, one bit per neighbour.</summary>
    private static ReadOnlySpan<byte> Hq2XRules =>
    [
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 15, 12, 5, 3, 17, 13,
        4, 4, 6, 18, 4, 4, 6, 18, 5, 3, 12, 12, 5, 3, 1, 12,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 17, 13, 5, 3, 16, 14,
        4, 4, 6, 18, 4, 4, 6, 18, 5, 3, 16, 12, 5, 3, 1, 14,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 19, 12, 12, 5, 19, 16, 12,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 16, 12, 5, 3, 16, 12,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 19, 1, 12, 5, 19, 1, 14,
        4, 4, 6, 2, 4, 4, 6, 18, 5, 3, 16, 12, 5, 19, 1, 14,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 15, 12, 5, 3, 17, 13,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 16, 12, 5, 3, 16, 12,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 17, 13, 5, 3, 16, 14,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 16, 13, 5, 3, 1, 14,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 16, 12, 5, 3, 16, 13,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 16, 12, 5, 3, 1, 12,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 16, 12, 5, 3, 1, 14,
        4, 4, 6, 2, 4, 4, 6, 2, 5, 3, 1, 12, 5, 3, 1, 14,
    ];

    /// <summary>
    /// The rule for each quadrant (times 256) and set of neighbours that differ from the centre, where neighbour i in
    /// reading order, without the centre, is bit i.
    /// </summary>
    private static readonly byte[] Hq2XLookup = CreateHq2XLookup();

    private static byte[] CreateHq2XLookup()
    {
        byte[] table = new byte[4 * 256];
        // Neighbours in the order the pattern bits are assigned for the top left quadrant, highest bit first.
        int[] order = [7, 6, 5, 4, 3, 2, 1, 0], turn = [2, 4, 7, 1, 6, 0, 3, 5];
        for (int quadrant = 0; quadrant < 4; quadrant++)
        {
            for (int set = 0; set < 256; set++)
            {
                int pattern = 0;
                foreach (int i in order) pattern = pattern * 2 + (set >> i & 1);
                table[quadrant * 256 + set] = Hq2XRules[pattern];
            }
            order = Array.ConvertAll(turn, i => order[i]);
        }
        return table;
    }

    private static void Hq2X(in Neighborhood n)
    {
        int set = 0;
        for (int i = 0; i < 8; i++) if (!n.Same(4, i < 4 ? i : i + 1)) set |= 1 << i;
        ReadOnlySpan<byte> rules = Hq2XLookup;
        Hq2XRule(n, rules[set], 0, 0, 1, 3, 5, 7);
        Hq2XRule(n, rules[256 + set], 1, 2, 5, 1, 7, 3);
        Hq2XRule(n, rules[512 + set], 3, 8, 7, 5, 3, 1);
        Hq2XRule(n, rules[768 + set], 2, 6, 3, 7, 1, 5);
    }

    private static void Hq2XRule(in Neighborhood n, int rule, int to, int a, int b, int d, int f, int h)
    {
        const int e = 4;
        bool corner = n.Same(b, d);
        switch (rule)
        {
            case 0: n.Copy(e, to); break;
            case 1: n.Weigh(to, 0.75, a, 0.25, a, 0.0); break;
            case 2: n.Weigh(to, 0.75, d, 0.25, d, 0.0); break;
            case 3: n.Weigh(to, 0.75, b, 0.25, b, 0.0); break;
            case 4: n.Weigh(to, 0.5, d, 0.25, b, 0.25); break;
            case 5: n.Weigh(to, 0.5, a, 0.25, b, 0.25); break;
            case 6: n.Weigh(to, 0.5, a, 0.25, d, 0.25); break;
            case 7: n.Weigh(to, 0.625, b, 0.25, d, 0.125); break;
            case 8: n.Weigh(to, 0.625, d, 0.25, b, 0.125); break;
            case 9: n.Weigh(to, 0.75, d, 0.125, b, 0.125); break;
            case 10: n.Weigh(to, 0.25, d, 0.375, b, 0.375); break;
            case 11: n.Weigh(to, 0.875, d, 0.0625, b, 0.0625); break;
            case 12: if (corner) n.Weigh(to, 0.5, d, 0.25, b, 0.25); else n.Copy(e, to); break;
            case 13: if (corner) n.Weigh(to, 0.25, d, 0.375, b, 0.375); else n.Copy(e, to); break;
            case 14: if (corner) n.Weigh(to, 0.875, d, 0.0625, b, 0.0625); else n.Copy(e, to); break;
            case 15: if (corner) n.Weigh(to, 0.5, d, 0.25, b, 0.25); else n.Weigh(to, 0.75, a, 0.25, a, 0.0); break;
            case 16: if (corner) n.Weigh(to, 0.75, d, 0.125, b, 0.125); else n.Weigh(to, 0.75, a, 0.25, a, 0.0); break;
            case 17: if (corner) n.Weigh(to, 0.25, d, 0.375, b, 0.375); else n.Weigh(to, 0.75, a, 0.25, a, 0.0); break;
            case 18: if (n.Same(b, f)) n.Weigh(to, 0.625, b, 0.25, d, 0.125); else n.Weigh(to, 0.75, d, 0.25, d, 0.0); break;
            default: if (n.Same(d, h)) n.Weigh(to, 0.625, d, 0.25, b, 0.125); else n.Weigh(to, 0.75, b, 0.25, b, 0.0); break;
        }
    }
}
