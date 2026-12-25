using System.Buffers.Binary;
using System.Globalization;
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
    public static FilterRandom FromSettings(MagickSettings settings)
    {
        Span<byte> state = stackalloc byte[32];
        if (settings.Option("seed") is { } seed && ulong.TryParse(seed, NumberStyles.None, CultureInfo.InvariantCulture, out ulong key)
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

    public FilterRandom Clone() => (FilterRandom)MemberwiseClone();

    /// <summary>GetPseudoRandomValue(): uniform in [0, 1).</summary>
    public double Next() => (Advance() >> 11) * (1.0 / (1UL << 53));

    /// <summary>Discards values.</summary>
    public void Skip(long count)
    {
        for (; count > 0; count--) Advance();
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
