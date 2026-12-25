// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Numerics;

namespace MagickSharp.Coders.JpegXl;

/// <summary>Replaces repeated tokens by copies (LZ77), if that saves enough.</summary>
internal static class JxlCopyFinder
{
    private const int WindowSize = 1 << 20;

    /// <summary>The cost of each token by its context, from the distributions without copies (SymbolCostEstimator).</summary>
    private sealed class Costs
    {
        private readonly int _stride;
        private readonly float[] _bits, _added;

        internal Costs(int contexts, JxlTokens[] streams)
        {
            JxlUintConfig config = new(4, 2, 0);
            JxlHistogram[] histograms = new JxlHistogram[contexts];
            for (int i = 0; i < contexts; i++) histograms[i] = new();
            foreach (JxlTokens s in streams)
            {
                foreach (JxlToken t in s.Span)
                {
                    config.Encode(t.Value, out uint token, out _, out _);
                    histograms[t.Context].Add(token);
                }
            }
            foreach (JxlHistogram h in histograms) _stride = Math.Max(_stride, h.Counts.Length);
            _bits = new float[contexts * _stride];
            _added = new float[contexts];
            for (int i = 0; i < contexts; i++)
            {
                JxlHistogram h = histograms[i];
                float inverse = 1f / (h.Total + 1e-8f), total = 0;
                for (int j = 0; j < h.Counts.Length; j++)
                {
                    int n = h.Counts[j];
                    float cost = n == 0 ? JxlHistograms.LogTableSize : n == h.Total ? 0 : -MathF.Log2(n * inverse);
                    _bits[i * _stride + j] = cost;
                    total += cost * n;
                }
                _added[i] = Math.Max(0, 6 - total * inverse);
            }
        }

        internal float Added(int context) => _added[context];

        internal void Sum(ReadOnlySpan<JxlToken> tokens, Span<double> sums)
        {
            JxlUintConfig config = new(4, 2, 0);
            sums[0] = 0;
            for (int i = 0; i < tokens.Length; i++)
            {
                config.Encode(tokens[i].Value, out uint token, out int bits, out _);
                sums[i + 1] = sums[i] + _bits[tokens[i].Context * _stride + (int)token] + bits;
            }
        }
    }

    /// <summary>Returns whether the streams now have copies. Distances use the context after the others.</summary>
    internal static bool Apply(JxlEntropyOptions options, int contexts, JxlTokens[] streams, int minSymbol, int minLength)
    {
        Costs costs = new(contexts, streams);
        long total = 0;
        double saved = 0;
        JxlTokens[] output = new JxlTokens[streams.Length];
        for (int i = 0; i < streams.Length; i++)
        {
            output[i] = new();
            JxlTokens s = streams[i];
            total += s.Count;
            if (s.Count == 0) continue;
            double[] sums = new double[s.Count + 1];
            costs.Sum(s.Span, sums);
            int width = options.Widths.Length > i ? options.Widths[i] : 0;
            saved += options.Copies == JxlCopies.Runs ? Runs(s.Span, output[i], sums, contexts, width, minLength) : Matches(s.Span, output[i], sums, costs, contexts, width, minLength);
        }
        bool use = saved > total * 0.2 + 16;
        for (int i = 0; i < streams.Length; i++)
        {
            if (use) (streams[i].Items, output[i].Items, streams[i].Count, output[i].Count) = (output[i].Items, streams[i].Items, output[i].Count, streams[i].Count);
            output[i].Dispose();
        }
        return use;
    }

    /// <summary>ApplyLZ77_RLE().</summary>
    private static double Runs(ReadOnlySpan<JxlToken> input, JxlTokens output, ReadOnlySpan<double> sums, int distanceContext, int width, int minLength)
    {
        double saved = 0;
        output.Reserve(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            int n = 0;
            if (i > 0) while (i + n < input.Length && input[i + n].Value == input[i - 1].Value) n++;
            if (n == 0)
            {
                output.Add(input[i]);
                continue;
            }
            double cost = sums[i + n] - sums[i];
            int copyCost = n >= minLength ? JxlBitWriter.CeilLog2(n - minLength + 1) + 1 : 0;
            if (n < minLength || cost <= copyCost)
            {
                for (int j = 0; j < n; j++) output.Add(input[i + j]);
            }
            else
            {
                output.Add(new(input[i].Context, (uint)(n - minLength), true));
                output.Add(distanceContext, width != 0 ? 1u : 0u);
                saved += cost - copyCost;
            }
            i += n - 1;
        }
        return saved;
    }

    private static ReadOnlySpan<float> LengthCosts =>
    [
        2.797667318563126f, 3.213177690381199f, 2.5706009246743737f, 2.408392498667534f, 2.829649191872326f, 3.3923087753324577f, 4.029267451554331f,
        4.415576699706408f, 4.509357574741465f, 9.21481543803004f, 10.020590190114898f, 11.858671627804766f, 12.45853300490526f, 11.713105831990857f,
        12.561996324849314f, 13.775477692278367f, 13.174027068768641f,
    ];

