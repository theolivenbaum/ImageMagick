using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;

namespace MagickSharp.Operators;

/// <summary>
/// MagickCore's pseudo-random generator (random.c): xoshiro256+ seeded with the SHA-256 digest of the -seed value. An
/// operator starts a generator of its own, so with a seed every run gives the original's sequence.
/// </summary>
internal sealed class FilterRandom
{
    private ulong _s0, _s1, _s2, _s3;

    private FilterRandom(ReadOnlySpan<byte> state)
    {
        _s0 = BinaryPrimitives.ReadUInt64LittleEndian(state);
        _s1 = BinaryPrimitives.ReadUInt64LittleEndian(state[8..]);
        _s2 = BinaryPrimitives.ReadUInt64LittleEndian(state[16..]);
        _s3 = BinaryPrimitives.ReadUInt64LittleEndian(state[24..]);
        if ((_s0 | _s1 | _s2 | _s3) == 0)
            (_s0, _s1, _s2, _s3) = (0x76e15d3efefdcbbf, 0xc5004e441c522fb3, 0x77710069854ee241, 0x39109bb02acbe635);
    }

    /// <summary>A generator for the -seed setting, or a randomly seeded one without it.</summary>
    public static FilterRandom FromSettings(MagickSettings settings) => FromSeed(settings.Option("seed"));

