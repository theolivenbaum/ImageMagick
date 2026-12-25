using System.Numerics;
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Lossy;

/// <summary>Coefficient probabilities and the cost of coding with them, in 1/256 bits; from enc/cost_enc.c and enc/frame_enc.c.</summary>
internal sealed class Vp8Costs
{
    internal const int MaxVariableLevel = 67, MaxLevel = 2047;
    private const int Levels = MaxVariableLevel + 1;

    internal readonly byte[] Probabilities = Vp8Tables.DefaultCoefficients.ToArray();
    internal readonly uint[] Stats = new uint[4 * 8 * 3 * 11];
    /// <summary>[type][position][context][level], with the fixed cost included except in the last entry.</summary>
    private readonly ushort[] _levels = new ushort[4 * 17 * 3 * Levels];
    /// <summary>[type][position][context]: cost of ending, or going on, at a position.</summary>
    private readonly ushort[] _end = new ushort[4 * 17 * 3], _start = new ushort[4 * 17 * 3];
    private bool _dirty = true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Bit(bool bit, int probability) => Vp8EncoderTables.BitCosts[bit ? 255 - probability : probability];

    internal Vp8Costs() => UpdateEnds();

    private void UpdateEnds()
    {
        for (int type = 0; type < 4; type++)
            for (int n = 0; n < 17; n++)
                for (int context = 0; context < 3; context++)
                {
                    int p = Probabilities[((type * 8 + Vp8Tables.BandOf[n]) * 3 + context) * 11], at = (type * 17 + n) * 3 + context;
                    _end[at] = (ushort)Bit(false, p);
                    _start[at] = (ushort)Bit(true, p);
                }
    }

    /// <summary>VP8CalculateLevelCosts.</summary>
    internal void UpdateLevels()
    {
        if (!_dirty) return;
        Span<ushort> table = stackalloc ushort[Levels];
        for (int type = 0; type < 4; type++)
            for (int band = 0; band < 8; band++)
                for (int context = 0; context < 3; context++)
                {
                    ReadOnlySpan<byte> p = Probabilities.AsSpan(((type * 8 + band) * 3 + context) * 11, 11);
                    int start = context > 0 ? Bit(true, p[0]) : 0, set = Bit(true, p[1]) + start;
                    table[0] = (ushort)(Bit(false, p[1]) + start);
                    for (int v = 1; v < Levels; v++)
                    {
                        int cost = set, bits = Vp8EncoderTables.LevelCodes[v * 2 - 1], pattern = Vp8EncoderTables.LevelCodes[v * 2 - 2];
                        for (int i = 2; pattern != 0; i++, bits >>= 1, pattern >>= 1)
                            if ((pattern & 1) != 0) cost += Bit((bits & 1) != 0, p[i]);
                        table[v] = (ushort)(v < MaxVariableLevel ? cost + Vp8EncoderTables.LevelFixedCosts[v] : cost);
                    }
                    for (int n = 0; n < 16; n++)
                        if (Vp8Tables.BandOf[n] == band) table.CopyTo(_levels.AsSpan(((type * 17 + n) * 3 + context) * Levels));
                }
        _dirty = false;
    }

    /// <summary>FinalizeTokenProbas: takes new probabilities where they pay for themselves; returns the size of coding them.</summary>
    internal int Finish()
    {
        bool changed = false;
        int size = 0;
        for (int i = 0; i < Stats.Length; i++)
        {
            int ones = (int)(Stats[i] & 0xFFFF), total = (int)(Stats[i] >> 16);
            int update = Vp8Tables.UpdateCoefficients[i], old = Vp8Tables.DefaultCoefficients[i], renewed = ones != 0 ? 255 - ones * 255 / total : 255;
            int oldCost = Branch(ones, total, old) + Bit(false, update), newCost = Branch(ones, total, renewed) + Bit(true, update) + 8 * 256;
            bool take = oldCost > newCost;
            size += Bit(take, update);
            if (take)
            {
                changed |= renewed != old;
                size += 8 * 256;
            }
            Probabilities[i] = (byte)(take ? renewed : old);
        }
        // Falling back to the defaults does not mark the level costs as stale; the original has it that way.
        _dirty = changed;
        UpdateEnds();
        return size;

        static int Branch(int ones, int total, int p) => ones * Bit(true, p) + (total - ones) * Bit(false, p);
    }

    /// <summary>Offset of the level costs for a position and context.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int Row(int type, int n, int context) => ((type * 17 + n) * 3 + context) * Levels;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int Level(int row, int level) => level < MaxVariableLevel ? _levels[row + level] : _levels[row + MaxVariableLevel] + Vp8EncoderTables.LevelFixedCosts[level];

    internal int End(int type, int n, int context) => _end[(type * 17 + n) * 3 + context];
    internal int Start(int type, int n, int context) => _start[(type * 17 + n) * 3 + context];

    /// <summary>VP8GetResidualCost.</summary>
    /// <param name="type">Coefficient type.</param>
    /// <param name="first">First coded position.</param>
    /// <param name="context">Number of neighbours with coefficients.</param>
    /// <param name="levels">16 zigzag ordered levels.</param>
    /// <param name="set">Bit mask of the levels that are not zero.</param>
    internal int Residual(int type, int first, int context, ReadOnlySpan<short> levels, uint set)
    {
        int ends = (type * 17 + first) * 3 + context;
        if (set == 0) return _end[ends];
        levels = levels[..16];
        int cost = context == 0 ? _start[ends] : 0, last = BitOperations.Log2(set);
        ReadOnlySpan<ushort> table = _levels.AsSpan(type * (17 * 3 * Levels), 17 * 3 * Levels);
        int row = (first * 3 + context) * Levels, position = (first + 1) * 3 * Levels;
        for (int n = first; ; n++)
        {
            int v = Math.Abs((int)levels[n & 15]);
            cost += v < MaxVariableLevel ? table[row + v] : table[row + MaxVariableLevel] + Vp8EncoderTables.LevelFixedCosts[v];
            int next = Math.Min(v, 2);
            if (n >= last) return n < 15 ? cost + _end[(type * 17 + n + 1) * 3 + next] : cost;
            row = position + next * Levels;
            position += 3 * Levels;
        }
    }
}
