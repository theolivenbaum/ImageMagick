// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.JpegXl;

/// <summary>A number to be coded in a context, or the length of a copy.</summary>
internal readonly struct JxlToken(int context, uint value, bool isLength = false)
{
    private readonly int _context = isLength ? ~context : context;
    internal readonly uint Value = value;

    internal bool IsLength => _context < 0;
    internal int Context => _context < 0 ? ~_context : _context;
}

/// <summary>A growing list of tokens in pooled memory.</summary>
internal sealed class JxlTokens : IDisposable
{
    internal JxlToken[] Items = [];
    internal int Count;

    internal ReadOnlySpan<JxlToken> Span => Items.AsSpan(0, Count);

    public void Dispose()
    {
        if (Items.Length > 0) ArrayPool<JxlToken>.Shared.Return(Items);
        Items = [];
        Count = 0;
    }

    internal void Reserve(int more)
    {
        if (Items.Length - Count >= more) return;
        JxlToken[] next = ArrayPool<JxlToken>.Shared.Rent(Math.Max(checked(Count + more), Math.Min(Items.Length * 2, 1 << 28)));
        Span.CopyTo(next);
        if (Items.Length > 0) ArrayPool<JxlToken>.Shared.Return(Items);
        Items = next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(int context, uint value) => Add(new JxlToken(context, value));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Add(JxlToken token)
    {
        if (Count >= Items.Length) Reserve(256);
        Items[Count++] = token;
    }
}

internal enum JxlUintChoice { None, Raw, Fast, ContextMap, Best }
internal enum JxlCopies { None, Runs, Matches }

/// <summary>What to try when the entropy code is made (HistogramParams).</summary>
internal sealed record JxlEntropyOptions
{
    internal JxlClustering Clustering = JxlClustering.Best;
    internal JxlUintChoice Uints = JxlUintChoice.Best;
    internal JxlCopies Copies = JxlCopies.Runs;
    internal JxlHistogramSearch Search = JxlHistogramSearch.Precise;
    internal int MaxHistograms = int.MaxValue;
    /// <summary>Widths of the streams' images: copies from the rows above are cheaper with them.</summary>
    internal int[] Widths = [];
}

/// <summary>An entropy code for some streams of tokens (EntropyEncodingData), and what is needed to use it.</summary>
internal sealed class JxlEntropyCode : IDisposable
{
    private const int MaxClusters = 128, MinSymbol = 224, MinLength = 3, Size = JxlHistograms.TableSize;
    private static readonly JxlUintConfig DefaultConfig = new(4, 2, 0), LengthConfig = new(0, 0, 0);

    private struct Symbol
    {
        /// <summary>1 / frequency with 44 fraction bits; or the bits of a prefix code.</summary>
        internal ulong Reciprocal;
        /// <summary>The frequency; or the length of a prefix code.</summary>
        internal uint Frequency;
        internal int Start;
    }

    private byte[] _map = [];
    private JxlUintConfig[] _configs = [];
    private bool _prefix, _copies;
    private Symbol[] _symbols = [];
    private ushort[] _reverse = [];
    private int _stride;

