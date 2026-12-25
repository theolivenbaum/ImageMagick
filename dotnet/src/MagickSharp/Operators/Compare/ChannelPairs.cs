using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>
/// A channel present in both images: its sample offset in each. Meta channels count on after the interleaved ones, and
/// <paramref name="Meta"/> is their index, otherwise -1.
/// </summary>
internal readonly record struct ChannelPair(int A, int B, bool IsAlpha, int Meta = -1);

/// <summary>Which samples of two images are compared, and over what area (SetImageCompareBounds).</summary>
internal sealed class ChannelPairs : IDisposable
{
    public Image ImageA { get; }
    public Image ImageB { get; }
    public int Width { get; }
    public int Height { get; }
    public int ChannelsA { get; }
    public int ChannelsB { get; }
    public ChannelPair[] Channels { get; }
    /// <summary>The read masks as gray images, or null. Pixels that are dark in either do not count.</summary>
    public Image? ReadA { get; }
    public Image? ReadB { get; }
    /// <summary>The meta channels as gray images.</summary>
    public Image[] MetaA { get; } = [];
    public Image[] MetaB { get; } = [];
    public bool IsMasked => (ReadA ?? ReadB) is not null;

    public ChannelPairs(Image a, Image b)
    {
        (ImageA, ImageB, ChannelsA, ChannelsB) = (a, b, a.Channels, b.Channels);
        bool larger = Compositor.IsTrue(a.Attributes.Artifacts.GetValueOrDefault("compare:virtual-pixels"));
        Width = larger ? Math.Max(a.Width, b.Width) : Math.Min(a.Width, b.Width);
        Height = larger ? Math.Max(a.Height, b.Height) : Math.Min(a.Height, b.Height);
        Span<bool> updateA = stackalloc bool[5], updateB = stackalloc bool[5];
        a.GetUpdateFlags(updateA);
        b.GetUpdateFlags(updateB);
        List<ChannelPair> pairs = [];
        for (int c = 0; c < a.ColorChannels; c++)
        {
            // Green and blue of a gray image are aliases of its one sample and do not follow the channel mask.
            int other = b.IsGray ? (c < 3 ? 0 : -1) : c < b.ColorChannels ? c : -1;
            if (other >= 0 && updateA[c] && (updateB[other] || (b.IsGray && c > 0))) pairs.Add(new(c, other, false));
        }
        if (a.HasAlpha && b.HasAlpha && updateA[a.AlphaIndex] && updateB[b.AlphaIndex]) pairs.Add(new(a.AlphaIndex, b.AlphaIndex, true));
        int meta = Math.Min(a.MetaChannels, b.MetaChannels);
        for (int m = 0; m < meta; m++)
            if (a.UpdatesMeta(m) && b.UpdatesMeta(m)) pairs.Add(new(ChannelsA + m, ChannelsB + m, false, m));
        if (meta > 0) (MetaA, MetaB) = (MetaPlanes.All(a, withAlpha: false), MetaPlanes.All(b, withAlpha: false));
        Channels = [.. pairs];
        ReadA = Mask(a);
        ReadB = Mask(b);

        static Image? Mask(Image image)
        {
            if (image.Masks is not { Read: { } read }) return null;
            Image mask = new(image.Width, image.Height, Colorspace.Gray, clear: false);
            read.CopyTo(mask.MutablePixels);
            mask.Attributes.VirtualPixel = image.Attributes.VirtualPixel;
            return mask;
        }
    }

    public void Dispose()
    {
        ReadA?.Dispose();
        ReadB?.Dispose();
        foreach (Image plane in MetaA) plane.Dispose();
        foreach (Image plane in MetaB) plane.Dispose();
    }
}

/// <summary>Reads matching rows of two images; one instance per thread.</summary>
internal sealed class RowReader(ChannelPairs pairs) : IDisposable
{
    private readonly float[] _a = ArrayPool<float>.Shared.Rent(pairs.Width * pairs.ChannelsA);
    private readonly float[] _b = ArrayPool<float>.Shared.Rent(pairs.Width * pairs.ChannelsB);
    private readonly double[] _errors = ArrayPool<double>.Shared.Rent(pairs.Width);
    private readonly float[] _meta = pairs.MetaA.Length == 0 ? [] : ArrayPool<float>.Shared.Rent(pairs.Width);
    private readonly bool[] _readable = new bool[pairs.IsMasked ? pairs.Width : 0];
    private int _y;
    private bool _insideA, _insideB;

    public ReadOnlySpan<float> A => _insideA ? pairs.ImageA.Row(_y) : _a;
    public ReadOnlySpan<float> B => _insideB ? pairs.ImageB.Row(_y) : _b;

