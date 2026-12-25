using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Lossy;

/// <summary>Entropy estimates of the VP8L encoder: port of the cost functions of enc/histogram_enc.c.</summary>
internal static class Vp8LEntropy
{
    private const int TableSize = 2048;
    private static readonly float[] Log2Table = CreateTable(false), XLog2Table = CreateTable(true);

    private static float[] CreateTable(bool scaled)
    {
        float[] t = new float[TableSize];
        for (int i = 1; i < t.Length; i++) t[i] = (float)(Math.Log2(i) * (scaled ? i : 1));
        return t;
    }

    internal static float Log2(uint v) => v < TableSize ? Log2Table[v] : MathF.Log2(v);

    /// <summary>v * log2(v), 0 for 0.</summary>
    internal static float XLog2(uint v) => v < TableSize ? XLog2Table[v] : v * MathF.Log2(v);

    /// <summary>v * log2(v) of integers converted to float, with an error below 3e-6 * v.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<float> XLog2(Vector512<float> v)
    {
        Vector512<int> bits = v.AsInt32();
        Vector512<float> exponent = Vector512.ConvertToSingle((bits >> 23) - Vector512.Create(127));
        Vector512<float> t = ((bits & Vector512.Create(0x7FFFFF)) | Vector512.Create(0x3F800000)).AsSingle() - Vector512<float>.One;
        Vector512<float> p = Vector512.FusedMultiplyAdd(Vector512.Create(-0.02579234754f), t, Vector512.Create(0.12147295604f));
        p = Vector512.FusedMultiplyAdd(p, t, Vector512.Create(-0.27734165472f));
        p = Vector512.FusedMultiplyAdd(p, t, Vector512.Create(0.45715812567f));
        p = Vector512.FusedMultiplyAdd(p, t, Vector512.Create(-0.71803359145f));
        p = Vector512.FusedMultiplyAdd(p, t, Vector512.Create(1.44253477965f));
        // Zero has exponent -127 and t = 0; the product with v removes it.
        return v * Vector512.FusedMultiplyAdd(p, t, exponent);
    }

    /// <summary>Sum of x*log2(x) over a histogram; the length is a multiple of 8.</summary>
    internal static float SumXLog2(ReadOnlySpan<uint> x)
    {
        Vector512<float> sum = default;
        int i = 0;
        for (; i <= x.Length - 16; i += 16) sum += XLog2(Vector512.ConvertToSingle(Vector512.Create(x.Slice(i, 16)).AsInt32()));
        if (i < x.Length) sum += XLog2(Vector512.ConvertToSingle(Vector256.Create(x.Slice(i, 8)).ToVector512().AsInt32()));
        return Vector512.Sum(sum);
    }

    /// <summary>Bits to code x, plus bits to code x + y, the measure that predictor and colour transforms minimise.</summary>
    internal static float CombinedShannon(ReadOnlySpan<uint> x, ReadOnlySpan<uint> y)
    {
        Vector512<float> sum = default;
        Vector512<uint> sumX = default, sumXY = default;
        for (int i = 0; i < 256; i += 16)
        {
            Vector512<uint> a = Vector512.Create(x.Slice(i, 16)), b = a + Vector512.Create(y.Slice(i, 16));
            sumX += a;
            sumXY += b;
            sum += XLog2(Vector512.ConvertToSingle(a.AsInt32())) + XLog2(Vector512.ConvertToSingle(b.AsInt32()));
        }
        return XLog2(Vector512.Sum(sumX)) + XLog2(Vector512.Sum(sumXY)) - Vector512.Sum(sum);
    }

    /// <summary>VP8LBitsEntropy.</summary>
    internal static float Entropy(ReadOnlySpan<uint> x)
    {
        uint sum = 0, max = 0;
        int used = 0;
        foreach (uint v in x)
        {
            sum += v;
            max = Math.Max(max, v);
            if (v != 0) used++;
        }
        return Refine(used, sum, max, XLog2(sum) - SumXLog2(x));
    }

