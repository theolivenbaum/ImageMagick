using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>First look at the picture, which sorts the macroblocks into segments; port of enc/analysis_enc.c.</summary>
internal sealed partial class Vp8Encoder
{
    private void Analyze()
    {
        if (!_config.EmulateJpegSize && _segmentCount <= 1 && _config.Method > 1)
        {
            foreach (ref Macroblock mb in _macroblocks.AsSpan()) mb.Is16 = true;
            return;
        }
        int[] histogram = new int[256];
        long alpha = 0, uvAlpha = 0;
        RowParallel.ForRange(_mbHeight, _mbWidth * 2000L, (from, to) =>
        {
            Worker worker = _workers.TryTake(out Worker? w) ? w : new Worker();
            int[] own = new int[256];
            long sum = 0, uvSum = 0;
            for (int y = from; y < to; y++)
                for (int x = 0; x < _mbWidth; x++) AnalyzeMacroblock(worker, x, y, own, ref sum, ref uvSum);
            _workers.Add(worker);
            lock (histogram)
            {
                for (int i = 0; i < 256; i++) histogram[i] += own[i];
                alpha += sum;
                uvAlpha += uvSum;
            }
        });
        _alpha = (int)(alpha / _macroblocks.Length);
        _uvAlpha = (int)(uvAlpha / _macroblocks.Length);
        AssignSegments(histogram);
    }

    private void AnalyzeMacroblock(Worker w, int x, int y, int[] histogram, ref long alphaSum, ref long uvAlphaSum)
    {
        Import(w, x, y);
        // Here the neighbours come from the source.
        int stride = _picture.Stride, chromaStride = _picture.ChromaStride, at = y * 16 * stride + x * 16, chroma = y * 8 * chromaStride + x * 8;
        Span<byte> left = stackalloc byte[17], chromaLeft = stackalloc byte[18], top = stackalloc byte[16], chromaTop = stackalloc byte[16];
        left.Clear();
        chromaLeft.Clear();
        top.Clear();
        chromaTop.Clear();
        if (x > 0)
        {
            for (int i = y > 0 ? 0 : 1; i < 17; i++) left[i] = _picture.Y[at - 1 + (i - 1) * stride];
            for (int i = y > 0 ? 0 : 1; i < 9; i++)
            {
                chromaLeft[i] = _picture.U[chroma - 1 + (i - 1) * chromaStride];
                chromaLeft[9 + i] = _picture.V[chroma - 1 + (i - 1) * chromaStride];
            }
        }
        if (y > 0)
        {
            _picture.Y.AsSpan(at - stride, 16).CopyTo(top);
            _picture.U.AsSpan(chroma - chromaStride, 8).CopyTo(chromaTop);
            _picture.V.AsSpan(chroma - chromaStride, 8).CopyTo(chromaTop[8..]);
        }

        ref Macroblock mb = ref _macroblocks[y * _mbWidth + x];
        mb = new Macroblock { Is16 = true };
        int modes = ModeIndex(x, y), best = 0;
        if (_config.Method <= 1)
        {
            // Flat areas get one mode for the whole block.
            uint sum = 0, squares = 0;
            for (int b = 0; b < 16; b++)
            {
                uint mean = 0;
                for (int i = 0; i < 16; i++) mean += w.Input[(b >> 2) * 4 * Stride + (b & 3) * 4 + (i >> 2) * Stride + (i & 3)];
                sum += mean;
                squares += mean * mean;
            }
            mb.Is16 = (uint)(8 + (17 - 8) * (int)_config.Quality / 100) * squares < sum * sum;
            SetModes(modes, 0);
        }
        else
        {
            Vp8Blocks.PredictLuma16(w.Prediction, left, top, x > 0, y > 0);
            best = Complexity(w, 0, 0, 4);
            int other = Complexity(w, 0, 16, 4);
            SetModes(modes, other > best ? (byte)1 : (byte)0);
            best = Math.Max(best, other);
        }
        Vp8Blocks.PredictChroma(w.Prediction.AsSpan(ChromaPrediction), chromaLeft, chromaTop, x > 0, y > 0);
        int uv = Complexity(w, 16, ChromaPrediction, 2), uvOther = Complexity(w, 16, ChromaPrediction + 16, 2);
        mb.UvMode = uvOther < uv ? (byte)1 : (byte)0;
        uv = Math.Max(uv, uvOther);

        int alpha = Math.Clamp(255 - ((3 * best + uv + 2) >> 2), 0, 255);
        histogram[alpha]++;
        mb.Alpha = (byte)alpha;
        alphaSum += alpha;
        uvAlphaSum += uv;
    }

