// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>What is chosen for each block and tile: quantisation, transform, correlation with luma, and sharpness.</summary>
internal sealed partial class JxlVarDctEncoder
{
    // ---- Adaptive quantisation (enc_adaptive_quantization.cc) ----

    private const float SimpleGamma = 226.0480446705883f, Ln2 = 0.693147181f, GammaReturn = 1.0f / 73.377132366608819f * 18.6580932135f * Ln2, GammaOffset = 7.14672470003f;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (Vector512<float> Numerator, Vector512<float> Denominator) GammaRatio(Vector512<float> v)
    {
        const float Epsilon = 1e-2f;
        v = Vector512.Max(v, Vector512<float>.Zero);
        Vector512<float> v2 = v * v;
        return (Fma(Vector512.Create(GammaReturn * 3 * SimpleGamma), v2, Vector512.Create(Epsilon)),
            Fma(v * (Ln2 * SimpleGamma), v2, Vector512.Create(GammaOffset * Ln2 + Epsilon)));
    }

    /// <summary>Fills the field of quantisation, and sets its scale.</summary>
    private void FindQuantisation()
    {
        float quantDc = InitialQuantDc(_distance);
        int blocks = _blocksX * _blocksY;
        if (_effort < 5)
        {
            SetScale(quantDc, 0.79f / _distance, 0);
            _field.AsSpan(0, blocks).Fill(0.79f / _distance);
            return;
        }
        float target = _header.Filter.Gaborish ? _distance : _distance * 0.73f;
        JxlPlane activity = Activity();
        try
        {
            RowParallel.ForRange(_blocksY, _blocksX * 512L, (from, to) =>
            {
                for (int y = from; y < to; y++)
                {
                    Erode(activity, y, _field.AsSpan(y * _blocksX, _blocksX));
                    Modulate(y, target, 0.8294f / target);
                }
            });
        }
        finally
        {
            activity.Release();
        }
        SetScale(quantDc);
    }

    /// <summary>How much squares of 4 x 4 pixels differ from their surroundings; with a border of one square.</summary>
    private JxlPlane Activity()
    {
        int width = _blocksX * 8, squares = _blocksX * 2, height = _blocksY * 2;
        JxlPlane result = new(squares + 2, height + 2);
        RowParallel.ForRange(height, width * 40L, (from, to) =>
        {
            float[] work = System.Buffers.ArrayPool<float>.Shared.Rent(3 * (width + 32));
            Span<float> luma = work.AsSpan(0, width + 32), red = work.AsSpan(width + 32, width + 32), sums = work.AsSpan(2 * (width + 32), width + 32);
            for (int square = from; square < to; square++)
            {
                sums.Clear();
                for (int y = square * 4; y < square * 4 + 4; y++)
                {
                    int above = Math.Max(y - 1, 0), below = Math.Min(y + 1, height * 4 - 1);
                    Border(_planes[1].Row(y), luma, width);
                    Border(_planes[0].Row(y), red, width);
                    AddActivity(luma, red, _planes[1].Row(above), _planes[1].Row(below), _planes[0].Row(above), _planes[0].Row(below), sums, width);
                }
                Span<float> o = result.Row(square + 1);
                for (int x = 0; x < squares; x++)
                {
                    ReadOnlySpan<float> s = sums.Slice(x * 4, 4);
                    o[x + 1] = (s[0] + s[1] + s[2] + s[3]) * 0.25f;
                }
                o[0] = o[1];
                o[squares + 1] = o[squares];
            }
            System.Buffers.ArrayPool<float>.Shared.Return(work);
        });
        result.Row(1).CopyTo(result.Row(0));
        result.Row(height).CopyTo(result.Row(height + 1));
        return result;

        static void Border(ReadOnlySpan<float> from, Span<float> to, int width)
        {
            from[..width].CopyTo(to[1..]);
            to[0] = from[0];
            to[width + 1] = from[width - 1];
        }
    }

    private static void AddActivity(ReadOnlySpan<float> luma, ReadOnlySpan<float> red, ReadOnlySpan<float> lumaAbove, ReadOnlySpan<float> lumaBelow, ReadOnlySpan<float> redAbove, ReadOnlySpan<float> redBelow, Span<float> sums, int width)
    {
        Vector512<float> quarter = Vector512.Create(0.25f), scale = Vector512.Create(MathF.Sqrt(211.50759899638012f * 1e8f)), offset = Vector512.Create(26.481471032459346f);
        for (int x = 0; x < width; x += 16)
        {
            Vector512<float> v = Vector512.Create(luma[(x + 1)..]), r = Vector512.Create(red[(x + 1)..]);
            Vector512<float> average = quarter * (Vector512.Create(luma[(x + 2)..]) + Vector512.Create(luma[x..]) + (Vector512.Create(lumaBelow[x..]) + Vector512.Create(lumaAbove[x..])));
            Vector512<float> averageRed = quarter * (Vector512.Create(red[(x + 2)..]) + Vector512.Create(red[x..]) + (Vector512.Create(redBelow[x..]) + Vector512.Create(redAbove[x..])));
            (Vector512<float> numerator, Vector512<float> denominator) = GammaRatio(v + Vector512.Create(0.019f));
            Vector512<float> gamma = denominator / numerator, d = gamma * (v - average), dr = gamma * (r - averageRed);
            Vector512<float> difference = Fma(Vector512.Create(23.426802998210313f), dr * dr, d * d);
            (Fma(quarter, Vector512.Sqrt(Fma(difference, scale, offset)), Vector512.Create<float>(sums[x..]))).CopyTo(sums[x..]);
        }
    }