    private static float Refine(int used, uint sum, uint max, float entropy)
    {
        if (used <= 1) return 0;
        if (used == 2) return 0.99f * sum + 0.01f * entropy;
        float mix = used == 3 ? 0.95f : used == 4 ? 0.7f : 0.627f;
        return Math.Max(entropy, mix * (2f * sum - max) + (1 - mix) * entropy);
    }

    private static float CodeLengthCost(int zeroRuns, int zerosInRuns, int zeros, int runs, int inRuns, int nonzero)
        => 19 * 3 - 9.1f + zeroRuns * 1.5625f + 0.234375f * zerosInRuns + runs * 2.578125f + 0.703125f * inRuns
            + 1.796875f * (zeros - zerosInRuns) + 3.28125f * (nonzero - inRuns);

    /// <summary>What <see cref="PopulationCost"/> gives for a histogram with one symbol at either end.</summary>
    internal static float TrivialCost(int length) => CodeLengthCost(1, length - 1, length - 1, 0, 0, 1);

    /// <summary>
    /// Bits for the symbols of x + y and for the code itself. y may be empty. The length is a multiple of 8, at most 1304.
    /// </summary>
    internal static float PopulationCost(ReadOnlySpan<uint> x, ReadOnlySpan<uint> y, out int symbol, out bool isUsed)
    {
        // Bit i of same: value i equals value i - 1; of nonzero: value i is not 0.
        Span<ulong> same = stackalloc ulong[22], nonzero = stackalloc ulong[22];
        int words = (x.Length + 63) >> 6;
        same[..(words + 1)].Clear();
        nonzero[..(words + 1)].Clear();
        Vector512<float> entropy = default;
        Vector512<uint> total = default, max = default;
        Vector512<uint> previous = Vector512.Create(~(x[0] + (y.IsEmpty ? 0 : y[0])));
        Vector512<uint> order = Vector512.Create(15u, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30);
        for (int i = 0; i < x.Length; i += 16)
        {
            Vector512<uint> v;
            ulong valid = 0xFFFF;
            if (i <= x.Length - 16)
            {
                v = Vector512.Create(x.Slice(i, 16));
                if (!y.IsEmpty) v += Vector512.Create(y.Slice(i, 16));
            }
            else
            {
                Vector256<uint> half = Vector256.Create(x.Slice(i, 8));
                if (!y.IsEmpty) half += Vector256.Create(y.Slice(i, 8));
                v = half.ToVector512();
                valid = 0xFF;
            }
            total += v;
            max = Vector512.Max(max, v);
            entropy += XLog2(Vector512.ConvertToSingle(v.AsInt32()));
            Vector512<uint> shifted = System.Runtime.Intrinsics.X86.Avx512F.IsSupported
                ? System.Runtime.Intrinsics.X86.Avx512F.PermuteVar16x32x2(previous, order, v)
                : Vector512.Shuffle(v, order - Vector512.Create(16u)).WithElement(0, previous.GetElement(15));
            same[i >> 6] |= (Vector512.Equals(v, shifted).ExtractMostSignificantBits() & valid) << (i & 63);
            nonzero[i >> 6] |= (~Vector512.Equals(v, Vector512<uint>.Zero).ExtractMostSignificantBits() & valid) << (i & 63);
            previous = v;
        }
        // A run of at least four equal values is coded by repeat codes.
        int used = 0, runs = 0, allRuns = 0, inRuns = 0, allInRuns = 0;
        ulong carry = 0;
        symbol = -1;
        for (int w = 0; w < words; w++)
        {
            ulong s = same[w], next = same[w + 1], n = nonzero[w];
            ulong window = (s >> 1 | next << 63) & (s >> 2 | next << 62) & (s >> 3 | next << 61);
            ulong starts = ~s & window;
            ulong members = window | window << 1 | window << 2 | window << 3 | carry;
            carry = window >> 63 | window >> 62 | window >> 61;
            allRuns += BitOperations.PopCount(starts);
            runs += BitOperations.PopCount(starts & n);
            allInRuns += BitOperations.PopCount(members);
            inRuns += BitOperations.PopCount(members & n);
            used += BitOperations.PopCount(n);
            if (n != 0) symbol = (w << 6) + 63 - BitOperations.LeadingZeroCount(n);
        }
        if (used != 1) symbol = -1;
        isUsed = used != 0;
        uint sum = Vector512.Sum(total);
        Span<uint> peaks = stackalloc uint[16];
        max.CopyTo(peaks);
        uint peak = 0;
        foreach (uint p in peaks) peak = Math.Max(peak, p);
        return Refine(used, sum, peak, XLog2(sum) - Vector512.Sum(entropy))
            + CodeLengthCost(allRuns - runs, allInRuns - inRuns, x.Length - used, runs, inRuns, used);
    }

