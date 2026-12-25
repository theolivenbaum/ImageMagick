using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MagickSharp.Coders.Hevc;

/// <summary>Writes residual_coding( ) (H.265 clause 7.3.8.11) of streams without range extensions or transform skip.</summary>
internal static class ResidualWriter
{
    /// <summary>Group of a last position (9.3.4.2.3 the other way round): prefix, and the first position of that prefix.</summary>
    private static ReadOnlySpan<byte> Prefix => [0, 1, 2, 3, 4, 4, 5, 5, 6, 6, 6, 6, 7, 7, 7, 7, 8, 8, 8, 8, 8, 8, 8, 8, 9, 9, 9, 9, 9, 9, 9, 9];
    private static ReadOnlySpan<byte> PrefixStart => [0, 1, 2, 3, 4, 6, 8, 12, 16, 24];

    public static int PrefixOf(int position) => Prefix[position];

    public static void Last<T>(ref T sink, Span<byte> contexts, int log2, int c, int scan, int x, int y) where T : struct, IBinSink
    {
        if (scan == 2) (x, y) = (y, x);
        int offset = c == 0 ? 3 * (log2 - 2) + (log2 - 1 >> 2) : 15, shift = c == 0 ? log2 + 1 >> 2 : log2 - 2, max = 2 * log2 - 1;
        int px = Prefix[x], py = Prefix[y];
        for (int i = 0; i < px; i++) sink.Bit(ref contexts[HevcTables.LastX + offset + (i >> shift)], 1);
        if (px < max) sink.Bit(ref contexts[HevcTables.LastX + offset + (px >> shift)], 0);
        for (int i = 0; i < py; i++) sink.Bit(ref contexts[HevcTables.LastY + offset + (i >> shift)], 1);
        if (py < max) sink.Bit(ref contexts[HevcTables.LastY + offset + (py >> shift)], 0);
        if (px > 3) sink.Bypass((uint)(x - PrefixStart[px]), (px >> 1) - 1);
        if (py > 3) sink.Bypass((uint)(y - PrefixStart[py]), (py >> 1) - 1);
    }

    /// <summary>coeff_abs_level_remaining (9.3.3.11).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Remaining<T>(ref T sink, int value, int rice) where T : struct, IBinSink
    {
        int prefix = value >> rice;
        if (prefix <= 3)
        {
            sink.Bypass((uint)(((1 << prefix) - 1 << 1 << rice) | value & (1 << rice) - 1), prefix + 1 + rice);
            return;
        }
        prefix = 3 + BitOperations.Log2((uint)(prefix - 2));
        int suffix = prefix - 3 + rice;
        sink.Bypass(((1u << prefix) - 1) << 1, prefix + 1);
        sink.Bypass((uint)(value - ((1 << prefix - 3) + 2 << rice)), suffix);
    }

    /// <summary>Number of bits of <see cref="Remaining"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int RemainingLength(int value, int rice)
    {
        int prefix = value >> rice;
        return prefix <= 3 ? prefix + 1 + rice : 2 * (3 + BitOperations.Log2((uint)(prefix - 2))) - 2 + rice;
    }

