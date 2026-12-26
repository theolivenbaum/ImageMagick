using System.Buffers.Binary;

namespace MagickSharp.Operators.Drawing;

/// <summary>
/// Reads from the glyf table what a traced outline no longer shows: which points are on the curve, and whether the glyph
/// says that its contours overlap. Malformed glyphs give up with null, and the caller estimates instead.
/// </summary>
internal sealed class GlyphFlags(ReadOnlyMemory<byte> glyf, ReadOnlyMemory<byte> loca, bool longOffsets)
{
    private const int MaxDepth = 8, MaxPoints = 65535;

    /// <summary>On-curve flags of each contour, composite glyphs flattened.</summary>
    public List<bool[]>? Contours(int glyph, out bool overlap)
    {
        overlap = false;
        List<bool[]> contours = [];
        int budget = MaxPoints;
        return Read(glyph, 0, contours, ref budget, ref overlap) ? contours : null;
    }

    private ReadOnlySpan<byte> Data(int glyph)
    {
        ReadOnlySpan<byte> l = loca.Span;
        int size = longOffsets ? 4 : 2;
        if ((glyph + 2L) * size > l.Length) return default;
        l = l.Slice(glyph * size, 2 * size);
        (long a, long b) = longOffsets
            ? (BinaryPrimitives.ReadUInt32BigEndian(l), BinaryPrimitives.ReadUInt32BigEndian(l[4..]))
            : (BinaryPrimitives.ReadUInt16BigEndian(l) * 2L, BinaryPrimitives.ReadUInt16BigEndian(l[2..]) * 2L);
        return b <= a || b > glyf.Length ? default : glyf.Span[(int)a..(int)b];
    }

    private bool Read(int glyph, int depth, List<bool[]> contours, ref int budget, ref bool overlap)
    {
        ReadOnlySpan<byte> d = Data(glyph);
        if (d.Length < 10) return d.IsEmpty;
        int count = BinaryPrimitives.ReadInt16BigEndian(d);
        d = d[10..];
        if (count < 0) return depth < MaxDepth && ReadComposite(d, depth, contours, ref budget, ref overlap);
        if (count == 0) return true;
        if (d.Length < count * 2 + 2) return false;
        ReadOnlySpan<byte> ends = d[..(count * 2)];
        int points = BinaryPrimitives.ReadUInt16BigEndian(ends[^2..]) + 1;
        budget -= points;
        int skip = count * 2 + 2 + BinaryPrimitives.ReadUInt16BigEndian(d[(count * 2)..]);
        if (budget < 0 || skip >= d.Length) return false;
        d = d[skip..];
        if (depth == 0 && (d[0] & 0x40) != 0) overlap = true;
        int at = 0, repeat = 0, start = 0;
        byte flag = 0;
        for (int c = 0; c < count; c++)
        {
            int end = BinaryPrimitives.ReadUInt16BigEndian(ends[(c * 2)..]) + 1;
            if (end < start || end > points) return false;
            bool[] on = new bool[end - start];
            for (int i = 0; i < on.Length; i++)
            {
                if (repeat > 0) repeat--;
                else
                {
                    if (at >= d.Length) return false;
                    flag = d[at++];
                    if ((flag & 8) != 0)
                    {
                        if (at >= d.Length) return false;
                        repeat = d[at++];
                    }
                }
                on[i] = (flag & 1) != 0;
            }
            contours.Add(on);
            start = end;
        }
        return true;
    }

    private bool ReadComposite(ReadOnlySpan<byte> d, int depth, List<bool[]> contours, ref int budget, ref bool overlap)
    {
        for (bool first = true; ; first = false)
        {
            if (d.Length < 4 || --budget < 0) return false;
            int flags = BinaryPrimitives.ReadUInt16BigEndian(d), component = BinaryPrimitives.ReadUInt16BigEndian(d[2..]);
            if (first && depth == 0 && (flags & 0x400) != 0) overlap = true;
            if (!Read(component, depth + 1, contours, ref budget, ref overlap)) return false;
            if ((flags & 0x20) == 0) return true;
            int size = 4 + ((flags & 1) != 0 ? 4 : 2) + ((flags & 8) != 0 ? 2 : (flags & 0x40) != 0 ? 4 : (flags & 0x80) != 0 ? 8 : 0);
            if (d.Length < size) return false;
            d = d[size..];
        }
    }
}