    /// <summary>FuzzyErosion(): for each block, from the least active squares near its four.</summary>
    private static void Erode(JxlPlane activity, int y, Span<float> output)
    {
        output.Clear();
        Span<float> v = stackalloc float[16];
        for (int fy = 2 * y; fy < 2 * y + 2; fy++)
        {
            ReadOnlySpan<float> above = activity.Row(fy), row = activity.Row(fy + 1), below = activity.Row(fy + 2);
            for (int x = 0; x < output.Length; x += 8)
            {
                // Near the end the last whole vector.
                int at = Math.Min(2 * x, Math.Max(0, row.Length - 18)), skip = 2 * x - at;
                Vector512<float> a0, a1, a2, a3;
                if (row.Length >= 18)
                {
                    Vector512<float> infinite = Vector512.Create(float.PositiveInfinity);
                    a0 = a1 = a2 = a3 = infinite;
                    ReadOnlySpan<float> t = above[at..], m = row[at..], b = below[at..];
                    Insert(Vector512.Create(t), ref a0, ref a1, ref a2, ref a3);
                    Insert(Vector512.Create(t[1..]), ref a0, ref a1, ref a2, ref a3);
                    Insert(Vector512.Create(t[2..]), ref a0, ref a1, ref a2, ref a3);
                    Insert(Vector512.Create(m), ref a0, ref a1, ref a2, ref a3);
                    Insert(Vector512.Create(m[1..]), ref a0, ref a1, ref a2, ref a3);
                    Insert(Vector512.Create(m[2..]), ref a0, ref a1, ref a2, ref a3);
                    Insert(Vector512.Create(b), ref a0, ref a1, ref a2, ref a3);
                    Insert(Vector512.Create(b[1..]), ref a0, ref a1, ref a2, ref a3);
                    Insert(Vector512.Create(b[2..]), ref a0, ref a1, ref a2, ref a3);
                    ((Vector512.Create(m[1..]) + a0 + a1 + (a2 + a3)) * 0.05f).CopyTo(v);
                }
                else
                {
                    for (int i = 0; i < 2 * output.Length; i++) v[i] = Single(above, row, below, i);
                }
                for (int i = 0; i < 8 && x + i < output.Length; i++) output[x + i] += v[skip + 2 * i] + v[skip + 2 * i + 1];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Insert(Vector512<float> v, ref Vector512<float> a0, ref Vector512<float> a1, ref Vector512<float> a2, ref Vector512<float> a3)
        {
            Vector512<float> t = Vector512.Min(a0, v);
            v = Vector512.Max(a0, v);
            a0 = t;
            t = Vector512.Min(a1, v);
            v = Vector512.Max(a1, v);
            a1 = t;
            t = Vector512.Min(a2, v);
            v = Vector512.Max(a2, v);
            a2 = t;
            a3 = Vector512.Min(a3, v);
        }

        static float Single(ReadOnlySpan<float> above, ReadOnlySpan<float> row, ReadOnlySpan<float> below, int x)
        {
            Span<float> all = [above[x], above[x + 1], above[x + 2], row[x], row[x + 1], row[x + 2], below[x], below[x + 1], below[x + 2]];
            all.Sort();
            return (row[x + 1] + all[0] + all[1] + all[2] + all[3]) * 0.05f;
        }
    }

    /// <summary>The mask for the choice of transforms, and PerBlockModulations().</summary>
    private void Modulate(int by, float target, float scale)
    {
        const float RedStart = 0.0073200141118951231f, RedLength = 0.019421555948474039f, BlueLength = 0.086890611400405895f, BlueStart = 0.26973418507870539f, Ratio = 30.610615782142737f;
        float dampen = target >= 7 ? Math.Max(0, 1 - (target - 7) / 7) : 1, mul = scale * dampen, add = (1 - dampen) * 0.5f * scale, strength = 2.177823400325309f * (1 - 0.25f * target);
        ReadOnlySpan<float> bx = _planes[0].Samples, bluma = _planes[1].Samples, bb = _planes[2].Samples;
        int stride = _planes[0].Stride;
        Span<float> field = _field.AsSpan(by * _blocksX, _blocksX), mask = _mask.AsSpan(by * _blocksX, _blocksX);
        Vector256<int> right = Vector256.Create(-1, -1, -1, -1, -1, -1, -1, 0);
        for (int x = 0; x < field.Length; x++)
        {
            float v = field[x];
            mask[x] = 1f / (v + 0.001f);
            // ComputeMask().
            float v1 = Math.Max(v * 0.74760422233706747f, 1e-3f), v2 = 1 / (v1 + 305.04035728311436f), v3 = 1 / (v1 * v1 + 2.1925739705298404f), v4 = 1 / (v1 * v1 + 0.25f * 2.1925739705298404f);
            float value = -0.74174993f + (3.2353257320940401f * v4 + (12.906028311180409f * v2 + 5.0220313103171232f * v3));

            int at = by * 8 * stride + x * 8;
            Vector256<float> detail = default, reds = default, blues = default, ratios = default;
            Vector256<float> luma = Vector256.Create(bluma[at..]);
            for (int y = 0; y < 8; y++, at += stride)
            {
                ReadOnlySpan<float> row = bluma[at..];
                Vector256<float> next = y == 7 ? luma : Vector256.Create(bluma[(at + stride)..]);
                Vector256<float> beside = Vector256.Create(row[1], row[2], row[3], row[4], row[5], row[6], row[7], row[7]);
                detail += Vector256.Abs(luma - beside) + Vector256.Abs(luma - next);
                Vector256<float> px = Vector256.Create(bx[at..]), pb = Vector256.Create(bb[at..]);
                reds += Vector256.Min(Vector256.Max(px - Vector256.Create(RedStart), default), Vector256.Create(RedLength));
                blues += Vector256.Min(Vector256.Max(pb - (luma + Vector256.Create(BlueStart)), default), Vector256.Create(BlueLength));
                Vector256<float> biased = luma + Vector256.Create(0.16f);
                (Vector512<float> numerator, Vector512<float> denominator) = GammaRatio(Vector512.Create(biased - px, biased + px));
                Vector512<float> both = numerator / denominator;
                ratios += both.GetLower() + both.GetUpper();
                luma = next;
            }
            value += Vector256.Sum(detail) * (-2.0052193233688884f / 112);
            if (strength >= 0)
            {
                value += strength * -0.009174542291185913f;
                value += Math.Min(Vector256.Sum(reds), Ratio * RedLength) * (strength * 5.992297772961519f / Ratio) + Math.Min(Vector256.Sum(blues), Ratio * BlueLength) * (strength / Ratio);
            }
            value += -0.15526878023684174f * Ln2 * MathF.Log2(Vector256.Sum(ratios) * (0.5f / 64));
            field[x] = MathF.Exp(value) * mul + add;
        }
    }

    // ---- GaborishInverse() ----

    /// <summary>Applies about the inverse of the filter that the decoder applies.</summary>
    private void SharpenForGaborish()
    {
        const double Mul = 0.9908511000000001, R = Mul * -0.092359145662814029, D = Mul * -0.039253623634014627, R2 = Mul * 0.016176494530216929, L = Mul * 0.00083458437774987476, D2 = Mul * 0.004512465323949319;
        const double Sum = 1 + 4 * (R + R2 + D + D2) + 8 * L;
        int width = _blocksX * 8, height = _blocksY * 8;
        for (int c = 0; c < 3; c++)
        {
            JxlPlane from = _planes[c], to = new(width, height);
            _planes[c] = to;
            RowParallel.ForRange(height, width * 12L, (first, end) =>
            {
                int length = width + 32;
                float[] work = System.Buffers.ArrayPool<float>.Shared.Rent(3 * length);
                Span<float> middle = work.AsSpan(0, length), near = work.AsSpan(length, length), far = work.AsSpan(2 * length, length);
                Vector512<float> centre = Vector512.Create((float)(1 / Sum)), r = Vector512.Create((float)(R / Sum)), d = Vector512.Create((float)(D / Sum));
                Vector512<float> r2 = Vector512.Create((float)(R2 / Sum)), l = Vector512.Create((float)(L / Sum)), d2 = Vector512.Create((float)(D2 / Sum));
                for (int y = first; y < end; y++)
                {
                    from.Row(y)[..width].CopyTo(middle[2..]);
                    Add(from.Row(Mirror(y - 1, height)), from.Row(Mirror(y + 1, height)), near[2..], width);
                    Add(from.Row(Mirror(y - 2, height)), from.Row(Mirror(y + 2, height)), far[2..], width);
                    Extend(middle, width);
                    Extend(near, width);
                    Extend(far, width);
                    Span<float> o = to.Row(y);
                    for (int x = 0; x < width; x += 16)
                    {
                        ReadOnlySpan<float> m = middle[x..], n = near[x..], f = far[x..];
                        Vector512<float> sum = centre * Vector512.Create(m[2..]);
                        sum = Fma(r, Vector512.Create(m[1..]) + Vector512.Create(m[3..]) + Vector512.Create(n[2..]), sum);
                        Vector512<float> n1 = Vector512.Create(n[1..]) + Vector512.Create(n[3..]), n2 = Vector512.Create(n) + Vector512.Create(n[4..]);
                        Vector512<float> f1 = Vector512.Create(f[1..]) + Vector512.Create(f[3..]), f2 = Vector512.Create(f) + Vector512.Create(f[4..]);
                        sum = Fma(r2, Vector512.Create(m) + Vector512.Create(m[4..]) + Vector512.Create(f[2..]), sum);
                        sum = Fma(d, n1, sum);
                        sum = Fma(l, n2 + f1, sum);
                        Fma(d2, f2, sum).CopyTo(o[x..]);
                    }
                }
                System.Buffers.ArrayPool<float>.Shared.Return(work);
            });
            from.Release();
        }

        static int Mirror(int x, int size) => x < 0 ? -x - 1 : x >= size ? 2 * size - 1 - x : x;

        static void Extend(Span<float> v, int width)
        {
            (v[0], v[1]) = (v[3], v[2]);
            (v[width + 2], v[width + 3]) = (v[width + 1], v[width]);
        }

        static void Add(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> to, int width)
        {
            for (int x = 0; x < width; x += 8) (Vector256.Create(a[x..]) + Vector256.Create(b[x..])).CopyTo(to[x..]);
        }
    }

    // ---- Tiles ----

    /// <summary>One by the steps of the quantisation, for each table; 0 for the lowest frequencies, which are coded apart.</summary>
    private static readonly float[]?[] s_weights = new float[]?[JxlStrategy.Tables];

    private static float[] Weights(int strategy)
    {
        int table = JxlStrategy.Table(strategy);
        if (s_weights[table] is { } known) return known;
        float[] steps = JxlQuantEncoding.LibrarySteps(table), w = new float[steps.Length];
        for (int i = 0; i < w.Length; i++) w[i] = 1f / steps[i];
        int cx = Math.Max(JxlStrategy.BlocksX(strategy), JxlStrategy.BlocksY(strategy)), cy = Math.Min(JxlStrategy.BlocksX(strategy), JxlStrategy.BlocksY(strategy));
        for (int i = 0; i < 3 * cy; i++) w.AsSpan(i / cy * (w.Length / 3) + i % cy * cx * 8, cx).Clear();
        return s_weights[table] = w;
    }

    private ReadOnlySpan<float> Pixels(int c, int bx, int by) => _planes[c].Samples[(by * 8 * _planes[c].Stride + bx * 8)..];

    /// <summary>LossyFrameHeuristics(), the part for tiles.</summary>
    private void FindTiles()
    {
        bool correlates = _effort >= 5;
        int blocks = _blocksX * _blocksY;
        // Luma by the step of X, X, luma by the step of B, B.
        float[] averages = correlates ? System.Buffers.ArrayPool<float>.Shared.Rent(CoderSupport.Size(4L * blocks)) : [];
        try
        {
            RowParallel.ForRange(_tilesX * _tilesY, 1L << 20, (from, to) =>
            {
                JxlVarDctScratch scratch = JxlVarDctScratch.Take();
                for (int i = from; i < to; i++)
                {
                    int tx = i % _tilesX, ty = i / _tilesX, x = tx * TileBlocks, y = ty * TileBlocks;
                    Tile tile = new(i, x, y, Math.Min(TileBlocks, _blocksX - x), Math.Min(TileBlocks, _blocksY - y));
                    if (_effort >= 7) Correlate(tile, false, scratch, averages);
                    if (correlates) ChooseTransforms(tile, scratch);
                    else for (int k = 0; k < tile.Height; k++) _strategies.AsSpan((y + k) * _blocksX + x, tile.Width).Fill(1);
                    ChooseSharpness(tile, scratch);
                    AdjustField(tile);
                    if (correlates) Correlate(tile, true, scratch, averages);
                }
                JxlVarDctScratch.Return(scratch);
            });
            if (!correlates) return;
            _correlation.DcX = BestFactor(averages.AsSpan(0, blocks), averages.AsSpan(blocks, blocks), 0, 1e-5f, _effort <= 6);
            _correlation.DcB = BestFactor(averages.AsSpan(2 * blocks, blocks), averages.AsSpan(3 * blocks, blocks), 1, 1e-5f, _effort <= 6);
        }
        finally
        {
            if (averages.Length > 0) System.Buffers.ArrayPool<float>.Shared.Return(averages);
        }
    }

    private readonly record struct Tile(int Index, int X, int Y, int Width, int Height);

    /// <summary>AdjustQuantField() and SetQuantFieldRect().</summary>
    private void AdjustField(Tile t)
    {
        for (int y = t.Y; y < t.Y + t.Height; y++)
            for (int x = t.X; x < t.X + t.Width; x++)
            {
                int at = y * _blocksX + x, s = _strategies[at];
                if ((s & 1) == 0) continue;
                int w = JxlStrategy.BlocksX(s >> 1), h = JxlStrategy.BlocksY(s >> 1);
                float max = _field[at];
                for (int iy = 0; iy < h; iy++) foreach (float v in _field.AsSpan(at + iy * _blocksX, w)) max = Math.Max(max, v);
                int quant = (int)Math.Clamp(max * _inverseScale + 0.5f, 1f, 256f);
                for (int iy = 0; iy < h; iy++) _quants.AsSpan(at + iy * _blocksX, w).Fill(quant);
            }
    }

    // ---- Chroma from luma (enc_chroma_from_luma.cc) ----

    /// <summary>ComputeTile(): before (with transforms of 8 x 8) or after the choice of the transforms.</summary>
    private void Correlate(Tile t, bool chosen, JxlVarDctScratch scratch, float[] averages)
    {
        int count = 0, blocks = _blocksX * _blocksY;
        const int Max = JxlVarDctScratch.MaxSize;
        float q = chosen ? _scale * 400f : 1, stepX = chosen ? DcStep(0) : 1, stepB = chosen ? DcStep(2) : 1;
        Vector512<float> scale = Vector512.Create(q);
        Span<float> data = scratch.Correlation, block = scratch.Block, dc = stackalloc float[64];
        for (int by = t.Y; by < t.Y + t.Height; by++)
            for (int bx = t.X; bx < t.X + t.Width; bx++)
            {
                int at = by * _blocksX + bx, s = chosen ? _strategies[at] : 1;
                if ((s & 1) == 0) continue;
                s >>= 1;
                int w = JxlStrategy.BlocksX(s), h = JxlStrategy.BlocksY(s), size = 64 * w * h, cx = Math.Max(w, h), cy = Math.Min(w, h);
                for (int c = 0; c < 3; c++)
                {
                    Span<float> channel = block.Slice(c * size, size);
                    JxlDct.FromPixels(s, Pixels(c, bx, by), _planes[c].Stride, channel, scratch.Transform);
                    if (chosen)
                    {
                        JxlDct.Averages(s, channel, dc, 8);
                        for (int iy = 0; iy < h; iy++)
                            for (int ix = 0; ix < w; ix++)
                            {
                                int o = at + iy * _blocksX + ix;
                                float v = dc[iy * 8 + ix];
                                if (c == 1) (averages[o], averages[2 * blocks + o]) = (v * stepX, v * stepB);
                                else averages[(c + 1) * blocks + o] = v * (c == 0 ? stepX : stepB);
                            }
                    }
                    for (int iy = 0; iy < cy; iy++) channel.Slice(iy * cx * 8, cx).Clear();
                }
                float[] weights = Weights(s);
                ReadOnlySpan<float> wx = weights.AsSpan(0, size), wb = weights.AsSpan(2 * size, size);
                ReadOnlySpan<float> ix2 = block[..size], iy2 = block.Slice(size, size), ib2 = block.Slice(2 * size, size);
                Span<float> yx = data.Slice(count, size), ox = data.Slice(Max + count, size), yb = data.Slice(2 * Max + count, size), ob = data.Slice(3 * Max + count, size);
                while (wx.Length >= 16)
                {
                    Vector512<float> sx = Vector512.Create(wx) * scale, sb = Vector512.Create(wb) * scale, luma = Vector512.Create(iy2);
                    (luma * sx).CopyTo(yx);
                    (Vector512.Create(ix2) * sx).CopyTo(ox);
                    (luma * sb).CopyTo(yb);
                    (Vector512.Create(ib2) * sb).CopyTo(ob);
                    wx = wx[16..];
                    wb = wb[16..];
                    ix2 = ix2[16..];
                    iy2 = iy2[16..];
                    ib2 = ib2[16..];
                    yx = yx[16..];
                    ox = ox[16..];
                    yb = yb[16..];
                    ob = ob[16..];
                }
                count += size;
            }
        bool fast = chosen && _effort <= 6;
        _factorsX[t.Index] = BestFactor(data[..count], data.Slice(Max, count), 0, 1e-3f, fast);
        _factorsB[t.Index] = BestFactor(data.Slice(2 * Max, count), data.Slice(3 * Max, count), 1, 1e-3f, fast);
    }

    /// <summary>FindBestMultiplier(): what multiple of <paramref name="m"/> leaves the least of <paramref name="s"/>.</summary>
    private static sbyte BestFactor(ReadOnlySpan<float> m, ReadOnlySpan<float> s, float start, float penalty, bool fast)
    {
        if (m.Length == 0) return 0;
        const float InverseFactor = 1f / JxlCorrelation.DefaultFactor;
        float x = 0;
        int whole = m.Length & ~15;
        if (fast)
        {
            Vector512<float> ca = default, cb = default;
            for (ReadOnlySpan<float> vm = m[..whole], vs = s[..whole]; vm.Length >= 16 && vs.Length >= 16; vm = vm[16..], vs = vs[16..])
            {
                Vector512<float> v = Vector512.Create(vm), a = v * InverseFactor, b = v * start - Vector512.Create(vs);
                ca = Fma(a, a, ca);
                cb = Fma(a, b, cb);
            }
            float sa = Vector512.Sum(ca), sb = Vector512.Sum(cb);
            for (int i = whole; i < m.Length; i++)
            {
                float a = m[i] * InverseFactor, b = m[i] * start - s[i];
                sa += a * a;
                sb += a * b;
            }
            x = -sb / (sa + (m.Length + 15 & ~15) * penalty * 0.5f);
        }
        else
        {
            for (int i = 0; i < 20; i++)
            {
                (float d, float above, float below) = Slope(m, s, start, penalty, x);
                float step = d / ((above - below) / 2);
                x -= Math.Min(20, Math.Max(-20, step));
                if (Math.Abs(step) < 3e-3f) break;
            }
        }
        return (sbyte)Math.Max(-128f, Math.Min(127f, MathF.Round(x, MidpointRounding.AwayFromZero)));
    }

    /// <summary>CFLFunction::Compute(): the derivative at x, x + 1 and x - 1.</summary>
    private static (float Here, float Above, float Below) Slope(ReadOnlySpan<float> m, ReadOnlySpan<float> s, float start, float penalty, float x)
    {
        const float InverseFactor = 1f / JxlCorrelation.DefaultFactor;
        // The original counts whole vectors.
        float line = 2 * penalty * (m.Length + 15 & ~15);
        Vector512<float> x0 = Vector512.Create(x), x1 = Vector512.Create(x + 1), x2 = Vector512.Create(x - 1), d0 = default, d1 = default, d2 = default;
        Span<float> rest = stackalloc float[32];
        while (m.Length > 0)
        {
            Vector512<float> v, o;
            if (m.Length >= 16 && s.Length >= 16) (v, o) = (Vector512.Create(m), Vector512.Create(s));
            else
            {
                rest.Clear();
                m.CopyTo(rest);
                s.CopyTo(rest[16..]);
                (v, o) = (Vector512.Create<float>(rest), Vector512.Create<float>(rest[16..]));
                m = s = [];
            }
            Vector512<float> a = v * InverseFactor, b = v * start - o, a2 = a * (2f / 3), y0 = Fma(a, x0, b);
            // The original tests only the value at x against the threshold.
            Vector512<float> counts = Vector512.LessThan(Vector512.Abs(y0), Vector512.Create(100f));
            d0 += Term(y0, a2) & counts;
            d1 += Term(Fma(a, x1, b), a2) & counts;
            d2 += Term(Fma(a, x2, b), a2) & counts;
            if (m.Length == 0) break;
            m = m[16..];
            s = s[16..];
        }
        return (line * x + Vector512.Sum(d0), line * (x + 1) + Vector512.Sum(d1), line * (x - 1) + Vector512.Sum(d2));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector512<float> Term(Vector512<float> v, Vector512<float> a2)
        {
            Vector512<float> negative = Vector512.LessThan(v, Vector512<float>.Zero) & Vector512.Create(-0f);
            return a2 * (Vector512.Abs(v) + Vector512<float>.One) ^ negative;
        }
    }

    // ---- Transforms (enc_ac_strategy.cc) ----

    private readonly record struct Costs(float One, float Factors0, float Factors2);

    /// <summary>EstimateEntropy(): about how many bits a transform takes, and how much it loses.</summary>
    private float Estimate(int strategy, int bx, int by, Costs costs, JxlVarDctScratch scratch)
    {
        int w = JxlStrategy.BlocksX(strategy), h = JxlStrategy.BlocksY(strategy), blocks = w * h, size = 64 * blocks, at = by * _blocksX + bx;
        Span<float> block = scratch.Block;
        for (int c = 0; c < 3; c++) JxlDct.FromPixels(strategy, Pixels(c, bx, by), _planes[c].Stride, block.Slice(c * size, size), scratch.Transform);
        float quant, masking;
        if (blocks == 1) (quant, masking) = (_field[at], 2 * _mask[at]);
        else if (blocks == 2)
        {
            int other = h == 2 ? at + _blocksX : at + 1;
            (quant, masking) = (Math.Max(_field[at], _field[other]), 2 * Math.Max(_mask[at], _mask[other]));
        }
        else
        {
            float norm = 0, max = 0, sum = 0;
            for (int iy = 0; iy < h; iy++)
                for (int ix = 0; ix < w; ix++)
                {
                    float v = _field[at + iy * _blocksX + ix], m = _mask[at + iy * _blocksX + ix];
                    v *= v;
                    v *= v;
                    norm += v * v;
                    max = Math.Max(max, m);
                    sum += m * m;
                }
            quant = MathF.Sqrt(MathF.Sqrt(MathF.Sqrt(norm / blocks)));
            masking = MathF.Sqrt(sum / blocks) + max;
        }
        float[] weights = Weights(strategy);
        Vector512<float> loss = default, squares = default, q = Vector512.Create(quant), one = Vector512<float>.One;
        float entropy = 0;
        for (int c = 0; c < 3; c++)
        {
            Vector512<float> factor = Vector512.Create(c == 0 ? costs.Factors0 : c == 1 ? 0 : costs.Factors2), bits = default, some = default;
            ReadOnlySpan<float> v = block.Slice(c * size, size), luma = block.Slice(size, size), matrix = weights.AsSpan(c * size, size);
            while (v.Length >= 16 && luma.Length >= 16 && matrix.Length >= 16)
            {
                Vector512<float> value = (Vector512.Create(v) - Vector512.Create(luma) * factor) * (Vector512.Create(matrix) * q), rounded = Vector512.Round(value);
                Vector512<float> difference = Vector512.Abs(value - rounded);
                loss += difference;
                squares = Fma(difference, difference, squares);
                Vector512<float> magnitude = Vector512.Abs(rounded);
                bits += Vector512.GreaterThanOrEqual(magnitude, Vector512.Create(1.5f)) & Vector512.Create(4.4628149885273363f);
                bits = Fma(Vector512.Sqrt(magnitude), Vector512.Create(5.3359184934516337f), bits);
                some += Vector512.AndNot(one, Vector512.Equals(magnitude, Vector512<float>.Zero));
                v = v[16..];
                luma = luma[16..];
                matrix = matrix[16..];
            }
            float count = Vector512.Sum(some);
            entropy += Vector512.Sum(bits) + count * costs.One;
            int length = JxlBitWriter.CeilLog2((int)count + 1) + 1;
            entropy += 7.565053364251793f * (JxlBitWriter.CeilLog2(length + 17) + length);
        }
        return entropy + masking * (138f * Vector512.Sum(loss) + 50.46839691767866f * MathF.Sqrt(blocks * Vector512.Sum(squares)));
    }

    private readonly record struct Candidate(byte Strategy, byte Effort, float Add, float Mul);

    private static readonly Candidate[] s_candidates =
    [
        new(0, 1, 3, 0.745f), new(JxlStrategy.Dct4X4, 5, 4, 1.0179946967008329f), new(JxlStrategy.Dct2X2, 6, 4, 0.76721119707580943f),
        new(JxlStrategy.Dct4X8, 5, 0, 0.700754622182473063f), new(JxlStrategy.Dct8X4, 5, 0, 0.700754622182473063f), new(JxlStrategy.Identity, 5, 8, 0.81217614513585534f),
        new(JxlStrategy.Afv0, 6, 3, 0.70086131125719425f), new(JxlStrategy.Afv0 + 1, 6, 3, 0.70086131125719425f),
        new(JxlStrategy.Afv0 + 2, 6, 3, 0.70086131125719425f), new(JxlStrategy.Afv0 + 3, 6, 3, 0.70086131125719425f),
    ];

    private void SetStrategy(int bx, int by, int strategy)
    {
        int w = JxlStrategy.BlocksX(strategy), h = JxlStrategy.BlocksY(strategy), at = by * _blocksX + bx;
        for (int y = 0; y < h; y++) _strategies.AsSpan(at + y * _blocksX, w).Fill((byte)(strategy << 1));
        _strategies[at] |= 1;
    }

    /// <summary>ProcessRectACS().</summary>
    private void ChooseTransforms(Tile t, JxlVarDctScratch scratch)
    {
        Costs costs = new(1 + Math.Min(1, _distance * (1f / 3)) * 8.8703248061477744f, _correlation.X(_effort >= 7 ? _factorsX[t.Index] : 0), _correlation.B(_effort >= 7 ? _factorsB[t.Index] : 0));
        float[] entropies = scratch.Entropy;
        byte[] priorities = scratch.Priority;
        float mul8 = 1.0735757687292623f - 0.55f / (_distance + 1.4f);
        for (int y = 0; y < t.Height; y++)
            for (int x = 0; x < t.Width; x++)
            {
                float best = 1e30f;
                int choice = 0;
                foreach (Candidate c in s_candidates)
                {
                    if (c.Effort > _effort) continue;
                    float e = c.Add + c.Mul * Estimate(c.Strategy, t.X + x, t.Y + y, costs, scratch);
                    if (e < best) (best, choice) = (e, c.Strategy);
                }
                SetStrategy(t.X + x, t.Y + y, choice);
                entropies[y * 8 + x] = best * mul8;
            }

        float mul16X8 = 0.9019587899705066f - 0.55f / (_distance + 1.6f), mul16X16 = 0.82f - 0.35f / (_distance + 2.0f), mul16X32 = 0.84f - 0.1f / (_distance + 2.5f);
        ReadOnlySpan<int> merges = [JxlStrategy.Dct16X8, JxlStrategy.Dct8X16, JxlStrategy.Dct16X32, JxlStrategy.Dct32X16, JxlStrategy.Dct64X32, JxlStrategy.Dct32X64];
        priorities.AsSpan().Clear();
        for (int i = 0; i < merges.Length; i++)
        {
            int s = merges[i], w = JxlStrategy.BlocksX(s), h = JxlStrategy.BlocksY(s), level = i / 2;
            // The original has limits by effort too, but does not look at them.
            if (level == 2 && _speed > 1) continue;
            float mul = level == 0 ? mul16X8 : level == 1 ? mul16X32 : 1.26f;
            for (int cy = 0; cy + h - 1 < t.Height; cy += h)
                for (int cx = 0; cx + w - 1 < t.Width; cx += w)
                {
                    if (cy + 7 < t.Height && cx + 7 < t.Width)
                    {
                        if (_speed < 4 && s == JxlStrategy.Dct32X64)
                        {
                            if ((cy | cx) % 8 == 0) Divide(8, true, t, cx, cy, costs, mul, 1.43f, scratch);
                            continue;
                        }
                        if (s == JxlStrategy.Dct32X16) continue;
                    }
                    if (s == JxlStrategy.Dct16X32 && cy % 4 != 0 || s == JxlStrategy.Dct32X16 && cx % 4 != 0) continue;
                    if (cy + 3 < t.Height && cx + 3 < t.Width)
                    {
                        if (s == JxlStrategy.Dct16X32)
                        {
                            if ((cy | cx) % 4 == 0) Divide(4, _speed < 4, t, cx, cy, costs, mul, 0.9f, scratch);
                            continue;
                        }
                        if (s == JxlStrategy.Dct32X16) continue;
                    }
                    if (cy + 1 < t.Height && cx + 1 < t.Width)
                    {
                        if (s == JxlStrategy.Dct8X16)
                        {
                            if ((cy | cx) % 2 == 0) Divide(2, true, t, cx, cy, costs, mul, mul16X16, scratch);
                            continue;
                        }
                        if (s == JxlStrategy.Dct16X8) continue;
                    }
                    if (s == JxlStrategy.Dct8X16 && cy % 2 == 1 || s == JxlStrategy.Dct16X8 && cx % 2 == 1) continue;
                    Merge(s, t, cx, cy, costs, mul, (byte)(2 * level + 2), scratch);
                }
        }
        if (_effort < 6) return;
        for (int i = 0; i < 3; i++)
            for (int cy = i == 1 ? 0 : 1; cy + 1 < t.Height; cy += 2)
                for (int cx = i == 2 ? 0 : 1; cx + 1 < t.Width; cx += 2) Divide(2, true, t, cx, cy, costs, mul16X8, mul16X16, scratch);
    }

    /// <summary>TryMergeAcs().</summary>
    private void Merge(int strategy, Tile t, int cx, int cy, Costs costs, float mul, byte priority, JxlVarDctScratch scratch)
    {
        int w = JxlStrategy.BlocksX(strategy), h = JxlStrategy.BlocksY(strategy);
        float current = 0;
        for (int y = cy; y < cy + h; y++)
            for (int x = cx; x < cx + w; x++)
            {
                if (scratch.Priority[y * 8 + x] >= priority) return;
                current += scratch.Entropy[y * 8 + x];
            }
        float candidate = mul * Estimate(strategy, t.X + cx, t.Y + cy, costs, scratch);
        if (candidate >= current) return;
        for (int y = cy; y < cy + h; y++) scratch.Priority.AsSpan(y * 8 + cx, w).Fill(priority);
        Accept(strategy, t, cx, cy, candidate, scratch);
    }

    private void Accept(int strategy, Tile t, int cx, int cy, float entropy, JxlVarDctScratch scratch)
    {
        for (int y = cy; y < cy + JxlStrategy.BlocksY(strategy); y++) scratch.Entropy.AsSpan(y * 8 + cx, JxlStrategy.BlocksX(strategy)).Clear();
        scratch.Entropy[cy * 8 + cx] = entropy;
        SetStrategy(t.X + cx, t.Y + cy, strategy);
    }

    /// <summary>MultiBlockTransformCrossesHorizontalBoundary(): whether a block of the tile lies on both sides of the line above y.</summary>
    private bool CrossesRow(int x, int y, int end)
    {
        if (x >= _blocksX || y >= _blocksY || y % 8 == 0) return false;
        end = Math.Min(end, _blocksX);
        ReadOnlySpan<byte> row = _strategies.AsSpan(y * _blocksX, _blocksX);
        int limit = x & ~7;
        while (x != limit && (row[x] & 1) == 0) x--;
        while (x < end)
        {
            if ((row[x] & 1) == 0) return true;
            x += JxlStrategy.BlocksX(row[x] >> 1);
        }
        return false;
    }

    private bool CrossesColumn(int x, int y, int end)
    {
        if (x >= _blocksX || y >= _blocksY || x % 8 == 0) return false;
        end = Math.Min(end, _blocksY);
        int limit = y & ~7;
        while (y != limit && (_strategies[y * _blocksX + x] & 1) == 0) y--;
        while (y < end)
        {
            int s = _strategies[y * _blocksX + x];
            if ((s & 1) == 0) return true;
            y += JxlStrategy.BlocksY(s >> 1);
        }
        return false;
    }

    /// <summary>FindBestFirstLevelDivisionForSquare(): a square as it is, whole, or in halves of either direction.</summary>
    private void Divide(int blocks, bool whole, Tile t, int cx, int cy, Costs costs, float mulHalf, float mulWhole, JxlVarDctScratch scratch)
    {
        int half = blocks / 2, x = t.X + cx, y = t.Y + cy;
        (int square, int tall, int wide) = blocks switch
        {
            2 => (JxlStrategy.Dct16X16, JxlStrategy.Dct16X8, JxlStrategy.Dct8X16),
            4 => (JxlStrategy.Dct32X32, JxlStrategy.Dct32X16, JxlStrategy.Dct16X32),
            _ => (JxlStrategy.Dct64X64, JxlStrategy.Dct64X32, JxlStrategy.Dct32X64),
        };
        if (CrossesRow(x, y, x + blocks) || CrossesRow(x, y + blocks, x + blocks) || CrossesColumn(x, y, y + blocks) || CrossesColumn(x + blocks, y, y + blocks)) return;
        float e00 = 0, e01 = 0, e10 = 0, e11 = 0;
        for (int dy = 0; dy < half; dy++)
            for (int dx = 0; dx < half; dx++)
            {
                ReadOnlySpan<float> e = scratch.Entropy.AsSpan((cy + dy) * 8 + cx + dx);
                e00 += e[0];
                e01 += e[half];
                e10 += e[half * 8];
                e11 += e[half * 8 + half];
            }
        float left = float.MaxValue, right = float.MaxValue, top = float.MaxValue, bottom = float.MaxValue, all = float.MaxValue;
        int first = _strategies[y * _blocksX + x] >> 1;
        if (!CrossesColumn(x + half, y, y + blocks))
        {
            if (first != tall) left = mulHalf * Estimate(tall, x, y, costs, scratch);
            if (_strategies[y * _blocksX + x + half] >> 1 != tall) right = mulHalf * Estimate(tall, x + half, y, costs, scratch);
        }
        if (!CrossesRow(x, y + half, x + blocks))
        {
            if (first != wide) top = mulHalf * Estimate(wide, x, y, costs, scratch);
            if (_strategies[(y + half) * _blocksX + x] >> 1 != wide) bottom = mulHalf * Estimate(wide, x, y + half, costs, scratch);
        }
        if (whole) all = mulWhole * Estimate(square, x, y, costs, scratch);
        float columns = Math.Min(left, e00 + e10) + Math.Min(right, e01 + e11), rows = Math.Min(top, e00 + e01) + Math.Min(bottom, e10 + e11);
        if (all < columns && all < rows) Accept(square, t, cx, cy, all, scratch);
        else if (columns < rows)
        {
            if (left < e00 + e10) Accept(tall, t, cx, cy, left, scratch);
            if (right < e01 + e11) Accept(tall, t, cx + half, cy, right, scratch);
        }
        else
        {
            if (top < e00 + e01) Accept(wide, t, cx, cy, top, scratch);
            if (bottom < e10 + e11) Accept(wide, t, cx, cy + half, bottom, scratch);
        }
    }

    // ---- Strength of the edge-preserving filter (enc_ar_control_field.cc) ----

    private void ChooseSharpness(Tile t, JxlVarDctScratch scratch)
    {
        if (_distance < 0.5f || _effort < 6 || _header.Filter.EpfIterations == 0)
        {
            for (int y = t.Y; y < t.Y + t.Height; y++) _sharpness.AsSpan(y * _blocksX + t.X, t.Width).Fill(4);
            return;
        }
        // Squares of the Laplacian, from 2 pixels ahead of the tile to 2 behind it.
        const int Stride = JxlVarDctScratch.LaplacianStride;
        Span<float> laplacian = scratch.Laplacian;
        int width = _blocksX * 8, height = _blocksY * 8, px = t.X * 8 - 2, py = t.Y * 8 - 2, w = t.Width * 8 + 4, h = t.Height * 8 + 4;
        for (int y = Math.Max(0, -py); y < h && py + y < height; y++) SquaredLaplacian(py + y, px, w, laplacian[(y * Stride)..], width, height);

        // Root mean squares of squares of 4 x 4, and of those that lie between them.
        Span<float> aligned = scratch.Sums.AsSpan(0, 17 * 17), between = scratch.Sums.AsSpan(17 * 17, 17 * 17);
        for (int y = 0; y < t.Height * 2; y++)
            for (int x = 0; x < t.Width * 2; x++) aligned[y * 17 + x] = MathF.Sqrt(Sum4(laplacian[((y * 4 + 2) * Stride + x * 4 + 2)..])) * 0.25f;
        for (int y = 0; y <= t.Height * 2; y++)
            for (int x = 0; x <= t.Width * 2; x++)
            {
                int sx = px + x * 4 < 0 ? 2 : 0, sy = py + y * 4 < 0 ? 2 : 0, ex = Math.Min(4, width - px - x * 4), ey = Math.Min(4, height - py - y * 4);
                ReadOnlySpan<float> from = laplacian[((y * 4) * Stride + x * 4)..];
                float sum = 0;
                if (ex - sx == 4 && ey - sy == 4) sum = Sum4(from) / 16;
                else
                {
                    for (int iy = sy; iy < ey; iy++) foreach (float v in from[(iy * Stride + sx)..(iy * Stride + ex)]) sum += v;
                    sum /= (ex - sx) * (ey - sy);
                }
                between[y * 17 + x] = MathF.Sqrt(sum);
            }

        for (int by = 0; by < t.Height; by++)
            for (int bx = 0; bx < t.Width; bx++)
            {
                int at = (t.Y + by) * _blocksX + t.X + bx, s = _strategies[at];
                if ((s & 1) == 0) continue;
                int sw = JxlStrategy.BlocksX(s >> 1), sh = JxlStrategy.BlocksY(s >> 1);
                float bias = 0.0625f / _field[at], integral = 0;
                for (int y = by * 2; y < (by + sh) * 2; y++) foreach (float v in aligned.Slice(y * 17 + bx * 2, sw * 2)) integral += v * v;
                integral = MathF.Sqrt(integral / (4 * sw * sh));
                for (int iy = 0; iy < sh; iy++)
                    for (int ix = 0; ix < sw; ix++)
                    {
                        ReadOnlySpan<float> a = aligned[((by + iy) * 34 + (bx + ix) * 2)..], b = between[((by + iy) * 34 + (bx + ix) * 2)..];
                        float middle = b[18], min = Math.Min(Math.Min(Math.Min(a[0], a[1]), Math.Min(a[17], a[18])), middle);
                        float around = Math.Min(Math.Min(Math.Min(b[0], b[1]), Math.Min(b[2], b[17])), Math.Min(Math.Min(b[18], b[19]), Math.Min(Math.Min(b[34], b[35]), b[36])));
                        float least = Math.Min(min, around);
                        min = min * 0.125f + 0.625f * least + 0.125f * Math.Min(1.5f * least, middle) + 0.125f * around;
                        float delta = (integral + (3.2f + 0.05f) * bias) / (min + bias), smooth = 0.20f * (a[0] + a[1] + a[17] + a[18] + min);
                        _sharpness[at + iy * _blocksX + ix] = delta > 3.2f || smooth < 0.085f * bias ? (byte)4 : (byte)0;
                    }
            }

        static float Sum4(ReadOnlySpan<float> v)
            => Vector128.Sum(Vector128.Create(v) + Vector128.Create(v[Stride..]) + (Vector128.Create(v[(2 * Stride)..]) + Vector128.Create(v[(3 * Stride)..])));
    }

    /// <summary>For <paramref name="count"/> pixels of row y from x0, which may lie outside.</summary>
    private void SquaredLaplacian(int y, int x0, int count, Span<float> output, int width, int height)
    {
        int first = Math.Max(0, -x0), end = Math.Min(count, width - x0);
        output[..count].Clear();
        for (int c = 0; c < 3; c++)
        {
            float weight = c == 2 ? 0.287f : 4.35f;
            ReadOnlySpan<float> row = _planes[c].Row(y), above = _planes[c].Row(Math.Max(0, y - 1)), below = _planes[c].Row(Math.Min(height - 1, y + 1));
            int x = first;
            if (x0 + x == 0) Single(x++, row, above, below, output);
            Vector512<float> middle = Vector512.Create(weight), side = Vector512.Create(-0.125f * weight);
            for (; x + 16 <= end && x0 + x + 17 <= width; x += 16)
            {
                int at = x0 + x - 1;
                ReadOnlySpan<float> r = row[at..], a = above[at..], b = below[at..];
                Vector512<float> sum = Vector512.Create(r) + Vector512.Create(r[2..]) + (Vector512.Create(a) + Vector512.Create(a[1..]) + Vector512.Create(a[2..]))
                    + (Vector512.Create(b) + Vector512.Create(b[1..]) + Vector512.Create(b[2..]));
                Vector512<float> v = Fma(side, sum, middle * Vector512.Create(r[1..]));
                Fma(v, v, Vector512.Create<float>(output[x..])).CopyTo(output[x..]);
            }
            for (; x < end; x++) Single(x, row, above, below, output);

            void Single(int x, ReadOnlySpan<float> row, ReadOnlySpan<float> above, ReadOnlySpan<float> below, Span<float> output)
            {
                int at = x0 + x, left = Math.Max(0, at - 1), right = Math.Min(width - 1, at + 1);
                float v = weight * (row[at] - 0.125f * (row[left] + row[right] + above[left] + above[at] + above[right] + below[left] + below[at] + below[right]));
                output[x] += v * v;
            }
        }
    }
}