    public void Load(int y)
    {
        _y = y;
        _insideA = y < pairs.ImageA.Height && pairs.Width <= pairs.ImageA.Width;
        _insideB = y < pairs.ImageB.Height && pairs.Width <= pairs.ImageB.Width;
        if (!_insideA) VirtualPixels.CopyRow(pairs.ImageA, 0, y, pairs.Width, _a);
        if (!_insideB) VirtualPixels.CopyRow(pairs.ImageB, 0, y, pairs.Width, _b);
        Count = pairs.Width;
        if (_readable.Length == 0) return;
        _readable.AsSpan().Fill(true);
        float[] mask = ArrayPool<float>.Shared.Rent(pairs.Width);
        foreach (Image? read in (ReadOnlySpan<Image?>)[pairs.ReadA, pairs.ReadB])
        {
            if (read is null) continue;
            VirtualPixels.CopyRow(read, 0, y, pairs.Width, mask);
            for (int x = 0; x < _readable.Length; x++) _readable[x] &= PixelMasks.IsReadable(mask, x);
        }
        ArrayPool<float>.Shared.Return(mask);
        Count = _readable.AsSpan().Count(true);
    }

    /// <summary>How many pixels of the row count, given the read masks.</summary>
    public int Count { get; private set; }

    public bool IsReadable(int x) => _readable.Length == 0 || _readable[x];

    /// <summary>Moves the values of the pixels that count to the start.</summary>
    public void Compact(Span<double> values)
    {
        if (_readable.Length == 0) return;
        int n = 0;
        for (int x = 0; x < values.Length; x++) if (_readable[x]) values[n++] = values[x];
    }

    /// <summary>Differences of one channel over the row, 0 where a read mask is dark, in quantum units, with colours premultiplied by alpha.</summary>
    public ReadOnlySpan<double> Errors(ChannelPair pair)
    {
        Span<double> d = _errors.AsSpan(0, pairs.Width);
        Weigh(pair, false, d, 1.0, false);
        Weigh(pair, true, d, -1.0, true);
        for (int x = 0; x < _readable.Length; x++) if (!_readable[x]) d[x] = 0.0;
        return d;
    }

    /// <summary>Samples of one channel in units of 1, premultiplied by alpha.</summary>
    public void Values(ChannelPair pair, bool second, Span<double> d)
    {
        Weigh(pair, second, d, 1.0, false);
    }

    /// <summary>A row of a meta channel.</summary>
    public ReadOnlySpan<float> Meta(ChannelPair pair, bool second)
    {
        Image plane = (second ? pairs.MetaB : pairs.MetaA)[pair.Meta];
        if (second ? _insideB : _insideA) return plane.Row(_y);
        VirtualPixels.CopyRow(plane, 0, _y, pairs.Width, _meta);
        return _meta;
    }

    private void Weigh(ChannelPair pair, bool second, Span<double> d, double sign, bool add)
    {
        ReadOnlySpan<float> s = second ? B : A;
        int channels = second ? pairs.ChannelsB : pairs.ChannelsA, alpha = pair.IsAlpha ? -1 : (second ? pairs.ImageB : pairs.ImageA).AlphaIndex;
        if (pair.Meta < 0)
        {
            Weigh(s, channels, second ? pair.B : pair.A, alpha, d, sign, add);
            return;
        }
        ReadOnlySpan<float> meta = Meta(pair, second);
        for (int x = 0; x < d.Length; x++)
        {
            double v = alpha < 0 ? sign * meta[x] : sign * Quantum.Scale * s[x * channels + alpha] * meta[x];
            d[x] = add ? d[x] + v : v;
        }
    }

    private static void Weigh(ReadOnlySpan<float> s, int channels, int offset, int alpha, Span<double> d, double sign, bool add)
    {
        double scale = sign * Quantum.Scale;
        if (alpha < 0)
        {
            s = s[offset..];
            if (add) for (int x = 0, i = 0; x < d.Length && (uint)i < (uint)s.Length; x++, i += channels) d[x] += sign * s[i];
            else for (int x = 0, i = 0; x < d.Length && (uint)i < (uint)s.Length; x++, i += channels) d[x] = sign * s[i];
            return;
        }
        for (int x = 0; x < d.Length && s.Length >= channels; x++, s = s[channels..])
        {
            double v = scale * s[alpha] * s[offset];
            d[x] = add ? d[x] + v : v;
        }
    }

    public void Dispose()
    {
        ArrayPool<float>.Shared.Return(_a);
        ArrayPool<float>.Shared.Return(_b);
        ArrayPool<double>.Shared.Return(_errors);
        if (_meta.Length > 0) ArrayPool<float>.Shared.Return(_meta);
    }
}