    /// <summary>GetAlpha of the histogram of transformed differences.</summary>
    private static int Complexity(Worker w, int input, int prediction, int blockRows)
    {
        Span<int> histogram = stackalloc int[32];
        histogram.Clear();
        Span<short> values = w.Coefficients.AsSpan(0, 64);
        for (int r = 0; r < blockRows; r++)
        {
            Vp8Rows c = Vp8Blocks.Forward(Vp8Rows.Load(w.Input, input + r * 4 * Stride), Vp8Rows.Load(w.Prediction, prediction + r * 4 * Stride));
            Vector256<short> max = Vector256.Create((short)31);
            new Vp8Rows(Vector256.Min(Vector256.Abs(c.R0) >> 3, max), Vector256.Min(Vector256.Abs(c.R1) >> 3, max),
                Vector256.Min(Vector256.Abs(c.R2) >> 3, max), Vector256.Min(Vector256.Abs(c.R3) >> 3, max)).Store(values);
            foreach (short v in values) histogram[v & 31]++;
        }
        int most = 0, last = 1;
        for (int i = 0; i < 32; i++)
        {
            if (histogram[i] == 0) continue;
            most = Math.Max(most, histogram[i]);
            last = i;
        }
        return most > 1 ? 2 * 255 * last / most : 0;
    }

    /// <summary>K-means over the histogram of complexities.</summary>
    private void AssignSegments(int[] histogram)
    {
        int count = _segmentCount;
        int[] centers = new int[4], map = new int[256];
        int min = Array.FindIndex(histogram, n => n != 0), max = Array.FindLastIndex(histogram, n => n != 0);
        for (int k = 0; k < count; k++) centers[k] = min + (2 * k + 1) * (max - min) / (2 * count);
        int average = 0;
        Span<int> weight = stackalloc int[4], sum = stackalloc int[4];
        for (int pass = 0; pass < 6; pass++)
        {
            weight.Clear();
            sum.Clear();
            for (int a = min, n = 0; a <= max; a++)
            {
                if (histogram[a] == 0) continue;
                while (n + 1 < count && Math.Abs(a - centers[n + 1]) < Math.Abs(a - centers[n])) n++;
                map[a] = n;
                sum[n] += a * histogram[a];
                weight[n] += histogram[a];
            }
            int displaced = 0, total = 0;
            average = 0;
            for (int n = 0; n < count; n++)
            {
                if (weight[n] == 0) continue;
                int center = (sum[n] + weight[n] / 2) / weight[n];
                displaced += Math.Abs(centers[n] - center);
                centers[n] = center;
                average += center * weight[n];
                total += weight[n];
            }
            average = (average + total / 2) / total;
            if (displaced < 5) break;
        }
        foreach (ref Macroblock mb in _macroblocks.AsSpan())
        {
            mb.Segment = (byte)map[mb.Alpha];
            mb.Alpha = (byte)centers[mb.Segment];
        }
        if (count > 1 && (_config.Preprocessing & 1) != 0) SmoothSegments();

        int low = centers[0], high = centers[0];
        for (int n = 1; n < count; n++) (low, high) = (Math.Min(low, centers[n]), Math.Max(high, centers[n]));
        if (high == low) high = low + 1;
        for (int n = 0; n < count; n++)
        {
            _segments[n].Alpha = Math.Clamp(255 * (centers[n] - average) / (high - low), -127, 127);
            _segments[n].Beta = Math.Clamp(255 * (centers[n] - low) / (high - low), 0, 255);
        }
    }

    /// <summary>Lets macroblocks follow the majority of their neighbours.</summary>
    private void SmoothSegments()
    {
        byte[] smooth = new byte[_macroblocks.Length];
        Span<int> counts = stackalloc int[4];
        for (int y = 1; y < _mbHeight - 1; y++)
            for (int x = 1; x < _mbWidth - 1; x++)
            {
                int at = y * _mbWidth + x;
                counts.Clear();
                for (int dy = -1; dy <= 1; dy++)
                    for (int dx = -1; dx <= 1; dx++)
                        if ((dx | dy) != 0) counts[_macroblocks[at + dy * _mbWidth + dx].Segment]++;
                smooth[at] = _macroblocks[at].Segment;
                for (int n = 0; n < 4; n++)
                    if (counts[n] >= 5)
                    {
                        smooth[at] = (byte)n;
                        break;
                    }
            }
        for (int y = 1; y < _mbHeight - 1; y++)
            for (int x = 1; x < _mbWidth - 1; x++) _macroblocks[y * _mbWidth + x].Segment = smooth[y * _mbWidth + x];
    }
}