    /// <summary>Extra bits of the length or distance prefix codes.</summary>
    internal static float ExtraCost(ReadOnlySpan<uint> x, ReadOnlySpan<uint> y)
    {
        ulong cost = 0;
        for (int i = 4; i < x.Length; i++) cost += (ulong)((i - 2) >> 1) * (x[i] + (y.IsEmpty ? 0 : y[i]));
        return cost;
    }
}

/// <summary>Symbol counts of one Huffman group: green with lengths and cache, red, blue, alpha, distance.</summary>
internal sealed class Vp8LHistogram : IDisposable
{
    internal const int Lengths = 256, Cache = 280, Distances = 40;

    internal readonly uint[] Counts;
    private readonly bool _rented;
    internal readonly int Offset, GreenSize;
    internal float Cost, GreenCost, RedCost, BlueCost;
    /// <summary>The colour when alpha, red and blue each have one symbol, else 0xFFFFFFFF.</summary>
    internal uint Trivial;
    /// <summary>Bit k: alphabet k has symbols.</summary>
    internal int Used;

    internal static int Size(int cacheBits) => GreenSizeFor(cacheBits) + 768 + Distances;
    /// <summary>280 or 280 + 2^bits, padded to a multiple of 8 so that vectors fit.</summary>
    private static int GreenSizeFor(int cacheBits) => cacheBits == 0 ? 280 : 280 + Math.Max(8, 1 << cacheBits);

    internal Vp8LHistogram(int cacheBits, uint[] counts, int offset)
    {
        (Counts, Offset, GreenSize) = (counts, offset, GreenSizeFor(cacheBits));
    }

    internal Vp8LHistogram(int cacheBits) : this(cacheBits, System.Buffers.ArrayPool<uint>.Shared.Rent(Size(cacheBits)), 0)
    {
        _rented = true;
        All.Clear();
    }

    public void Dispose()
    {
        if (_rented) System.Buffers.ArrayPool<uint>.Shared.Return(Counts);
    }

    internal Span<uint> All => Counts.AsSpan(Offset, GreenSize + 768 + Distances);

    /// <summary>One alphabet, in the order of the stream: green, red, blue, alpha, distance.</summary>
    internal Span<uint> Alphabet(int k) => k == 0 ? Counts.AsSpan(Offset, GreenSize)
        : Counts.AsSpan(Offset + GreenSize + 256 * (k - 1), k == 4 ? Distances : 256);

