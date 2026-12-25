using System.Buffers;

namespace MagickSharp.Operators;

/// <summary>A channel present in both images: its sample offset in each.</summary>
internal readonly record struct ChannelPair(int A, int B, bool IsAlpha);

/// <summary>Which samples of two images are compared, and over what area (SetImageCompareBounds).</summary>
internal sealed class ChannelPairs
{
    public Image ImageA { get; }
    public Image ImageB { get; }
    public int Width { get; }
    public int Height { get; }
    public int ChannelsA { get; }
    public int ChannelsB { get; }
    public ChannelPair[] Channels { get; }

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
        Channels = [.. pairs];
    }
}

/// <summary>Reads matching rows of two images; one instance per thread.</summary>
internal sealed class RowReader(ChannelPairs pairs) : IDisposable
{
    private readonly float[] _a = ArrayPool<float>.Shared.Rent(pairs.Width * pairs.ChannelsA);
    private readonly float[] _b = ArrayPool<float>.Shared.Rent(pairs.Width * pairs.ChannelsB);
    private readonly double[] _errors = ArrayPool<double>.Shared.Rent(pairs.Width);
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
    }

    /// <summary>Differences of one channel over the row, in quantum units, with colours premultiplied by alpha.</summary>
    public ReadOnlySpan<double> Errors(ChannelPair pair)
    {
        Span<double> d = _errors.AsSpan(0, pairs.Width);
        Weigh(A, pairs.ChannelsA, pair.A, pair.IsAlpha ? -1 : pairs.ImageA.AlphaIndex, d, 1.0, false);
        Weigh(B, pairs.ChannelsB, pair.B, pair.IsAlpha ? -1 : pairs.ImageB.AlphaIndex, d, -1.0, true);
        return d;
    }

    /// <summary>Samples of one channel in units of 1, premultiplied by alpha.</summary>
    public void Values(ChannelPair pair, bool second, Span<double> d)
    {
        if (second) Weigh(B, pairs.ChannelsB, pair.B, pair.IsAlpha ? -1 : pairs.ImageB.AlphaIndex, d, 1.0, false);
        else Weigh(A, pairs.ChannelsA, pair.A, pair.IsAlpha ? -1 : pairs.ImageA.AlphaIndex, d, 1.0, false);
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
    }
}
