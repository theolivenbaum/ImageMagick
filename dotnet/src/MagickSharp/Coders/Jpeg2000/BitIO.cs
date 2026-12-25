// Ported from OpenJPEG 2.5.0 (bio.c, tgt.c), BSD-2-Clause: licenses/openjpeg.txt.
using System.Runtime.CompilerServices;

namespace MagickSharp.Coders.Jpeg2000;

/// <summary>Reads packet headers: bits from the top, with a stuffed zero bit after each FF.</summary>
internal ref struct HeaderBitReader(ReadOnlySpan<byte> source)
{
    private readonly ReadOnlySpan<byte> _source = source;
    private uint _buffer;
    private int _count, _position;

    public readonly int BytesRead => _position;

    private bool ByteIn()
    {
        _buffer = _buffer << 8 & 0xFFFF;
        _count = _buffer == 0xFF00 ? 7 : 8;
        if (_position >= _source.Length) return false;
        _buffer |= _source[_position++];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public uint Bit()
    {
        if (_count == 0) ByteIn();
        _count--;
        return _buffer >> _count & 1;
    }

    public uint Bits(int n)
    {
        uint v = 0;
        while (--n >= 0) v |= Bit() << n;
        return v;
    }

    /// <summary>opj_bio_inalign(): skips the bit stuffed after a final FF.</summary>
    public bool Align()
    {
        if ((_buffer & 0xFF) == 0xFF && !ByteIn()) return false;
        _count = 0;
        return true;
    }
}

/// <summary>Writes packet headers; the counterpart of <see cref="HeaderBitReader"/>.</summary>
internal ref struct HeaderBitWriter(Span<byte> destination)
{
    private readonly Span<byte> _destination = destination;
    private uint _buffer;
    private int _count = 8, _position;

    public readonly int BytesWritten => _position;

    private bool ByteOut()
    {
        _buffer = _buffer << 8 & 0xFFFF;
        _count = _buffer == 0xFF00 ? 7 : 8;
        if (_position >= _destination.Length) return false;
        _destination[_position++] = (byte)(_buffer >> 8);
        return true;
    }

    public void Bit(uint b)
    {
        if (_count == 0) ByteOut();
        _count--;
        _buffer |= b << _count;
    }

    public void Bits(uint v, int n)
    {
        while (--n >= 0) Bit(v >> n & 1);
    }

    public bool Flush() => ByteOut() && (_count != 7 || ByteOut());
}

/// <summary>The tag tree of a precinct: minimum values over quadrants, coded bit by bit against a threshold.</summary>
internal sealed class TagTree
{
    private struct Node
    {
        public int Value, Low, Parent;
        public bool Known;
    }

    private readonly Node[] _nodes;

    public TagTree(int width, int height)
    {
        int total = 0, w = width, h = height;
        for (;;)
        {
            total = checked(total + checked(w * h));
            if (w * h <= 1) break;
            (w, h) = ((w + 1) / 2, (h + 1) / 2);
        }
        _nodes = new Node[total];
        int node = 0, next = width * height;
        (w, h) = (width, height);
        while (w * h > 1)
        {
            int pw = (w + 1) / 2;
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                _nodes[node++].Parent = next + (y >> 1) * pw + (x >> 1);
            next += pw * ((h + 1) / 2);
            (w, h) = (pw, (h + 1) / 2);
        }
        if (node < total) _nodes[node].Parent = -1;
        Reset();
    }

    public void Reset()
    {
        foreach (ref Node n in _nodes.AsSpan()) (n.Value, n.Low, n.Known) = (999, 0, false);
    }

    /// <summary>Whether the value of a leaf is below the threshold.</summary>
    public bool Decode(ref HeaderBitReader bits, int leaf, int threshold)
    {
        Span<int> stack = stackalloc int[32];
        Span<Node> nodes = _nodes;
        int depth = 0, low = 0, node = leaf;
        while (nodes[node].Parent >= 0)
        {
            stack[depth++ & 31] = node;
            node = nodes[node].Parent;
        }
        for (;;)
        {
            ref Node n = ref nodes[node];
            if (low > n.Low) n.Low = low; else low = n.Low;
            while (low < threshold && low < n.Value)
            {
                if (bits.Bit() != 0) n.Value = low; else low++;
            }
            n.Low = low;
            if (depth == 0) return n.Value < threshold;
            node = stack[--depth & 31];
        }
    }

    public void SetValue(int leaf, int value)
    {
        Span<Node> nodes = _nodes;
        for (int i = leaf; i >= 0 && nodes[i].Value > value; i = nodes[i].Parent) nodes[i].Value = value;
    }

    public void Encode(ref HeaderBitWriter bits, int leaf, int threshold)
    {
        Span<int> stack = stackalloc int[32];
        Span<Node> nodes = _nodes;
        int depth = 0, low = 0, node = leaf;
        while (nodes[node].Parent >= 0)
        {
            stack[depth++ & 31] = node;
            node = nodes[node].Parent;
        }
        for (;;)
        {
            ref Node n = ref nodes[node];
            if (low > n.Low) n.Low = low; else low = n.Low;
            while (low < threshold)
            {
                if (low >= n.Value)
                {
                    if (!n.Known)
                    {
                        bits.Bit(1);
                        n.Known = true;
                    }
                    break;
                }
                bits.Bit(0);
                low++;
            }
            n.Low = low;
            if (depth == 0) return;
            node = stack[--depth & 31];
        }
    }
}
