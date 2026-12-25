// Quantisation of AV1 with rate and distortion. The search over levels follows libaom's txb_rdopt.c (BSD 2-Clause), see
// licenses/aom.txt.

using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MagickSharp.Coders.Av1;

/// <summary>Costs in the form that <see cref="Av1Quantizer"/> looks them up; shared by all threads.</summary>
internal sealed class Av1LevelCosts
{
    /// <summary>[size and plane][context * 4 + min(level, 3)], zero from 164 on.</summary>
    internal readonly ushort[][] Low = Tables(10, 256);
    /// <summary>[size and plane][context * 16 + min(level, 15)]: what is above 2, zero for less.</summary>
    internal readonly ushort[][] High = Tables(8, 21 * 16);
    /// <summary>[size and plane][context * 4 + min(level, 3)] of the last coefficient.</summary>
    internal readonly ushort[][] Last = Tables(10, 16);
    /// <summary>[size and plane][one dimension][highest bit of the position]: position of the last coefficient.</summary>
    internal readonly ushort[][] End = Tables(10 * 2, 12);

    private static ushort[][] Tables(int count, int length)
    {
        var t = new ushort[count][];
        for (int i = 0; i < count; i++) t[i] = new ushort[length];
        return t;
    }

    internal void Update(Av1Costs costs)
    {
        ReadOnlySpan<ushort> of = costs.Of;
        for (int i = 0; i < 10; i++)
        {
            of.Slice(Av1Cdf.BaseToken + i * 164, 164).CopyTo(Low[i]);
            for (int c = 0; c < 4; c++)
                for (int l = 1; l < 4; l++) Last[i][c * 4 + l] = of[Av1Cdf.EobBaseToken + i * 16 + c * 4 + l - 1];
        }
        for (int i = 0; i < 8; i++)
            for (int c = 0; c < 21; c++)
            {
                ReadOnlySpan<ushort> t = of.Slice(Av1Cdf.BrToken + i * 84 + c * 4, 4);
                for (int l = 3; l < 16; l++)
                {
                    int rest = l - 3, sum = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        int s = Math.Min(rest, 3);
                        sum += t[s];
                        rest -= s;
                        if (s < 3) break;
                    }
                    High[i][c * 16 + l] = (ushort)sum;
                }
            }
    }

    /// <summary>Cost of the number of coefficients, given as the position of the last one.</summary>
    internal static int Position(ReadOnlySpan<ushort> of, ReadOnlySpan<byte> t, int chroma, int oneD, int last)
    {
        int area = Math.Min((int)t[2], 3) + Math.Min((int)t[3], 3), bin = last == 0 ? 0 : BitOperations.Log2((uint)last) + 1;
        int cost = area switch
        {
            0 => of[Av1Cdf.EobBin16 + (chroma * 2 + oneD) * 8 + bin],
            1 => of[Av1Cdf.EobBin32 + (chroma * 2 + oneD) * 8 + bin],
            2 => of[Av1Cdf.EobBin64 + (chroma * 2 + oneD) * 8 + bin],
            3 => of[Av1Cdf.EobBin128 + (chroma * 2 + oneD) * 8 + bin],
            4 => of[Av1Cdf.EobBin256 + (chroma * 2 + oneD) * 16 + bin],
            5 => of[Av1Cdf.EobBin512 + chroma * 16 + bin],
            _ => of[Av1Cdf.EobBin1024 + chroma * 16 + bin],
        };
        if (bin < 2) return cost;
        return cost + of[Av1Cdf.EobHighBit + ((t[7] * 2 + chroma) * 11 + bin) * 2 + (last >> (bin - 2) & 1)] + (bin - 2) * Av1Costs.Bit;
    }
}

/// <summary>Turns coefficients into levels. Holds working memory: one per thread.</summary>
internal sealed class Av1Quantizer
{
    /// <summary>Extra positions after each column, so that neighbours can be looked up without checks.</summary>
    private const int Pad = 4;

    /// <summary>Order and contexts of the positions of a transform block for one class of transforms.</summary>
    internal sealed class Layout
    {
        /// <summary>Position by order, order by position, and places in the padded arrays by order.</summary>
        public ushort[] Scan = [], Order = [], Place = [];
        public int Stride, Length;
        /// <summary>By padded place: order (65535 for padding), context offsets of both kinds.</summary>
        public ushort[] PaddedOrder = [];
        public byte[] LowOffset = [], HighOffset = [];
        /// <summary>Distances of the neighbours that contexts come from; the first three count for both kinds.</summary>
        public int N0, N1, N2, N3, N4;
    }