    /// <param name="levels">Raster order, not all zero.</param>
    /// <param name="hideSigns">Sign data hiding is on for this block.</param>
    public static void Write<T>(ref T sink, Span<byte> contexts, ReadOnlySpan<short> levels, int log2, int c, int scan, bool hideSigns) where T : struct, IBinSink
    {
        ReadOnlySpan<byte> blockScan = HevcTables.Scan(log2 - 2, scan), order = HevcTables.Scan(2, scan);
        int size = 1 << log2, blockMask = (1 << log2 - 2) - 1;
        Span<short> block = stackalloc short[16];
        Span<int> magnitudes = stackalloc int[16];
        Span<byte> coded = stackalloc byte[81];
        ReadOnlySpan<byte> contextMap = HevcTables.SigContext.AsSpan(scan * 80, 80);
        int sigBase = HevcTables.SigCoeff + (c == 0 ? 0 : 27), greater1Base = HevcTables.Greater1 + (c == 0 ? 0 : 16), greater1State = 1;
        bool started = false;

        for (int i = blockScan.Length - 1; i >= 0; i--)
        {
            int position = blockScan[i], blockX = position & blockMask, blockY = position >> log2 - 2, codedAt = blockY * 9 + blockX;
            uint mask = Load(levels, (blockY << 2 + log2) + (blockX << 2), size, order, block);
            if (!started && mask == 0) continue;
            int right = coded[codedAt + 1], below = coded[codedAt + 9], n = 15;
            bool infer = false;
            if (!started)
            {
                n = BitOperations.Log2(mask);
                int at = order[n];
                Last(ref sink, contexts, log2, c, scan, (blockX << 2) + (at & 3), (blockY << 2) + (at >> 2));
                n--;
            }
            else if (i > 0)
            {
                sink.Bit(ref contexts[HevcTables.CodedSubBlock + (c == 0 ? 0 : 2) + (right | below)], mask != 0 ? 1 : 0);
                if (mask == 0) continue;
                infer = true;
            }
            coded[codedAt] = 1;

            int offset = sigBase;
            ReadOnlySpan<byte> map;
            if (log2 == 2) map = contextMap[64..];
            else
            {
                map = contextMap.Slice((right + 2 * below) * 16, 16);
                if (c == 0) offset += (i > 0 ? 3 : 0) + (log2 == 3 ? scan == 0 ? 9 : 15 : 21);
                else offset += log2 == 3 ? 9 : 12;
            }
            for (; n > 0; n--) sink.Bit(ref contexts[offset + map[n]], (int)(mask >> n & 1));
            if (n == 0 && !(infer && mask == 1)) sink.Bit(ref contexts[i == 0 ? sigBase : offset + map[0]], (int)(mask & 1));
            if (mask == 0) { started = true; continue; }

            int set = (i == 0 || c > 0 ? 0 : 2) + (started && greater1State == 0 ? 1 : 0);
            started = true;
            greater1State = 1;
            int count = BitOperations.PopCount(mask), flagged = Math.Min(count, 8), firstGreater = -1, k = 0;
            uint signs = 0, rest = mask;
            while (rest != 0)
            {
                int at = BitOperations.Log2(rest);
                rest ^= 1u << at;
                int v = block[at];
                signs = signs << 1 | (uint)v >> 31;
                magnitudes[k++] = Math.Abs(v);
            }
            for (k = 0; k < flagged; k++)
            {
                int greater = magnitudes[k] > 1 ? 1 : 0;
                sink.Bit(ref contexts[greater1Base + set * 4 + greater1State], greater);
                if (greater != 0)
                {
                    greater1State = 0;
                    if (firstGreater < 0) firstGreater = k;
                }
                else if (greater1State is > 0 and < 3) greater1State++;
            }
            if (firstGreater >= 0) sink.Bit(ref contexts[HevcTables.Greater2 + (c == 0 ? 0 : 4) + set], magnitudes[firstGreater] > 2 ? 1 : 0);
            if (hideSigns && BitOperations.Log2(mask) - BitOperations.TrailingZeroCount(mask) > 3) sink.Bypass(signs >> 1, count - 1);
            else sink.Bypass(signs, count);
            int rice = 0;
            for (k = 0; k < count; k++)
            {
                int v = magnitudes[k], coveredTo = k >= 8 ? 1 : k == firstGreater ? 3 : 2;
                // Without a flag for "greater than 1" before it, the first greater one is k itself.
                if (v < coveredTo) continue;
                Remaining(ref sink, v - coveredTo, rice);
                if (v > 3 << rice) rice = Math.Min(rice + 1, 4);
            }
        }
    }

    /// <summary>Gathers a 4x4 block in scan order. Returns which entries are not 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Load(ReadOnlySpan<short> levels, int at, int size, ReadOnlySpan<byte> order, Span<short> block)
    {
        Vector256<short> raster;
        if (size == 4) raster = Vector256.Create(levels[..16]);
        else
        {
            // Rows of the pair of blocks that this one is in, of which it is the left or the right one.
            ReadOnlySpan<short> pair = levels.Slice(at & ~7, 3 * size + 8);
            Vector128<long> a = Vector128.Create(pair[..8]).AsInt64(), b = Vector128.Create(pair.Slice(size, 8)).AsInt64();
            Vector128<long> c = Vector128.Create(pair.Slice(2 * size, 8)).AsInt64(), d = Vector128.Create(pair.Slice(3 * size, 8)).AsInt64();
            raster = ((at & 4) == 0
                ? Vector256.Create(Vector128.Create(a.GetLower(), b.GetLower()), Vector128.Create(c.GetLower(), d.GetLower()))
                : Vector256.Create(Vector128.Create(a.GetUpper(), b.GetUpper()), Vector128.Create(c.GetUpper(), d.GetUpper()))).AsInt16();
        }
        if (raster == Vector256<short>.Zero) return 0;
        Vector256<short> scanned = Vector256.ShuffleNative(raster, Vector256.WidenLower(Vector128.Create(order[..16]).ToVector256()).AsInt16());
        scanned.CopyTo(block);
        return ~Vector256.Equals(scanned, Vector256<short>.Zero).ExtractMostSignificantBits() & 0xFFFF;
    }
}