    internal void Clear()
    {
        All.Clear();
        (Cost, GreenCost, RedCost, BlueCost, Trivial, Used) = (0, 0, 0, 0, 0, 0);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void AddLiteral(uint argb)
    {
        Span<uint> h = All;
        h[(int)(argb >> 8 & 255)]++;
        h[GreenSize + (int)(argb >> 16 & 255)]++;
        h[GreenSize + 256 + (int)(argb & 255)]++;
        h[GreenSize + 512 + (int)(argb >> 24)]++;
    }

    internal void Add(ReadOnlySpan<Vp8LToken> tokens, int planeCodeWidth = 0)
    {
        foreach (ref readonly Vp8LToken t in tokens) Add(t, planeCodeWidth);
    }

    /// <summary>planeCodeWidth is not 0 when copies still hold pixel distances.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(in Vp8LToken t, int planeCodeWidth = 0)
    {
        if (t.IsLiteral) AddLiteral(t.Value);
        else if (t.IsCache) All[Cache + (int)t.Value]++;
        else
        {
            All[Lengths + Vp8LToken.PrefixCode(t.Length)]++;
            int distance = planeCodeWidth == 0 ? (int)t.Value : Vp8LToken.PlaneCode(planeCodeWidth, (int)t.Value);
            All[GreenSize + 768 + Vp8LToken.PrefixCode(distance)]++;
        }
    }

    internal void CopyFrom(Vp8LHistogram other)
    {
        other.All.CopyTo(All);
        (Cost, GreenCost, RedCost, BlueCost, Trivial, Used) = (other.Cost, other.GreenCost, other.RedCost, other.BlueCost, other.Trivial, other.Used);
    }

    internal void AddFrom(Vp8LHistogram other)
    {
        System.Numerics.Tensors.TensorPrimitives.Add(All, other.All, All);
        Used |= other.Used;
        if (Trivial != other.Trivial) Trivial = uint.MaxValue;
    }

    /// <summary>Sets the costs, returns the total.</summary>
    internal float Update()
    {
        ReadOnlySpan<uint> green = Alphabet(0), distance = Alphabet(4);
        GreenCost = Vp8LEntropy.PopulationCost(green, [], out _, out bool g) + Vp8LEntropy.ExtraCost(green.Slice(Lengths, 24), []);
        RedCost = Vp8LEntropy.PopulationCost(Alphabet(1), [], out int red, out bool r);
        BlueCost = Vp8LEntropy.PopulationCost(Alphabet(2), [], out int blue, out bool b);
        float alphaCost = Vp8LEntropy.PopulationCost(Alphabet(3), [], out int alpha, out bool a);
        float distanceCost = Vp8LEntropy.PopulationCost(distance, [], out _, out bool d) + Vp8LEntropy.ExtraCost(distance, []);
        Used = (g ? 1 : 0) | (r ? 2 : 0) | (b ? 4 : 0) | (a ? 8 : 0) | (d ? 16 : 0);
        Trivial = (red | blue | alpha) < 0 ? uint.MaxValue : (uint)(alpha << 24 | red << 16 | blue);
        return Cost = GreenCost + RedCost + BlueCost + alphaCost + distanceCost;
    }

    /// <summary>Cost of the sum of two histograms added to start; stops above the limit and returns false.</summary>
    internal static bool CombinedCost(Vp8LHistogram x, Vp8LHistogram y, float limit, ref float cost)
    {
        bool trivial = x.Trivial != uint.MaxValue && x.Trivial == y.Trivial
            && (x.Trivial >> 24) is 0 or 255 && (x.Trivial >> 16 & 255) is 0 or 255 && (x.Trivial & 255) is 0 or 255;
        // Green, red, blue, alpha, distance.
        for (int k = 0; k < 5; k++)
        {
            bool inX = (x.Used >> k & 1) != 0, inY = (y.Used >> k & 1) != 0;
            if (trivial && k is 1 or 2 or 3) cost += Vp8LEntropy.TrivialCost(256);
            else
            {
                ReadOnlySpan<uint> a = (inX || !inY ? x : y).Alphabet(k), b = inX && inY ? y.Alphabet(k) : [];
                cost += Vp8LEntropy.PopulationCost(a, b, out _, out _);
                if (k == 0) cost += Vp8LEntropy.ExtraCost(a.Slice(Lengths, 24), b.IsEmpty ? b : b.Slice(Lengths, 24));
                else if (k == 4) cost += Vp8LEntropy.ExtraCost(a, b);
            }
            if (cost > limit) return false;
        }
        return true;
    }
}