    private static readonly Layout?[] s_layouts = new Layout[TxSize.Count * 3];

    internal static Layout For(int tx, int kind) => s_layouts[tx * 3 + kind] ??= Build(tx, kind);

    private static Layout Build(int tx, int kind)
    {
        int w = Math.Min(Av1Tables.TransformInfo[tx * 8] * 4, 32), h = Math.Min(Av1Tables.TransformInfo[tx * 8 + 1] * 4, 32), n = w * h;
        int logH = BitOperations.Log2((uint)h), stride = h + Pad;
        var l = new Layout
        {
            Stride = stride, Length = (w + Pad) * stride, Scan = new ushort[n], Order = new ushort[n], Place = new ushort[n],
            LowOffset = new byte[(w + Pad) * stride + 64], HighOffset = new byte[(w + Pad) * stride + 64], PaddedOrder = new ushort[(w + Pad) * stride + 64],
        };
        l.PaddedOrder.AsSpan().Fill(ushort.MaxValue);
        (l.N0, l.N1, l.N2, l.N3, l.N4) = kind switch
        {
            0 => (1, stride, stride + 1, 2, 2 * stride),
            1 => (1, stride, 2 * stride, 3 * stride, 4 * stride),
            _ => (stride, 1, 2, 3, 4),
        };
        int along = kind == 1 ? logH : BitOperations.Log2((uint)w);
        for (int i = 0; i < n; i++)
        {
            int rc, low, high;
            if (kind == 0)
            {
                rc = Av1Tables.Scans[tx][i];
                low = Av1Tables.LoOffsets[tx][rc];
                high = i == 0 ? 0 : (rc & ~(h + 1)) != 0 ? 14 : 7;
            }
            else
            {
                int a = i & ((1 << along) - 1), c = i >> along;
                rc = kind == 1 ? i : a << logH | c;
                low = 26 + (c > 1 ? 10 : c * 5);
                high = i == 0 ? 0 : c != 0 ? 14 : 7;
            }
            int place = (rc >> logH) * stride + (rc & (h - 1));
            (l.Scan[i], l.Order[rc], l.Place[i]) = ((ushort)rc, (ushort)i, (ushort)place);
            (l.PaddedOrder[place], l.LowOffset[place], l.HighOffset[place]) = ((ushort)i, (byte)low, (byte)high);
        }
        return l;
    }

    // Magnitudes with padding, up to 15.
    private readonly byte[] _padded = new byte[(32 + 2 * Pad) * (32 + Pad) + 96];
    /// <summary>Magnitudes by position.</summary>
    internal readonly ushort[] Levels = new ushort[1024 + 32];

    internal Av1Costs Costs { get; set; } = null!;
    internal Av1LevelCosts LevelCosts { get; set; } = null!;
    /// <summary>Steps for DC and AC as the standard defines them.</summary>
    internal int Dc { get; set; }
    internal int Ac { get; set; }
    /// <summary>Distortion that 1/256 bit is worth.</summary>
    internal float Lambda { get; set; }
    internal int BitDepth { get; set; }

    /// <summary>What coding a block brings: change of the squared error against coding nothing, and bits.</summary>
    internal struct Outcome
    {
        public int Count, Rate;
        public float Gain;
    }

    private static int Shift(int tx) => Math.Max(0, Av1Tables.TransformInfo[tx * 8 + 7] - 2);