    private static float LengthCost(int length)
    {
        new JxlUintConfig(1, 0, 0).Encode((uint)length, out uint token, out int bits, out _);
        return LengthCosts[(int)Math.Min(token, (uint)LengthCosts.Length - 1)] + bits;
    }

    /// <summary>Roughly what the table of libjxl says: near and special distances are cheaper.</summary>
    private static float DistanceCost(int symbol) => symbol < 128 ? 7 + BitOperations.Log2((uint)symbol + 1) * 0.55f : BitOperations.Log2((uint)symbol) + 3.5f;

    /// <summary>ApplyLZ77_LZ77(): greedy, with one token of delay.</summary>
    private static double Matches(ReadOnlySpan<JxlToken> input, JxlTokens output, ReadOnlySpan<double> sums, Costs costs, int distanceContext, int width, int minLength)
    {
        const int LazyLimit = 256;
        Chains chains = new(input, width, minLength);
        double saved = 0;
        output.Reserve(input.Length);
        int updated = 0;
        for (int i = 0; i < input.Length; i++)
        {
            for (; updated < i; updated++) chains.Insert(updated);
            (int length, int symbol) = chains.Find(i);
            if (length >= minLength && length < LazyLimit && i + 1 < input.Length)
            {
                chains.Insert(updated++);
                (int length2, int symbol2) = chains.Find(i + 1);
                if (length2 > length)
                {
                    output.Add(input[i++]);
                    (length, symbol) = (length2, symbol2);
                }
            }
            if (length < minLength)
            {
                output.Add(input[i]);
                continue;
            }
            double cost = sums[i + length] - sums[i];
            double copyCost = LengthCost(length - minLength) + DistanceCost(symbol) + costs.Added(input[i].Context);
            if (copyCost <= cost)
            {
                output.Add(new(input[i].Context, (uint)(length - minLength), true));
                output.Add(distanceContext, (uint)symbol);
                saved += cost - copyCost;
            }
            else for (int j = 0; j < length; j++) output.Add(input[i + j]);
            i += length - 1;
        }
        return saved;
    }

    /// <summary>Earlier positions with the same three numbers.</summary>
    private ref struct Chains
    {
        private const int HashBits = 16, MaxChain = 64;

        private readonly ReadOnlySpan<JxlToken> _tokens;
        private readonly int[] _head, _next;
        private readonly int _window, _minLength;
        private readonly Dictionary<int, int> _special = [];

        internal Chains(ReadOnlySpan<JxlToken> tokens, int width, int minLength)
        {
            _tokens = tokens;
            _minLength = minLength;
            _head = new int[1 << HashBits];
            _head.AsSpan().Fill(-1);
            _window = (int)Math.Min(BitOperations.RoundUpToPowerOf2((uint)Math.Max(tokens.Length, 1)), WindowSize);
            _next = new int[_window];
            if (width == 0) return;
            for (int i = 119; i >= 0; i--)
                _special[Math.Max(1, JxlSymbolReader.SpecialDistances[i * 2] + width * JxlSymbolReader.SpecialDistances[i * 2 + 1])] = i;
        }

        private readonly int Hash(int i)
            => (int)((_tokens[i].Value * 0x9E3779B1u ^ _tokens[i + 1].Value * 0x85EBCA77u ^ _tokens[i + 2].Value * 0xC2B2AE3Du) * 0x27D4EB2Fu >> 32 - HashBits);

        internal readonly void Insert(int i)
        {
            if (i + 2 >= _tokens.Length) return;
            ref int head = ref _head[Hash(i)];
            _next[i & _window - 1] = head;
            head = i;
        }

        internal readonly (int Length, int Symbol) Find(int i)
        {
            if (i + 2 >= _tokens.Length) return (0, 0);
            int best = 0, bestSymbol = int.MaxValue;
            int at = _head[Hash(i)];
            for (int n = 0; n < MaxChain && at >= 0 && i - at < _window; n++)
            {
                // The candidate must differ from the best where that ends, unless it is nearer in a special place.
                int length = 0;
                while (i + length < _tokens.Length && _tokens[at + length].Value == _tokens[i + length].Value) length++;
                if (length >= _minLength && length >= best)
                {
                    int distance = i - at, symbol = _special.TryGetValue(distance, out int s) ? s : distance - 1 + (_special.Count > 0 ? 120 : 0);
                    if (length > best || symbol < bestSymbol) (best, bestSymbol) = (length, symbol);
                    if (length > 4096) break;
                }
                int next = _next[at & _window - 1];
                if (next >= at) break;
                at = next;
            }
            return (best, bestSymbol);
        }
    }
}