    public void Dispose()
    {
        if (_symbols.Length > 0) ArrayPool<Symbol>.Shared.Return(_symbols);
        if (_reverse.Length > 0) ArrayPool<ushort>.Shared.Return(_reverse);
        (_symbols, _reverse) = ([], []);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Encode(in JxlUintConfig config, uint value, out int bitCount, out uint bits)
    {
        config.Encode(value, out uint token, out bitCount, out bits);
        return token;
    }

    /// <summary>
    /// BuildAndEncodeHistograms(): makes a code for the tokens, and stores it. The streams change when repetitions are found.
    /// Returns the approximate number of bits of code and tokens.
    /// </summary>
    internal static JxlEntropyCode Build(JxlEntropyOptions options, int contexts, JxlTokens[] streams, JxlBitWriter? w, out float cost)
    {
        JxlEntropyCode code = new();
        long before = w?.BitCount ?? 0;
        using JxlBitWriter scratch = new();
        if (w is null) (w, before) = (scratch, 0);
        code._copies = options.Copies != JxlCopies.None && JxlCopyFinder.Apply(options, contexts, streams, MinSymbol, MinLength);
        w.Write(code._copies);
        if (code._copies)
        {
            w.U32(MinSymbol, 224, 0, 512, 0, 4096, 0, 8, 15);
            w.U32(MinLength, 3, 0, 4, 0, 5, 2, 9, 8);
            Store(LengthConfig, 8, w);
            contexts++;
        }

        JxlUintConfig start = options.Uints switch { JxlUintChoice.ContextMap => new(2, 0, 1), JxlUintChoice.Raw => new(0, 0, 0), _ => DefaultConfig };
        JxlHistogram[] histograms = Count(contexts, streams, start, out long tokens);
        code._prefix = tokens < 100 || options.Clustering == JxlClustering.Fastest;
        if (!code._prefix)
        {
            bool single = true;
            foreach (JxlHistogram h in histograms) single &= h.UpdateEntropy() < 1e-5f;
            code._prefix = single;
        }

        code._map = new byte[contexts];
        List<JxlHistogram> clusters;
        if (contexts > 1)
        {
            clusters = JxlHistogram.Cluster(histograms, options.Clustering, Math.Min(MaxClusters, options.MaxHistograms), code._map);
            StoreContextMap(code._map, clusters.Count, w);
        }
        else clusters = [.. histograms];
        code.ChooseConfigs(options.Uints, start, streams, clusters);

        int max = 1;
        foreach (JxlHistogram h in clusters) max = Math.Max(max, h.AlphabetSize);
        w.Write(code._prefix);
        int log = JxlHistograms.MaxPrefixBits;
        if (!code._prefix)
        {
            log = Math.Max(5, JxlBitWriter.CeilLog2(max));
            foreach (JxlUintConfig c in code._configs) log = Math.Max(log, c.SplitExponent);
            if (log > 8) throw new MagickException("JPEG XL: the alphabet is too large");
            w.Write(2, (uint)(log - 5));
        }
        foreach (JxlUintConfig c in code._configs) Store(c, log, w);
        code._stride = max;
        code._symbols = ArrayPool<Symbol>.Shared.Rent(max * clusters.Count);
        cost = code._prefix ? code.StorePrefixCodes(clusters, w) : code.StoreAns(clusters, log, options.Search, w);
        cost += w.BitCount - before;
        return code;
    }

    private static JxlHistogram[] Count(int contexts, JxlTokens[] streams, JxlUintConfig config, out long total)
    {
        JxlHistogram[] histograms = new JxlHistogram[contexts];
        for (int i = 0; i < contexts; i++) histograms[i] = new();
        total = 0;
        foreach (JxlTokens s in streams)
        {
            total += s.Count;
            foreach (JxlToken t in s.Span)
            {
                uint token = t.IsLength ? MinSymbol + Encode(LengthConfig, t.Value, out _, out _) : Encode(config, t.Value, out _, out _);
                histograms[t.Context].Add(token);
            }
        }
        return histograms;
    }

    private static void Store(JxlUintConfig c, int logAlphabetSize, JxlBitWriter w)
    {
        w.Write(JxlBitWriter.CeilLog2(logAlphabetSize + 1), c.SplitExponent);
        if (c.SplitExponent == logAlphabetSize) return;
        w.Write(JxlBitWriter.CeilLog2(c.SplitExponent + 1), c.Msb);
        w.Write(JxlBitWriter.CeilLog2(c.SplitExponent - c.Msb + 1), c.Lsb);
    }

    // ---- Splitting numbers ----

    private static readonly JxlUintConfig[] FastConfigs = [new(4, 2, 0), new(4, 1, 2), new(0, 0, 0), new(2, 0, 1)];
    private static readonly JxlUintConfig[] AllConfigs =
    [
        new(4, 2, 0), new(4, 1, 0), new(4, 2, 1), new(4, 2, 2), new(4, 1, 2), new(5, 2, 0), new(5, 1, 0), new(5, 2, 1), new(5, 2, 2), new(5, 1, 2),
        new(3, 2, 0), new(3, 1, 0), new(3, 2, 1), new(3, 1, 2), new(4, 1, 3), new(5, 1, 4), new(5, 2, 3), new(6, 1, 5), new(6, 2, 4), new(6, 0, 0),
        new(0, 0, 0), new(2, 0, 1), new(7, 0, 0), new(8, 0, 0),
    ];

    /// <summary>ChooseUintConfigs(): the cheapest way to split the numbers of each cluster.</summary>
    private void ChooseConfigs(JxlUintChoice choice, JxlUintConfig start, JxlTokens[] streams, List<JxlHistogram> clusters)
    {
        const int Direct = 1024;
        _configs = new JxlUintConfig[clusters.Count];
        _configs.AsSpan().Fill(start);
        if (choice is not (JxlUintChoice.Fast or JxlUintChoice.Best)) return;
        // How often each number occurs; large ones are looked at one by one.
        int[] counts = ArrayPool<int>.Shared.Rent(clusters.Count * Direct);
        counts.AsSpan(0, clusters.Count * Direct).Clear();
        List<(uint Value, int Cluster)> large = [];
        JxlHistogram[] lengths = new JxlHistogram[clusters.Count];
        for (int i = 0; i < lengths.Length; i++) lengths[i] = new();
        foreach (JxlTokens s in streams)
        {
            foreach (JxlToken t in s.Span)
            {
                int cluster = _map[t.Context];
                if (t.IsLength) lengths[cluster].Add(MinSymbol + Encode(LengthConfig, t.Value, out _, out _));
                else if (t.Value < Direct) counts[cluster * Direct + (int)t.Value]++;
                else large.Add((t.Value, cluster));
            }
        }
        float[] best = new float[clusters.Count];
        best.AsSpan().Fill(float.MaxValue);
        long[] extra = new long[clusters.Count];
        bool[] valid = new bool[clusters.Count];
        int limit = _prefix ? 1 << JxlHistograms.MaxPrefixBits : _copies ? MinSymbol : 256;
        JxlHistogram[] trial = new JxlHistogram[clusters.Count];
        for (int i = 0; i < trial.Length; i++) trial[i] = new();
        foreach (JxlUintConfig c in choice == JxlUintChoice.Fast ? FastConfigs : AllConfigs)
        {
            Fill(c, null);
            for (int i = 0; i < trial.Length; i++)
            {
                if (!valid[i]) continue;
                float cost = JxlAnsHistogram.PopulationCost(trial[i].Counts) + extra[i];
                cost += JxlBitWriter.CeilLog2(c.SplitExponent + 1) + JxlBitWriter.CeilLog2(c.SplitExponent - c.Msb + 1);
                if (cost < best[i]) (best[i], _configs[i]) = (cost, c);
            }
        }
        Fill(default, _configs);
        for (int i = 0; i < trial.Length; i++)
        {
            trial[i].Add(lengths[i]);
            clusters[i] = trial[i];
        }
        ArrayPool<int>.Shared.Return(counts);

        void Fill(JxlUintConfig one, JxlUintConfig[]? each)
        {
            for (int i = 0; i < trial.Length; i++)
            {
                trial[i].Clear();
                extra[i] = 0;
                valid[i] = true;
                JxlUintConfig c = each is null ? one : each[i];
                ReadOnlySpan<int> direct = counts.AsSpan(i * Direct, Direct);
                direct = direct[..(direct.LastIndexOfAnyExcept(0) + 1)];
                for (int v = 0; v < direct.Length; v++)
                {
                    if (direct[v] == 0) continue;
                    uint token = Encode(c, (uint)v, out int bits, out _);
                    if (token >= limit)
                    {
                        valid[i] = false;
                        break;
                    }
                    extra[i] += (long)bits * direct[v];
                    trial[i].Add(token, direct[v]);
                }
            }
            foreach ((uint value, int cluster) in large)
            {
                uint token = Encode(each is null ? one : each[cluster], value, out int bits, out _);
                if (token >= limit)
                {
                    valid[cluster] = false;
                    continue;
                }
                extra[cluster] += bits;
                trial[cluster].Add(token);
            }
        }
    }

    // ---- Context maps ----

    /// <summary>EncodeContextMap().</summary>
    internal static void StoreContextMap(ReadOnlySpan<byte> map, int count, JxlBitWriter w)
    {
        if (count == 1)
        {
            w.Write(3, 1);
            return;
        }
        Span<byte> order = stackalloc byte[256];
        for (int i = 0; i < 256; i++) order[i] = (byte)i;
        using JxlTokens plain = new(), moved = new();
        foreach (byte b in map)
        {
            plain.Add(0, b);
            int index = order.IndexOf(b);
            moved.Add(0, (uint)index);
            order[..index].CopyTo(order[1..]);
            order[0] = b;
        }
        JxlEntropyOptions options = new() { Uints = JxlUintChoice.ContextMap, Copies = map.Length > 2 ? JxlCopies.Runs : JxlCopies.None };
        using JxlBitWriter plainBits = new(), movedBits = new();
        long plainSize = Measure(plain, plainBits), movedSize = Measure(moved, movedBits);
        int bits = JxlBitWriter.CeilLog2(count);
        if (bits < 4 && (long)bits * map.Length <= Math.Min(plainSize, movedSize))
        {
            w.Write(1, 1);
            w.Write(2, (uint)bits);
            foreach (byte b in map) w.Write(bits, b);
            return;
        }
        w.Write(1, 0);
        w.Write(movedSize < plainSize);
        w.Append(movedSize < plainSize ? movedBits : plainBits);

        long Measure(JxlTokens tokens, JxlBitWriter to)
        {
            JxlTokens[] streams = [tokens];
            using JxlEntropyCode code = Build(options, 1, streams, to, out _);
            code.Write(tokens.Span, to);
            return to.BitCount;
        }
    }

    // ---- Distributions ----

    private float StoreAns(List<JxlHistogram> clusters, int log, JxlHistogramSearch search, JxlBitWriter w)
    {
        _reverse = ArrayPool<ushort>.Shared.Rent(clusters.Count * Size);
        Span<int> counts = stackalloc int[256];
        Span<ulong> alias = stackalloc ulong[256];
        int logEntry = JxlHistograms.LogTableSize - log, mask = (1 << logEntry) - 1;
        float data = 0;
        for (int c = 0; c < clusters.Count; c++)
        {
            long before = w.BitCount;
            data += JxlAnsHistogram.Store(w, clusters[c].Counts, search, counts) - (w.BitCount - before);
            JxlHistograms.BuildAliasTable(counts[..(1 << log)], alias[..(1 << log)], log);
            Span<Symbol> symbols = _symbols.AsSpan(c * _stride, _stride);
            int start = 0;
            for (int s = 0; s < symbols.Length; s++)
            {
                uint f = (uint)counts[s];
                symbols[s] = new() { Frequency = f, Reciprocal = f == 0 ? 1 : ((1ul << 44) + f - 1) / f, Start = start };
                start += counts[s];
            }
            Span<ushort> reverse = _reverse.AsSpan(c * Size, Size);
            for (int i = 0; i < Size; i++)
            {
                ulong entry = alias[i >> logEntry];
                int pos = i & mask;
                bool right = pos >= (byte)entry;
                int symbol = right ? (byte)(entry >> 8) : i >> logEntry;
                int offset = right ? (ushort)(entry >> 32) + pos & Size - 1 : pos;
                reverse[symbols[symbol].Start + offset] = (ushort)i;
            }
        }
        return data;
    }

    private float StorePrefixCodes(List<JxlHistogram> clusters, JxlBitWriter w)
    {
        foreach (JxlHistogram h in clusters)
        {
            int n = h.AlphabetSize - 1;
            w.Write(n > 0);
            if (n == 0) continue;
            int bits = BitOperations.Log2((uint)n);
            w.Write(4, (uint)bits);
            w.Write(bits, (uint)(n - (1 << bits)));
        }
        float data = 0;
        for (int c = 0; c < clusters.Count; c++)
        {
            int size = clusters[c].AlphabetSize;
            Span<Symbol> symbols = _symbols.AsSpan(c * _stride, _stride);
            symbols.Clear();
            if (size <= 1) continue;
            byte[] depths = new byte[size];
            ushort[] codes = new ushort[size];
            JxlPrefixCode.Store(clusters[c].Counts.AsSpan(0, size), depths, codes, w);
            for (int s = 0; s < size; s++)
            {
                symbols[s] = new() { Frequency = depths[s], Reciprocal = codes[s] };
                data += (float)clusters[c].Counts[s] * depths[s];
            }
        }
        return data;
    }

    // ---- Tokens ----

    /// <summary>WriteTokens(): writes one stream with this code.</summary>
    internal void Write(ReadOnlySpan<JxlToken> tokens, JxlBitWriter w)
    {
        ReadOnlySpan<byte> map = _map;
        ReadOnlySpan<JxlUintConfig> configs = _configs;
        ReadOnlySpan<Symbol> symbols = _symbols;
        int stride = _stride;
        if (_prefix)
        {
            foreach (JxlToken t in tokens)
            {
                int cluster = map[t.Context];
                uint token = t.IsLength ? MinSymbol + Encode(LengthConfig, t.Value, out int count, out uint bits) : Encode(configs[cluster], t.Value, out count, out bits);
                ref readonly Symbol s = ref symbols[cluster * stride + (int)token];
                w.Write((int)s.Frequency + count, s.Reciprocal | (ulong)bits << (int)s.Frequency);
            }
            return;
        }
        // The last token is coded first. The bits fill a buffer from its end; new ones go before those written so far.
        byte[] buffer = ArrayPool<byte>.Shared.Rent(CoderSupport.Size(tokens.Length * 6L + 16));
        Span<byte> data = buffer;
        ReadOnlySpan<ushort> reverse = _reverse;
        int at = data.Length;
        ulong pending = 0;
        int held = 0;
        uint state = JxlHistograms.Signature << 16;
        for (int i = tokens.Length - 1; i >= 0; i--)
        {
            JxlToken t = tokens[i];
            int cluster = map[t.Context];
            uint token = t.IsLength ? MinSymbol + Encode(LengthConfig, t.Value, out int count, out uint bits) : Encode(configs[cluster], t.Value, out count, out bits);
            ref readonly Symbol s = ref symbols[cluster * stride + (int)token];
            pending = pending << count | bits;
            held += count;
            if (held >= 32)
            {
                held -= 32;
                at -= 4;
                BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(at, 4), (uint)(pending >> held));
            }
            if (state >> 32 - JxlHistograms.LogTableSize >= s.Frequency)
            {
                pending = pending << 16 | state & 0xFFFF;
                state >>= 16;
                held += 16;
                if (held >= 32)
                {
                    held -= 32;
                    at -= 4;
                    BinaryPrimitives.WriteUInt32LittleEndian(data.Slice(at, 4), (uint)(pending >> held));
                }
            }
            uint v = (uint)(state * s.Reciprocal >> 44);
            state = (v << JxlHistograms.LogTableSize) + reverse[cluster * Size + s.Start + (int)(state - v * s.Frequency)];
        }
        w.Reserve(data.Length - at + 16);
        w.Write(32, state);
        w.Write(held, pending & (1ul << held) - 1);
        for (ReadOnlySpan<byte> rest = data[at..]; rest.Length >= 4; rest = rest[4..]) w.Write(32, BinaryPrimitives.ReadUInt32LittleEndian(rest));
        ArrayPool<byte>.Shared.Return(buffer);
    }
}