    /// <summary>Quantises with a rounding offset; returns the number of coefficients up to the last one that is not zero.</summary>
    internal int Quantize(ReadOnlySpan<float> c, int tx, Layout l, float round, out float gain)
    {
        int n = l.Scan.Length;
        // Orthonormal coefficients are an eighth of the coded ones, which large transforms halve or quarter once more.
        float dcStep = Dc * 0.125f, acStep = Ac * 0.125f;
        Span<ushort> levels = Levels.AsSpan(0, n);
        ReadOnlySpan<ushort> order = l.Order.AsSpan(0, n);
        c = c[..n];
        Vector256<float> steps = Vector256.Create(acStep).WithElement(0, dcStep), inverse = Vector256.Create(1 / acStep).WithElement(0, 1 / dcStep);
        Vector256<float> rounding = Vector256.Create(round), sum = default;
        Vector128<ushort> last = default;
        for (int i = 0; i < n; i += 8)
        {
            Vector256<float> a = Vector256.Abs(Vector256.Create(c[i..]));
            Vector256<int> q = Vector256.Min(Vector256.ConvertToInt32(a * inverse + rounding), Vector256.Create(65535));
            Vector128<ushort> v = Vector128.Narrow(q.GetLower().AsUInt32(), q.GetUpper().AsUInt32());
            v.CopyTo(levels[i..]);
            if (v != Vector128<ushort>.Zero)
            {
                Vector256<float> r = Vector256.ConvertToSingle(q) * steps;
                sum += r * (r - a - a);
                last = Vector128.Max(last, Vector128.AndNot(Vector128.Create(order[i..]) + Vector128<ushort>.One, Vector128.Equals(v, Vector128<ushort>.Zero)));
            }
            if (i != 0) continue;
            steps = Vector256.Create(acStep);
            inverse = Vector256.Create(1 / acStep);
        }
        gain = Vector256.Sum(sum);
        last = Vector128.Max(last, Vector128.Shuffle(last, Vector128.Create((ushort)4, 5, 6, 7, 0, 1, 2, 3)));
        last = Vector128.Max(last, Vector128.Shuffle(last, Vector128.Create((ushort)2, 3, 0, 1, 2, 3, 0, 1)));
        return Math.Max(last[0], last[1]);
    }

    /// <summary>Spreads the levels to the padded array.</summary>
    private void Spread(Layout l, int columns, int h)
    {
        Span<byte> padded = _padded;
        padded[..(l.Length + 64)].Clear();
        ReadOnlySpan<ushort> levels = Levels;
        for (int x = 0; x < columns; x++)
        {
            ReadOnlySpan<ushort> s = levels.Slice(x * h, h);
            Span<byte> d = padded[(x * l.Stride)..];
            if (h == 4)
                BinaryPrimitives.WriteUInt32LittleEndian(d, Vector128.Narrow(Vector128.Min(Vector64.Create(s).ToVector128(), Vector128.Create((ushort)15)),
                    Vector128<ushort>.Zero).AsUInt32()[0]);
            else
                for (int y = 0; y < h; y += 8)
                    Vector128.Narrow(Vector128.Min(Vector128.Create(s[y..]), Vector128.Create((ushort)15)), Vector128<ushort>.Zero).GetLower().CopyTo(d[y..]);
        }
    }

    /// <summary>Rate of the levels in 1/256 bits, without the flag that there are any and the type of the transform.</summary>
    internal int Rate(int tx, Layout l, int kind, int chroma, int count, int dcSign, bool negative)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        int size = t[7], h = Math.Min(t[1] * 4, 32), n = l.Scan.Length, id = size * 2 + chroma, last = count - 1;
        ReadOnlySpan<ushort> of = Costs.Of, low = LevelCosts.Low[id], high = LevelCosts.High[Math.Min(size, 3) * 2 + chroma];
        int rate = Av1LevelCosts.Position(of, t, chroma, kind != 0 ? 1 : 0, last);
        int lastLevel = Levels[l.Scan[last]], end = last == 0 ? 0 : 1 + (last > n >> 3 ? 1 : 0) + (last > n >> 2 ? 1 : 0);
        rate += LevelCosts.Last[id][end * 4 + Math.Min(lastLevel, 3)];
        if (Levels[0] != 0) rate += of[Av1Cdf.DcSign + (chroma * 3 + dcSign) * 2 + (negative ? 1 : 0)] - Av1Costs.Bit;
        if (last == 0)
        {
            if (lastLevel > 2) rate += high[Math.Min(lastLevel, 15)];
            if (lastLevel > 14) rate += Av1Costs.Golomb(lastLevel);
            return rate + Av1Costs.Bit;
        }