    public static FilterRandom FromSeed(string? seed)
    {
        Span<byte> state = stackalloc byte[32];
        if (seed is not null && ulong.TryParse(seed, NumberStyles.None, CultureInfo.InvariantCulture, out ulong key)
            && key != ulong.MaxValue)
        {
            Span<byte> bytes = stackalloc byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, key);
            SHA256.HashData(bytes, state);
        }
        else
        {
            RandomNumberGenerator.Fill(state);
        }
        return new FilterRandom(state);
    }

    /// <summary>
    /// Runs <paramref name="body"/> on ranges of rows, with generators that give a seeded run the same values whatever the
    /// number of threads. <paramref name="drawsPerRow"/> is the number of values a row takes, or -1 when that varies.
    /// </summary>
    public static void Rows(MagickSettings settings, int rows, long costPerRow, long drawsPerRow, Action<FilterRandom, int, int> body)
    {
        if (settings.Option("seed") is null)
        {
            RowParallel.ForRange(rows, costPerRow, (from, to) => body(FromSettings(settings), from, to));
            return;
        }
        FilterRandom random = FromSettings(settings);
        if (drawsPerRow < 0 || RowParallel.ThreadCount(rows, costPerRow) == 1)
        {
            body(random, 0, rows);
            return;
        }
        Blocks(random, rows, costPerRow, block => drawsPerRow * (Math.Min((block + 1) * BlockRows, rows) - block * BlockRows), body);
    }

    /// <summary>The same when rows take different numbers of values, which <paramref name="count"/> tells for a row.</summary>
    public static void Rows(MagickSettings settings, int rows, long costPerRow, Func<int, long> count, Action<FilterRandom, int, int> body)
    {
        if (settings.Option("seed") is null || RowParallel.ThreadCount(rows, costPerRow) == 1)
        {
            Rows(settings, rows, costPerRow, -1, body);
            return;
        }
        long[] draws = new long[(rows + BlockRows - 1) / BlockRows];
        RowParallel.For(draws.Length, costPerRow * BlockRows, b =>
        {
            for (int y = b * BlockRows; y < Math.Min((b + 1) * BlockRows, rows); y++) draws[b] += count(y);
        });
        Blocks(FromSettings(settings), rows, costPerRow, b => draws[b], body);
    }

    private const int BlockRows = 16;

    /// <summary>Runs the generator ahead to find its state at the start of each block of rows.</summary>
    private static void Blocks(FilterRandom random, int rows, long costPerRow, Func<int, long> draws, Action<FilterRandom, int, int> body)
    {
        FilterRandom[] states = new FilterRandom[(rows + BlockRows - 1) / BlockRows];
        for (int i = 0; i < states.Length; i++)
        {
            states[i] = random.Clone();
            if (i + 1 < states.Length) random.Skip(draws(i));
        }
        RowParallel.For(states.Length, costPerRow * BlockRows, i => body(states[i], i * BlockRows, Math.Min((i + 1) * BlockRows, rows)));
    }

    public FilterRandom Clone() => (FilterRandom)MemberwiseClone();

    /// <summary>GetPseudoRandomValue(): uniform in [0, 1).</summary>
    public double Next() => (Advance() >> 11) * (1.0 / (1UL << 53));

    /// <summary>Takes a value for each element.</summary>
    public void Next(Span<double> values)
    {
        ulong s0 = _s0, s1 = _s1, s2 = _s2, s3 = _s3;
        foreach (ref double v in values)
        {
            ulong shifted = s1 << 17, value = s0 + s3;
            s2 ^= s0;
            s3 ^= s1;
            s1 ^= s2;
            s0 ^= s3;
            s2 ^= shifted;
            s3 = ulong.RotateLeft(s3, 45);
            v = (value >> 11) * (1.0 / (1UL << 53));
        }
        (_s0, _s1, _s2, _s3) = (s0, s1, s2, s3);
    }

    /// <summary>Discards values.</summary>
    public void Skip(long count)
    {
        const int few = 4096;
        if (count < few)
        {
            for (; count > 0; count--) Advance();
            return;
        }
        // The state after 2^n steps is a linear function of its bits (over GF(2)).
        Vector256<ulong> state = Vector256.Create(_s0, _s1, _s2, _s3);
        for (int n = 0; count > 0; n++, count >>= 1) if ((count & 1) != 0) state = Apply(Steps(n), state);
        (_s0, _s1, _s2, _s3) = (state[0], state[1], state[2], state[3]);
    }

    /// <summary>For each power of two of steps, what each bit of the state becomes. Built on first use.</summary>
    private static readonly Vector256<ulong>[]?[] Powers = new Vector256<ulong>[63][];

    private static Vector256<ulong>[] Steps(int power)
    {
        if (Volatile.Read(ref Powers[power]) is { } known) return known;
        Vector256<ulong>[] columns = new Vector256<ulong>[256];
        if (power == 0)
        {
            FilterRandom one = new([1, .. new byte[31]]);
            for (int bit = 0; bit < columns.Length; bit++)
            {
                ulong value = 1UL << (bit & 63);
                (one._s0, one._s1, one._s2, one._s3) = (bit >> 6) switch { 0 => (value, 0UL, 0UL, 0UL), 1 => (0UL, value, 0UL, 0UL), 2 => (0UL, 0UL, value, 0UL), _ => (0UL, 0UL, 0UL, value) };
                one.Advance();
                columns[bit] = Vector256.Create(one._s0, one._s1, one._s2, one._s3);
            }
        }
        else
        {
            Vector256<ulong>[] half = Steps(power - 1);
            for (int bit = 0; bit < columns.Length; bit++) columns[bit] = Apply(half, half[bit]);
        }
        Volatile.Write(ref Powers[power], columns);
        return columns;
    }

    private static Vector256<ulong> Apply(Vector256<ulong>[] columns, Vector256<ulong> state)
    {
        Vector256<ulong> result = default;
        for (int word = 0; word < 4; word++)
            for (ulong bits = state[word]; bits != 0; bits &= bits - 1) result ^= columns[64 * word + BitOperations.TrailingZeroCount(bits)];
        return result;
    }

    private ulong Advance()
    {
        ulong shifted = _s1 << 17, value = _s0 + _s3;
        _s2 ^= _s0;
        _s3 ^= _s1;
        _s1 ^= _s2;
        _s0 ^= _s3;
        _s2 ^= shifted;
        _s3 = ulong.RotateLeft(_s3, 45);
        return value;
    }
}
