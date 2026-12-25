using System.Buffers;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>
/// Decisions of the coefficient coder, kept until the probabilities are known; port of enc/token_enc.c. A token holds the
/// bit in bit 15, and either a probability (bit 14 set) or the index of one.
/// </summary>
internal sealed class Vp8Tokens : IDisposable
{
    internal const int Fixed = 1 << 14;
    /// <summary>More tokens than a macroblock can have: 25 blocks of 16 coefficients.</summary>
    internal const int MaxPerMacroblock = 25 * 16 * 24;

    private ushort[] _tokens = ArrayPool<ushort>.Shared.Rent(1 << 16);
    private int _count;

    internal ReadOnlySpan<ushort> All => _tokens.AsSpan(0, _count);

    internal void Clear() => _count = 0;

    internal void EnsureMacroblock()
    {
        if (_count + MaxPerMacroblock <= _tokens.Length) return;
        ushort[] larger = ArrayPool<ushort>.Shared.Rent(checked(_tokens.Length * 2));
        _tokens.AsSpan(0, _count).CopyTo(larger);
        ArrayPool<ushort>.Shared.Return(_tokens);
        _tokens = larger;
    }

    public void Dispose()
    {
        ArrayPool<ushort>.Shared.Return(_tokens);
        _tokens = [];
    }

    /// <summary>Counts a bit: total in the upper half, ones in the lower half.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool Count(bool bit, ref uint s)
    {
        uint p = s;
        if (p >= 0xFFFE0000) p = ((p + 1) >> 1) & 0x7FFF7FFF;
        s = p + 0x10000 + (bit ? 1u : 0);
        return bit;
    }

    private ref struct Sink(Span<ushort> tokens, Span<uint> stats)
    {
        private readonly Span<ushort> _tokens = tokens;
        private readonly Span<uint> _stats = stats;
        internal int Length;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool Add(bool bit, int index, int stat)
        {
            _tokens[Length++] = (ushort)((bit ? 0x8000 : 0) | index);
            return Count(bit, ref _stats[stat]);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal bool AddFixed(bool bit, int probability)
        {
            _tokens[Length++] = (ushort)((bit ? 0x8000 : 0) | Fixed | probability);
            return bit;
        }
    }

    /// <summary>Records a block of zigzag ordered levels; true if any is set.</summary>
    internal bool Record(int type, int first, int context, ReadOnlySpan<short> levels, Span<uint> stats)
    {
        levels = levels[..16];
        int last = levels.LastIndexOfAnyExcept((short)0);
        Sink s = new(_tokens.AsSpan(_count), stats);
        ReadOnlySpan<byte> bands = Vp8Tables.BandOf;
        int types = type * (Vp8Tables.Bands * 33);
        int n = first, p = types + n * 33 + context * 11;
        bool any = s.Add(last >= 0, p, p);
        if (any)
            while (n < 16)
            {
                int c = levels[n++], v = Math.Abs(c);
                int next = types + bands[n] * 33;
                if (!s.Add(v != 0, p + 1, p + 1))
                {
                    p = next;
                    continue;
                }
                if (!s.Add(v > 1, p + 2, p + 2)) p = next + 11;
                else
                {
                    AddLevel(ref s, v, p);
                    p = next + 22;
                }
                s.AddFixed(c < 0, 128);
                if (n == 16 || !s.Add(n <= last, p, p)) break;
            }
        _count += s.Length;
        return any;
    }

    private static void AddLevel(ref Sink s, int v, int p)
    {
        if (!s.Add(v > 4, p + 3, p + 3))
        {
            if (s.Add(v != 2, p + 4, p + 4)) s.Add(v == 4, p + 5, p + 5);
            return;
        }
        if (!s.Add(v > 10, p + 6, p + 6))
        {
            if (!s.Add(v > 6, p + 7, p + 7)) s.AddFixed(v == 6, 159);
            else
            {
                s.AddFixed(v >= 9, 165);
                s.AddFixed((v & 1) == 0, 145);
            }
            return;
        }
        int rest = v - 3;
        int category = rest < 16 ? 0 : rest < 32 ? 1 : rest < 64 ? 2 : 3;
        s.Add(category >= 2, p + 8, p + 8);
        // The original counts both lower decisions in one place.
        s.Add((category & 1) != 0, p + (category >= 2 ? 10 : 9), p + 9);
        rest -= 8 << category;
        ReadOnlySpan<byte> table = category switch { 0 => Vp8Tables.Category3, 1 => Vp8Tables.Category4, 2 => Vp8Tables.Category5, _ => Vp8Tables.Category6 };
        for (int i = 0, mask = 1 << (table.Length - 1); mask != 0; i++, mask >>= 1) s.AddFixed((rest & mask) != 0, table[i]);
    }

    /// <summary>VP8RecordCoeffs: only counts.</summary>
    internal static bool Count(int type, int first, int context, ReadOnlySpan<short> levels, Span<uint> stats)
    {
        levels = levels[..16];
        int last = levels.LastIndexOfAnyExcept((short)0);
        ReadOnlySpan<byte> bands = Vp8Tables.BandOf;
        int types = type * (Vp8Tables.Bands * 33);
        int n = first, p = types + n * 33 + context * 11;
        if (last < 0)
        {
            Count(false, ref stats[p]);
            return false;
        }
        while (n <= last)
        {
            int v;
            Count(true, ref stats[p]);
            while ((v = levels[n++]) == 0)
            {
                Count(false, ref stats[p + 1]);
                p = types + bands[n] * 33;
            }
            Count(true, ref stats[p + 1]);
            if (!Count(v is not (1 or -1), ref stats[p + 2]))
            {
                p = types + bands[n] * 33 + 11;
                continue;
            }
            v = Math.Min(Math.Abs(v), Vp8Costs.MaxVariableLevel);
            int bits = Vp8EncoderTables.LevelCodes[v * 2 - 1], pattern = Vp8EncoderTables.LevelCodes[v * 2 - 2];
            for (int i = 0; (pattern >>= 1) != 0; i++)
                if ((pattern & 1) != 0) Count((bits & 2 << i) != 0, ref stats[p + 3 + i]);
            p = types + bands[n] * 33 + 22;
        }
        if (n < 16) Count(false, ref stats[p]);
        return true;
    }
}
