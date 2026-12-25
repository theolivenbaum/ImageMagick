namespace MagickSharp;

/// <summary>
/// Meta channels: further samples without a fixed meaning, such as the extra samples of a TIFF file or spot colours. Each is a
/// plane of its own beside <see cref="Pixels"/>; they are not part of <see cref="Channels"/> or <see cref="Stride"/>, so that
/// code for the usual layouts need not know of them and images without them cost nothing. In the original they
/// come last in a pixel.
/// </summary>
public sealed partial class Image
{
    /// <summary>The original has room for 64 channels, of which 10 are taken, and refuses the last.</summary>
    public const int MaxMetaChannels = 53;

    private PixelBuffer[]? _meta;

    /// <summary>Number of meta channels (Image.number_meta_channels).</summary>
    public int MetaChannels => _meta?.Length ?? 0;

    /// <summary>SetPixelMetaChannels(): adds channels filled with zeros at the end, or drops the last ones.</summary>
    public void SetMetaChannels(int count)
    {
        int old = MetaChannels;
        if (count == old) return;
        if (count is < 0 or > MaxMetaChannels) throw new MagickException($"maximum channels exceeded: {count} meta channels");
        PixelBuffer[] next = new PixelBuffer[count];
        for (int i = 0; i < next.Length; i++) next[i] = i < old ? _meta![i] : new PixelBuffer(checked(Width * Height), clear: true);
        for (int i = count; i < old; i++) _meta![i].Release();
        _meta = count == 0 ? null : next;
    }

    /// <summary>All samples of a meta channel, one per pixel, row by row.</summary>
    public ReadOnlySpan<float> MetaPixels(int index) => _meta![index].Data.AsSpan(0, _meta[index].Length);

    /// <summary>A row of a meta channel, one sample per pixel.</summary>
    public ReadOnlySpan<float> MetaRow(int index, int y) => _meta![index].Data.AsSpan(y * Width, Width);

    /// <summary>All samples of a meta channel for writing.</summary>
    public Span<float> MutableMetaPixels(int index)
    {
        IsTainted = true;
        return DetachMeta(index).Data.AsSpan(0, _meta![index].Length);
    }

    /// <summary>A row of a meta channel for writing. Safe to call concurrently for different rows.</summary>
    public Span<float> MutableMetaRow(int index, int y)
    {
        if (!IsTainted) IsTainted = true;
        return DetachMeta(index).Data.AsSpan(y * Width, Width);
    }

    private PixelBuffer DetachMeta(int index)
    {
        PixelBuffer[] planes = _meta!;
        if (!Volatile.Read(ref planes[index]).IsShared) return planes[index];
        lock (_detachLock)
        {
            PixelBuffer old = planes[index];
            if (!old.IsShared) return old;
            PixelBuffer copy = new(old.Length, clear: false);
            old.Data.AsSpan(0, old.Length).CopyTo(copy.Data);
            Volatile.Write(ref planes[index], copy);
            old.Release();
            return copy;
        }
    }

    /// <summary>Whether the channel mask lets operators update a meta channel. Under the default mask those beyond the 17th are not.</summary>
    internal bool UpdatesMeta(int index) => index < 22 && ((int)Attributes.ChannelMask >> (Operators.MetaPlanes.FirstChannel + index) & 1) != 0;

    /// <summary>Takes the meta channels of an image of the same size, in place of the ones here, without copying them.</summary>
    internal void ShareMetaChannels(Image source)
    {
        PixelBuffer[]? old = _meta;
        _meta = source._meta is null ? null : Array.ConvertAll(source._meta, static p => p.AddReference());
        if (old is not null) foreach (PixelBuffer p in old) p.Release();
    }

    /// <summary>
    /// Takes the pixels of a gray image (its alpha is left out) as meta channel <paramref name="index"/>, which may be the
    /// next one. The image is not consumed.
    /// </summary>
    internal void SetMetaPlane(int index, Image plane)
    {
        if (plane.ColorChannels != 1 || plane.Width != Width || plane.Height != Height) throw new ArgumentException("not a plane of this image", nameof(plane));
        if (index >= MetaChannels) SetMetaChannels(index + 1);
        PixelBuffer next;
        if (plane.Channels == 1) next = plane._buffer.AddReference();
        else
        {
            next = new(Width * Height, clear: false);
            ReadOnlySpan<float> s = plane.Pixels;
            Span<float> d = next.Data.AsSpan(0, next.Length);
            for (int i = 0, n = plane.Channels; i < d.Length; i++) d[i] = s[i * n];
        }
        PixelBuffer old = _meta![index];
        _meta[index] = next;
        old.Release();
    }

    /// <summary>
    /// A meta channel as a gray image that shares its pixels, with a copy of the attributes and, if there is one and
    /// <paramref name="withAlpha"/> asks for it, the alpha channel of this image.
    /// </summary>
    internal Image MetaPlane(int index, bool withAlpha = false)
    {
        Image plane;
        if (withAlpha && HasAlpha)
        {
            plane = new(Width, Height, Colorspace.Gray, hasAlpha: true, clear: false);
            Span<float> d = plane.MutablePixels;
            ReadOnlySpan<float> s = MetaPixels(index), a = Pixels;
            for (int i = 0, k = AlphaIndex; i < s.Length; i++, k += Channels) (d[2 * i], d[2 * i + 1]) = (s[i], a[k]);
        }
        else
        {
            plane = new(1, 1, Colorspace.Gray);
            plane._buffer.Release();
            plane._buffer = _meta![index].AddReference();
            (plane.Width, plane.Height, plane.Stride) = (Width, Height, Width);
        }
        plane.Attributes = Attributes.Clone();
        return plane;
    }

    /// <summary>For <see cref="ReplacePixels"/>: without meta channels in the result, those here stay if they still fit.</summary>
    private void ReplaceMetaChannels(Image result)
    {
        if (result._meta is not null) ShareMetaChannels(result);
        else if (result.Width != Width || result.Height != Height) SetMetaChannels(0);
    }
}
