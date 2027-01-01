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

    /// <summary>What <see cref="_before"/> is for the pixels.</summary>
    private PixelBuffer[]? _metaBefore;

    /// <summary>
    /// While an operator runs on a meta channel as an image of its own: the picture it belongs to. Operators that let the
    /// colour of a pixel decide what happens to all its channels look there.
    /// </summary>
    internal Image? Guide { get; set; }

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

    /// <summary>Remembers the meta channels of <paramref name="source"/> as those before the next pass, if a mask applies.</summary>
    private void HoldMeta(Image source)
    {
        PixelBuffer[]? held = _masks is { Applies: true } && source._meta is { } meta ? Array.ConvertAll(meta, static p => p.AddReference()) : null;
        ReleaseHeldMeta();
        _metaBefore = held;
    }

    private void ReleaseHeldMeta()
    {
        PixelBuffer[]? held = _metaBefore;
        _metaBefore = null;
        if (held is not null) foreach (PixelBuffer p in held) p.Release();
    }

    private bool IsMetaWritten
    {
        get
        {
            if (_metaBefore is null || _meta is null || _meta.Length != _metaBefore.Length) return false;
            for (int m = 0; m < _meta.Length; m++) if (!ReferenceEquals(_meta[m], _metaBefore[m])) return true;
            return false;
        }
    }

    /// <summary>Blends the meta channels under the masks, by the alpha of the pixels, which are not blended yet.</summary>
    private void SynchronizeMeta(PixelBuffer before, PixelMasks masks, Rect area)
    {
        if (_meta is null || _meta.Length != _metaBefore!.Length) return;
        (int lost, bool pixelsToo) = _loses;
        _loses = (-1, false);
        for (int m = 0; m < _meta.Length; m++)
        {
            int channel = m;
            if (lost >= 0 && m >= lost)
            {
                MutableMetaPixels(m).Clear();
                float[] buffer = new float[Width], stale = new float[pixelsToo ? Stride : 0];
                bool[] update = [.. Enumerable.Repeat(true, Channels)];
                for (int y = 0; UpdatesMeta(m) && y < Height; y++)
                {
                    ReadOnlySpan<float> old = before.Data.AsSpan(y * Stride, Stride);
                    masks.ApplyToMeta(_metaBefore[m].Data.AsSpan(y * Width, Width), buffer, old,
                        pixelsToo ? stale : _buffer.Data.AsSpan(y * Stride, Stride), 0, y, Channels, AlphaIndex);
                    if (pixelsToo) masks.Apply(old, stale, 0, y, Channels, AlphaIndex, update);
                    buffer.CopyTo(MutableMetaRow(m, y));
                }
                continue;
            }
            if (!UpdatesMeta(m)) continue;
            RowParallel.For(area.Height, area.Width * 16L, row =>
            {
                int y = area.Y + row, start = y * Stride + area.X * Channels, length = area.Width * Channels;
                masks.ApplyToMeta(_metaBefore[channel].Data.AsSpan(y * Width + area.X, area.Width), MutableMetaRow(channel, y).Slice(area.X, area.Width),
                    before.Data.AsSpan(start, length), _buffer.Data.AsSpan(start, length), area.X, y, Channels, AlphaIndex);
            });
        }
    }

    /// <summary>
    /// What writing back part of a row that an operator only read does to the meta channels under a mask. The spans hold
    /// the pixels before and after, not blended yet.
    /// </summary>
    internal void BlendMeta(PixelMasks masks, ReadOnlySpan<float> before, ReadOnlySpan<float> pixels, int x, int y)
    {
        for (int m = 0; m < MetaChannels; m++)
        {
            if (!UpdatesMeta(m)) continue;
            Span<float> row = MutableMetaRow(m, y).Slice(x, pixels.Length / Channels);
            masks.ApplyToMeta(row, row, before, pixels, x, y, Channels, AlphaIndex);
        }
    }

    /// <summary>The first meta channel that <see cref="LoseMetaUnderMask"/> concerns, or -1, and whether the pixels are not written either.</summary>
    private (int First, bool Pixels) _loses = (-1, false);

    /// <summary>
    /// For operators of the original that queue whole rows and write only the colours, before the pixels are synchronised.
    /// Without a mask the meta channels stay. Under one, the operator writes to a buffer that starts out as zeros, and then
    /// holds what the row before left there. That depends on how rows are given to threads; this is what one thread does.
    /// </summary>
    /// <param name="first">The first channel that is not written.</param>
    /// <param name="pixels">Whether the colours and alpha are not written either; the caller replaces them after this.</param>
    internal void LoseMetaUnderMask(int first = 0, bool pixels = false) => _loses = IsMasked && first < MetaChannels ? (first, pixels) : (-1, false);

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

    internal bool UpdatesAllMeta
    {
        get
        {
            for (int m = 0; m < MetaChannels; m++) if (!UpdatesMeta(m)) return false;
            return true;
        }
    }

    /// <summary>Takes the meta channels of an image of the same size, in place of the ones here, without copying them.</summary>
    internal void ShareMetaChannels(Image source)
    {
        PixelBuffer[]? old = _meta;
        _meta = source._meta is null ? null : Array.ConvertAll(source._meta, static p => p.AddReference());
        if (old is not null) foreach (PixelBuffer p in old) p.Release();
    }

    /// <summary>Takes a part of the meta channels of a larger image; <paramref name="x"/> and <paramref name="y"/> say where.</summary>
    internal void CropMetaChannels(Image source, int x, int y)
    {
        SetMetaChannels(0);
        if (source._meta is null) return;
        PixelBuffer[] planes = new PixelBuffer[source.MetaChannels];
        for (int i = 0; i < planes.Length; i++)
        {
            planes[i] = new(Width * Height, clear: false);
            for (int row = 0; row < Height; row++) source.MetaRow(i, y + row).Slice(x, Width).CopyTo(planes[i].Data.AsSpan(row * Width));
        }
        _meta = planes;
    }

    /// <summary>
    /// Takes the first channel of an image of the same size as meta channel <paramref name="index"/>, which may be the next one.
    /// The image is not consumed.
    /// </summary>
    internal void SetMetaPlane(int index, Image plane)
    {
        if (plane.Width != Width || plane.Height != Height) throw new ArgumentException("not a plane of this image", nameof(plane));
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
        plane.Attributes.StorageClass = StorageClass.Direct;
        return plane;
    }

    /// <summary>
    /// For <see cref="ReplacePixels"/>: without meta channels in the result, those here stay, or become zero if the size changed.
    /// </summary>
    private void ReplaceMetaChannels(Image result)
    {
        if (result._meta is not null) ShareMetaChannels(result);
        else if (_meta is not null && (result.Width != Width || result.Height != Height))
        {
            result.SetMetaChannels(MetaChannels);
            ShareMetaChannels(result);
        }
    }
}
