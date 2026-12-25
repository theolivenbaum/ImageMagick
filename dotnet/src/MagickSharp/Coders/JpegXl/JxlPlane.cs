// Ported from libjxl 0.7.0 (BSD-3-Clause), see licenses/libjxl.txt.
using System.Buffers;

namespace MagickSharp.Coders.JpegXl;

/// <summary>One plane of floats. Rows are padded to whole vectors of 16; the padding holds nothing of interest.</summary>
internal sealed class JxlPlane
{
    internal readonly int Width, Height, Stride;
    private float[] _data;

    internal JxlPlane(int width, int height, bool clear = false)
    {
        (Width, Height, Stride) = (width, height, Pad(width));
        int size = CoderSupport.Size((long)Stride * height);
        _data = ArrayPool<float>.Shared.Rent(size);
        if (clear) _data.AsSpan(0, size).Clear();
    }

    internal static int Pad(int width) => width + 15 & ~15;

    /// <summary>Row <paramref name="y"/> with its padding.</summary>
    internal Span<float> Row(int y) => _data.AsSpan(y * Stride, Stride);

    /// <summary>Everything, for access by position: x + y * Stride.</summary>
    internal Span<float> Samples => _data.AsSpan(0, Stride * Height);

    internal void Release()
    {
        if (_data.Length > 0) ArrayPool<float>.Shared.Return(_data);
        _data = [];
    }
}

/// <summary>Three colour planes and the extra channels. Shared by reference between frames; do not change it once it is.</summary>
internal sealed class JxlPicture(JxlPlane[] planes, int width, int height, bool isXyb)
{
    internal readonly JxlPlane[] Planes = planes;
    internal readonly int Width = width, Height = height;
    /// <summary>Saved ahead of the colour transform (ib_is_in_xyb).</summary>
    internal readonly bool IsXyb = isXyb;
    private int _users = 1;

    internal JxlPicture Share()
    {
        _users++;
        return this;
    }

    internal void Release()
    {
        if (--_users != 0) return;
        foreach (JxlPlane p in Planes) p.Release();
    }
}