        // The columns that matter: no coefficient beyond the last one's diagonal.
        int columns = n / h;
        Spread(l, columns, h);
        ReadOnlySpan<byte> m = _padded, lowOffset = l.LowOffset, highOffset = l.HighOffset;
        ReadOnlySpan<ushort> order = l.PaddedOrder;
        Vector256<byte> three = Vector256.Create((byte)3);
        Vector256<ushort> before = Vector256.Create((ushort)last);
        int coded = 1, length = columns * l.Stride;
        Span<byte> index = stackalloc byte[32], context = stackalloc byte[32];
        for (int i = 0; i < length; i += 32)
        {
            Vector256<byte> inside = Vector256.Narrow(Vector256.LessThan(Vector256.Create(order[i..]), before), Vector256.LessThan(Vector256.Create(order[(i + 16)..]), before));
            if (inside == Vector256<byte>.Zero) continue;
            Vector256<byte> v = Vector256.Create(m[i..]), v3 = Vector256.Min(v, three);
            Vector256<byte> n0 = Vector256.Create(m[(i + l.N0)..]), n1 = Vector256.Create(m[(i + l.N1)..]), n2 = Vector256.Create(m[(i + l.N2)..]);
            Vector256<byte> sum = Vector256.Min(n0, three) + Vector256.Min(n1, three) + Vector256.Min(n2, three)
                + Vector256.Min(Vector256.Create(m[(i + l.N3)..]), three) + Vector256.Min(Vector256.Create(m[(i + l.N4)..]), three);
            Vector256<byte> c = Vector256.Min(((sum + Vector256<byte>.One).AsUInt16() >>> 1).AsByte() & Vector256.Create((byte)0x7F), Vector256.Create((byte)4));
            if (i == 0 && kind == 0) c = c.WithElement(0, (byte)0);
            c += Vector256.Create(lowOffset[i..]);
            ((c + c + c + c + v3) | ~inside).CopyTo(index);
            // Unrolled: this is the inner loop of the whole encoder.
            for (int k = 0; k < 32; k += 8)
                rate += low[index[k]] + low[index[k + 1]] + low[index[k + 2]] + low[index[k + 3]] + low[index[k + 4]] + low[index[k + 5]]
                    + low[index[k + 6]] + low[index[k + 7]];
            Vector256<byte> some = inside & ~Vector256.Equals(v, Vector256<byte>.Zero);
            coded += BitOperations.PopCount(some.ExtractMostSignificantBits());
            uint large = (Vector256.GreaterThan(v, Vector256.Create((byte)2)) & Vector256.Narrow(Vector256.LessThanOrEqual(Vector256.Create(order[i..]), before),
                Vector256.LessThanOrEqual(Vector256.Create(order[(i + 16)..]), before))).ExtractMostSignificantBits();
            if (large == 0) continue;
            sum = n0 + n1 + n2;
            c = Vector256.Min(((sum + Vector256<byte>.One).AsUInt16() >>> 1).AsByte() & Vector256.Create((byte)0x7F), Vector256.Create((byte)6)) + Vector256.Create(highOffset[i..]);
            c.CopyTo(context);
            do
            {
                int k = BitOperations.TrailingZeroCount(large);
                large &= large - 1;
                int level = m[i + k];
                rate += high[context[k] * 16 + level];
                if (level == 15 && Levels[l.Scan[order[i + k]]] is var exact and > 14) rate += Av1Costs.Golomb(exact);
            }
            while (large != 0);
        }
        return rate + coded * Av1Costs.Bit;
    }

    /// <summary>
    /// Lowers levels where the bits saved are worth more than the error, and ends the block earlier if that pays. The levels
    /// must come from <see cref="Quantize"/> with rounding to the nearest. Returns the new number of coefficients.
    /// </summary>
    internal int Optimize(ReadOnlySpan<float> c, int tx, Layout l, int kind, int chroma, int count, int dcSign, out float gain, out int rate)
    {
        ReadOnlySpan<byte> t = Av1Tables.TransformInfo.Slice(tx * 8, 8);
        int size = t[7], n = l.Scan.Length, id = size * 2 + chroma;
        float dcStep = Dc * 0.125f, acStep = Ac * 0.125f, lambda = Lambda;
        ReadOnlySpan<ushort> of = Costs.Of, low = LevelCosts.Low[id], high = LevelCosts.High[Math.Min(size, 3) * 2 + chroma], end = LevelCosts.Last[id];
        ReadOnlySpan<ushort> scan = l.Scan.AsSpan(0, count), place = l.Place.AsSpan(0, count);
        ReadOnlySpan<byte> lowOffset = l.LowOffset, highOffset = l.HighOffset;
        Span<ushort> levels = Levels;
        Span<byte> m = _padded.AsSpan(0, l.Length + 64);
        m.Clear();
        int n0 = l.N0, n1 = l.N1, n2 = l.N2, n3 = l.N3, n4 = l.N4;

        // Cost relative to coding nothing at all: gain is the change of the error, never positive if it pays.
        float best = float.MaxValue, bestGain = 0;
        int bestRate = 0, newCount = 0;
        for (int i = count - 1; i >= 0; i--)
        {
            int rc = scan[i], at = place[i], level = levels[rc];
            if (level == 0 && newCount == 0) continue;
            int m0 = m[at + n0], m1 = m[at + n1], m2 = m[at + n2];
            int sum = Math.Min(m0, 3) + Math.Min(m1, 3) + Math.Min(m2, 3) + Math.Min((int)m[at + n3], 3) + Math.Min((int)m[at + n4], 3);
            int context = (i == 0 && kind == 0 ? 0 : Math.Min((sum + 1) >> 1, 4) + lowOffset[at]) * 4;
            if (level == 0)
            {
                int zero = low[context];
                bestRate += zero;
                best += zero * lambda;
                continue;
            }
            int highContext = (Math.Min((m0 + m1 + m2 + 1) >> 1, 6) + highOffset[at]) * 16;
            float a = Math.Abs(c[rc]), step = i == 0 && rc == 0 ? dcStep : acStep;
            int sign = rc != 0 ? Av1Costs.Bit : of[Av1Cdf.DcSign + (chroma * 3 + dcSign) * 2 + (c[0] < 0 ? 1 : 0)];
            float d0 = level * step, g0 = d0 * (d0 - a - a), d1 = (level - 1) * step, g1 = d1 * (d1 - a - a);
            int r0 = low[context + Math.Min(level, 3)] + high[highContext + Math.Min(level, 15)] + sign + (level > 14 ? Av1Costs.Golomb(level) : 0);
            int r1 = level == 1 ? low[context]
                : low[context + Math.Min(level - 1, 3)] + high[highContext + Math.Min(level - 1, 15)] + sign + (level > 15 ? Av1Costs.Golomb(level - 1) : 0);
            float j0 = g0 + r0 * lambda, j1 = g1 + r1 * lambda;
            float gainHere = g0, cost = j0;
            int chosen = level, rateHere = r0;
            if (j1 < j0) (gainHere, cost, chosen, rateHere) = (g1, j1, level - 1, r1);
            float total = newCount == 0 ? float.MaxValue : best + cost;

            // The same coefficient as the last one of the block.
            int endContext = (i == 0 ? 0 : 1 + (i > n >> 3 ? 1 : 0) + (i > n >> 2 ? 1 : 0)) * 4;
            int position = Av1LevelCosts.Position(of, t, chroma, kind != 0 ? 1 : 0, i);
            int highBase = highOffset[at] * 16;
            int e0 = position + end[endContext + Math.Min(level, 3)] + high[highBase + Math.Min(level, 15)] + sign + (level > 14 ? Av1Costs.Golomb(level) : 0);
            float k0 = g0 + e0 * lambda, k = k0, gk = g0;
            int lk = level, rk = e0;
            if (level > 1)
            {
                int e1 = position + end[endContext + Math.Min(level - 1, 3)] + high[highBase + Math.Min(level - 1, 15)] + sign
                    + (level > 15 ? Av1Costs.Golomb(level - 1) : 0);
                float k1 = g1 + e1 * lambda;
                if (k1 < k0) (k, gk, lk, rk) = (k1, g1, level - 1, e1);
            }
            if (k < total)
            {
                if (newCount != 0)
                    for (int j = i + 1; j < newCount; j++)
                    {
                        levels[scan[j]] = 0;
                        m[place[j]] = 0;
                    }
                newCount = i + 1;
                (best, bestGain, bestRate) = (k, gk, rk);
                chosen = lk;
            }
            else
            {
                best = total;
                bestGain += gainHere;
                bestRate += rateHere;
            }
            levels[rc] = (ushort)chosen;
            m[at] = (byte)Math.Min(chosen, 15);
        }
        (gain, rate) = (bestGain, bestRate);
        return newCount;
    }

    /// <summary>Appends the coefficients as a decoder computes them, position in the low 10 bits; returns their number.</summary>
    internal int Dequantize(ReadOnlySpan<float> c, int tx, Layout l, int count, Span<uint> d)
    {
        int shift = Shift(tx), most = (128 << BitDepth) - 1, n = 0;
        for (int i = 0; i < count; i++)
        {
            int rc = l.Scan[i], level = Levels[rc];
            if (level == 0) continue;
            int negative = c[rc] < 0 ? 1 : 0;
            int value = Math.Min((int)((long)level * (rc == 0 ? Dc : Ac) & 0xFFFFFF) >> shift, most + negative);
            d[n++] = (uint)((value ^ -negative) + negative) << 10 | (uint)rc;
        }
        return n;
    }
}
