using System.Runtime.CompilerServices;

namespace MagickSharp;

/// <summary>
/// An image frame. Samples are interleaved floats in quantum units, row by row, in the channel order
/// Gray|RGB|CMY then K (CMYK only) then alpha (if present), matching MagickCore's pixel cache layout.
/// Clone() is O(1): storage is shared until either side writes.
/// </summary>
public sealed partial class Image : IDisposable
{
    private readonly Lock _detachLock = new();
    private PixelBuffer _buffer;

    public Image(int width, int height, Colorspace colorspace = Colorspace.sRGB, bool hasAlpha = false, bool clear = true)
    {
        if (width <= 0 || height <= 0) throw new MagickException($"negative or zero image size {width}x{height}");
        Width = width;
        Height = height;
        Colorspace = colorspace;
        HasAlpha = hasAlpha;
        ColorChannels = ColorChannelCount(colorspace);
        Channels = ColorChannels + (hasAlpha ? 1 : 0);
        CheckSize(width, height, Channels);
        Stride = width * Channels;
        _buffer = new PixelBuffer(Stride * height, clear);
        if (ColorChannels == 1 && !hasAlpha) Attributes.Type = ImageType.Grayscale;
        if (colorspace != Colorspace.sRGB) Attributes.Describe(colorspace);
    }

    /// <summary>Reports an image that no array can hold, as the original does when it cannot extend its pixel cache.</summary>
    internal static void CheckSize(double width, double height, int channels)
    {
        if (!(width * height * channels <= Array.MaxLength)) throw new MagickException($"image is too large {width:F0}x{height:F0}");
    }

    public int Width { get; private set; }
    public int Height { get; private set; }

    /// <summary>Samples per pixel, including alpha.</summary>
    public int Channels { get; private set; }

    /// <summary>1 for gray, 4 for CMYK, else 3.</summary>
    public int ColorChannels { get; private set; }

    public bool HasAlpha { get; private set; }

    /// <summary>Offset of alpha inside a pixel, or -1.</summary>
    public int AlphaIndex => HasAlpha ? ColorChannels : -1;

    /// <summary>Samples per row (rows are contiguous, without padding).</summary>
    public int Stride { get; private set; }

    /// <summary>Colorspace tag. Setting it only re-tags; channel count must stay the same.</summary>
    public Colorspace Colorspace
    {
        get;
        set
        {
            if (ColorChannels != 0 && ColorChannelCount(value) != ColorChannels)
                throw new MagickException($"cannot re-tag {field} as {value}: channel count differs");
            field = value;
        }
    }

    public bool IsGray => ColorChannels == 1;

    public ImageAttributes Attributes { get; internal set; } = new();

    public static int ColorChannelCount(Colorspace c) => c switch
    {
        Colorspace.Gray or Colorspace.LinearGray => 1,
        Colorspace.CMYK => 4,
        _ => 3,
    };

    /// <summary>Whether a write would first have to copy the pixels; if so, writing to a new image saves a pass.</summary>
    internal bool IsShared => _buffer.HasOtherOwners;

    /// <summary>Says which entry of the colormap each pixel was made from. Holds until the pixels are written again.</summary>
    internal void AttachIndexes(byte[] indices, PixelColor[] map)
    {
        // Indices into another colormap may still be in use by other owners of the pixels.
        if (_buffer.Indexes is not null) Detach();
        _buffer.Attach(new(indices, map));
    }

    /// <summary>Whether the pixels are known to be entries of the present colormap.</summary>
    internal bool KnowsIndexes => _buffer.Indexes is { } plane && ReferenceEquals(plane.Map, Attributes.Colormap);

    /// <summary>
    /// The indices into the present colormap, or null when they are not known (any more). The owner must be released after use,
    /// which keeps the indices alive until then.
    /// </summary>
    internal byte[]? FindIndexes(out PixelBuffer? owner)
    {
        PixelBuffer buffer = _buffer.AddReference();
        if (buffer.Indexes is { } plane && ReferenceEquals(plane.Map, Attributes.Colormap))
        {
            owner = buffer;
            return plane.Indices;
        }
        buffer.Release();
        owner = null;
        return null;
    }

    internal (int X, int Y) RandomPosition() => _buffer.RandomPosition(Attributes.Seed, Width, Height);

    private PixelMasks? _masks;

    /// <summary>
    /// The pixels as they were before the current pass over the image, held only while a mask applies. Holding them makes
    /// the buffer shared, so that the first write detaches it and leaves these alone: unmasked images pay nothing.
    /// </summary>
    private PixelBuffer? _before;

    internal PixelMasks? Masks
    {
        get => _masks;
        set
        {
            Synchronize();
            _masks = value is { Read: null, Write: null, Composite: null } ? null : value;
            if (_masks is { } m && (m.Width != Width || m.Height != Height)) throw new ArgumentException("mask of another size", nameof(value));
            Settle();
        }
    }

    /// <summary>Forgets the masks without looking at the pixels, which need not have been written yet.</summary>
    internal void DropMasks()
    {
        _masks = null;
        Settle();
    }

    /// <summary>
    /// SyncAuthenticPixels() for all pixels written since the last call: masks blend the old pixels back in. The original
    /// does it whenever it writes, so an operator that goes over an image several times calls this after each pass. The
    /// end of an operator, <see cref="ReplacePixels"/> and <see cref="Clone"/> call it as well.
    /// </summary>
    internal void Synchronize()
    {
        if (_before is not null) SynchronizeMasked(new(0, 0, Width, Height));
    }

    /// <summary>The same for a pass that writes only part of the image back.</summary>
    internal void Synchronize(Rect area)
    {
        if (_before is not null) SynchronizeMasked(area);
    }

    /// <summary>
    /// Number of samples per pixel as the original counts them, with the index into the colormap, masks and meta channels
    /// (Image.number_channels).
    /// </summary>
    internal int ChannelsWithMasks => Channels + (Attributes.StorageClass == StorageClass.Pseudo ? 1 : 0) + (_masks?.Count ?? 0) + MetaChannels;

    /// <summary>
    /// Whether the original counts more channels than <see cref="Channels"/>; it takes the sample of a single channel for the
    /// intensity as it is. Remembers meta channels that are being worked on apart.
    /// </summary>
    internal bool HasHiddenChannels => ChannelsWithMasks > Channels || Guide is { MetaChannels: > 0 };

    private void SynchronizeMasked(Rect area)
    {
        PixelBuffer before = _before!;
        if (ReferenceEquals(before, _buffer) && !IsMetaWritten && _loses.First < 0) return;
        PixelMasks masks = _masks!;
        Span<bool> flags = stackalloc bool[Channels];
        GetUpdateFlags(flags);
        bool[] update = flags.ToArray();
        _before = null;
        if (_metaBefore is not null) SynchronizeMeta(before, masks, area);
        Detach();
        RowParallel.For(area.Height, area.Width * Channels * 4L, row =>
        {
            int y = area.Y + row, start = y * Stride + area.X * Channels, count = area.Width * Channels;
            masks.Apply(before.Data.AsSpan(start, count), _buffer.Data.AsSpan(start, count), area.X, y, Channels, AlphaIndex, update);
        });
        before.Release();
        Settle();
    }

    /// <summary>Whether alpha weights the colours, which MorphologyPrimitive() asks of the image and not of its channels.</summary>
    internal bool Blends => HasAlpha && Attributes.AlphaTrait == AlphaTrait.Blend;

    /// <summary>Takes the pixels of an image of the same layout, as one pass over this one.</summary>
    internal void Overwrite(Image source)
    {
        source.Pixels.CopyTo(MutablePixels);
        Synchronize();
    }

    /// <summary>
    /// What the colormap says each pixel is, where a mask kept the pixels from getting these colours. The original has a
    /// channel of indexes for that. It counts as long as nobody writes to the pixels, which would detach the buffer.
    /// </summary>
    private (Image Picture, PixelBuffer Pixels)? _indexed;

    /// <summary>Remembers the colours that the colormap gives to the pixels; <paramref name="picture"/> must not change any more.</summary>
    internal void KeepIndexed(Image picture) => _indexed = (picture, _buffer.AddReference());

    /// <summary>The colours that the colormap gives to the pixels, if that is known and differs from the pixels. Forgets them.</summary>
    internal Image? TakeIndexed()
    {
        if (_indexed is not { } known) return null;
        _indexed = null;
        known.Pixels.Release();
        return ReferenceEquals(known.Pixels, _buffer) ? known.Picture : null;
    }

    /// <summary>Whether writing blends with a mask.</summary>
    internal bool IsMasked => _masks is { Applies: true };

    /// <summary>Ends an operator that queues rows but leaves mask samples out (<see cref="PixelMasks.Unwritten"/>).</summary>
    internal void LoseMaskSamples()
    {
        Synchronize();
        if (_masks is not null) Masks = _masks.Unwritten();
    }

    /// <summary>
    /// A pass of the original that writes back the pixels it read, such as one that only sets colormap indexes. That
    /// changes nothing except under a mask, where pixels with alpha are blended with themselves.
    /// </summary>
    internal void Rewrite()
    {
        if (!IsMasked) return;
        Synchronize();
        Detach();
        Synchronize();
    }

    /// <summary>
    /// <see cref="ReplacePixels"/> for operators of the original that finish one channel after the other: each of these
    /// passes writes, and under a mask blends, whole pixels.
    /// </summary>
    internal void ReplaceChannels(Image result)
    {
        if (!IsMasked)
        {
            ReplacePixels(result);
            return;
        }
        Synchronize();
        Span<bool> update = stackalloc bool[5];
        GetUpdateFlags(update);
        for (int c = 0; c < Channels; c++)
        {
            if (!update[c]) continue;
            Span<float> d = MutablePixels;
            ReadOnlySpan<float> s = result.Pixels;
            for (int i = c; i < d.Length && i < s.Length; i += Channels) d[i] = s[i];
            Synchronize();
        }
        for (int m = 0; m < Math.Min(MetaChannels, result.MetaChannels); m++)
        {
            if (!UpdatesMeta(m)) continue;
            _ = MutablePixels;
            result.MetaPixels(m).CopyTo(MutableMetaPixels(m));
            Synchronize();
        }
    }

    /// <summary>
    /// The same for one row, given a copy of what was there. For operators whose rows depend on earlier ones; they call
    /// <see cref="Settle"/> at the end.
    /// </summary>
    internal void SynchronizeRow(int y, ReadOnlySpan<float> before)
    {
        if (_masks is not { Applies: true } masks) return;
        Span<bool> update = stackalloc bool[5];
        GetUpdateFlags(update);
        masks.Apply(before[..Stride], MutableRow(y), 0, y, Channels, AlphaIndex, update);
    }

    /// <summary>Takes the pixels as they are, as if written while no mask was in effect.</summary>
    internal void Settle()
    {
        PixelBuffer? before = _before;
        _before = _masks is { Applies: true } ? _buffer.AddReference() : null;
        before?.Release();
        if (_meta is not null || _metaBefore is not null) HoldMeta(this);
    }

    /// <summary>All samples, read-only.</summary>
    public ReadOnlySpan<float> Pixels => _buffer.Data.AsSpan(0, _buffer.Length);

    /// <summary>Whether pixels were written since the image was read (Image.taint).</summary>
    internal bool IsTainted { get; set; }

    /// <summary>All samples for writing. Detaches shared storage first.</summary>
    public Span<float> MutablePixels
    {
        get
        {
            IsTainted = true;
            Detach();
            return _buffer.Data.AsSpan(0, _buffer.Length);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ReadOnlySpan<float> Row(int y) => _buffer.Data.AsSpan(y * Stride, Stride);

    /// <summary>A row for writing. Safe to call concurrently for different rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Span<float> MutableRow(int y)
    {
        if (_buffer.IsShared) Detach();
        if (!IsTainted) IsTainted = true;
        return _buffer.Data.AsSpan(y * Stride, Stride);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Detach()
    {
        if (!_buffer.IsShared) return;
        lock (_detachLock)
        {
            _buffer.DropIndexes();
            if (!_buffer.IsShared) return;
            PixelBuffer copy = new(_buffer.Length, clear: false);
            _buffer.Data.AsSpan(0, _buffer.Length).CopyTo(copy.Data);
            PixelBuffer old = _buffer;
            _buffer = copy;
            old.Release();
        }
    }

    /// <summary>O(1) copy sharing pixel storage (copy-on-write); attributes are copied.</summary>
    public Image Clone()
    {
        Synchronize();
        Image clone = MemberwiseCloneShell();
        clone._buffer = _buffer.AddReference();
        clone._masks = _masks;
        clone.ShareMetaChannels(this);
        clone.Settle();
        if (_indexed is { } known) clone._indexed = (known.Picture, known.Pixels.AddReference());
        return clone;
    }

    /// <summary>
    /// New image with uninitialised pixels but this image's attributes. Every sample must be written by the caller. One of the
    /// same layout has the masks too and blends with this image's pixels under them, like one of CloneImage(image, 0, 0);
    /// Transform.NewCanvas() makes one without masks. <see cref="Synchronize()"/> it before reading it.
    /// </summary>
    public Image CloneEmpty(int width, int height, Colorspace? colorspace = null, bool? hasAlpha = null, bool clear = false)
    {
        Image image = new(width, height, colorspace ?? Colorspace, hasAlpha ?? HasAlpha, clear) { Attributes = Attributes.Clone() };
        image.Attributes.FileMode = 0;
        image.Attributes.OpenSize = 0;
        if (_masks is not null && width == Width && height == Height && image.Channels == Channels && image.HasAlpha == HasAlpha)
        {
            Synchronize();
            image._masks = _masks;
            if (_masks.Applies) image._before = _buffer.AddReference();
            if (_meta is not null) image.HoldMeta(this);
        }
        return image;
    }

    private Image MemberwiseCloneShell() => new(this);

    private Image(Image source)
    {
        _buffer = null!;
        Width = source.Width;
        Height = source.Height;
        ColorChannels = 0;
        Colorspace = source.Colorspace;
        ColorChannels = source.ColorChannels;
        Channels = source.Channels;
        HasAlpha = source.HasAlpha;
        Stride = source.Stride;
        IsTainted = source.IsTainted;
        Attributes = source.Attributes.Clone();
    }

    /// <summary>
    /// Takes over the pixel storage, geometry and colorspace of <paramref name="result"/> (which is consumed), keeping
    /// this instance's attributes. Lets out-of-place kernels back an in-place operation. Masks blend the old pixels in unless
    /// the size or the number of channels changes; those of another size are dropped.
    /// </summary>
    public void ReplacePixels(Image result)
    {
        // The original forgets the type when the layout of the pixel cache changes.
        if (result.Colorspace != Colorspace || result.HasAlpha != HasAlpha) Attributes.Type = ImageType.Undefined;
        // A new image forgets what kind of file it came from; one converted to another layout is still the same.
        if (result.Width != Width || result.Height != Height || result.Channels == Channels) (Attributes.FileMode, Attributes.OpenSize) = (0, 0);
        if (result.Colorspace != Colorspace) Attributes.Describe(result.Colorspace);
        IsTainted = true;
        if (IsMasked && _meta is not null && result._meta is null && result.Width == Width && result.Height == Height) result.ShareMetaChannels(this);
        result.Synchronize();
        bool blends = false;
        if (_masks is not null)
        {
            Synchronize();
            if (result.Width != Width || result.Height != Height) Masks = null;
            blends = result._masks is null && result.Channels == Channels;
        }
        if (_meta is not null || result._meta is not null) ReplaceMetaChannels(result);
        PixelBuffer old = _buffer;
        _buffer = result._buffer.AddReference();
        ColorChannels = 0;
        Colorspace = result.Colorspace;
        (Width, Height, Channels, ColorChannels, HasAlpha, Stride) =
            (result.Width, result.Height, result.Channels, result.ColorChannels, result.HasAlpha, result.Stride);
        old.Release();
        result.Dispose();
        if (_masks is null) return;
        if (blends) Synchronize();
        else Settle();
    }

    /// <summary><see cref="ReplacePixels"/> for the same pixels with other channels: each keeps its entry of the colormap.</summary>
    internal void ReplaceLayout(Image result)
    {
        byte[]? indices = null;
        if (Attributes.StorageClass == StorageClass.Pseudo && FindIndexes(out PixelBuffer? owner) is { } known)
        {
            indices = IndexPlane.Rent(Width * Height);
            known.AsSpan(0, Width * Height).CopyTo(indices);
            owner!.Release();
        }
        ReplacePixels(result);
        if (indices is not null) AttachIndexes(indices, Attributes.Colormap!);
    }

    /// <summary>Adds an alpha channel filled with <paramref name="alpha"/>; no-op when one exists.</summary>
    public void AddAlpha(float alpha = Quantum.Opaque)
    {
        if (HasAlpha) return;
        Attributes.AlphaTrait = AlphaTrait.Blend;
        Image r = new(Width, Height, Colorspace, hasAlpha: true, clear: false);
        int cc = ColorChannels;
        RowParallel.For(Height, Stride, y =>
        {
            ReadOnlySpan<float> s = Row(y);
            Span<float> d = r.MutableRow(y);
            for (int i = 0, o = 0; i + cc <= s.Length; i += cc, o += cc + 1)
            {
                s.Slice(i, cc).CopyTo(d[o..]);
                d[o + cc] = alpha;
            }
        });
        ReplaceLayout(r);
        // Only then are masks in the way: the original lays the pixels out anew with a clear channel and fills that.
        if (_masks?.Write is not null && alpha != 0f)
        {
            Span<float> p = MutablePixels;
            for (int i = cc; i < p.Length; i += Channels) p[i] = 0f;
            FillAlphaUnderMask(alpha);
        }
    }

    /// <summary>
    /// SetImageAlpha() on an image with a mask, which needs not be active: only the pixels that the write mask protects
    /// get the value, and no mask applies.
    /// </summary>
    internal void FillAlphaUnderMask(float alpha)
    {
        float[]? write = _masks?.Write;
        Span<float> p = MutablePixels;
        for (int i = AlphaIndex, k = 0; i < p.Length; i += Channels, k++)
            if (PixelMasks.IsReadable(write, k)) p[i] = alpha;
        Settle();
    }

    /// <summary>Drops the alpha channel without blending; no-op when there is none.</summary>
    public void RemoveAlphaChannel()
    {
        if (!HasAlpha) return;
        Image r = new(Width, Height, Colorspace, hasAlpha: false, clear: false);
        int cc = ColorChannels;
        RowParallel.For(Height, Stride, y =>
        {
            ReadOnlySpan<float> s = Row(y);
            Span<float> d = r.MutableRow(y);
            for (int i = 0, o = 0; o + cc <= d.Length; i += cc + 1, o += cc) s.Slice(i, cc).CopyTo(d[o..]);
        });
        // The original only forgets that there is one. Entries of the colormap may differ in alpha alone, so that the
        // colours would no longer tell which one it was: each pixel keeps its entry.
        bool tainted = IsTainted;
        ReplaceLayout(r);
        IsTainted = tainted;
    }

    /// <summary>
    /// Which samples of a pixel an operator may update under <see cref="ImageAttributes.ChannelMask"/>
    /// (the UpdatePixelTrait analogue). <paramref name="update"/> needs <see cref="Channels"/> entries.
    /// </summary>
    public void GetUpdateFlags(Span<bool> update)
    {
        ChannelMask m = Attributes.ChannelMask;
        for (int c = 0; c < ColorChannels; c++) update[c] = ((int)m & (1 << c)) != 0;
        if (HasAlpha) update[ColorChannels] = (m & ChannelMask.Alpha) != 0 && Attributes.AlphaTrait != AlphaTrait.Copy;
    }

    /// <summary>Writes a colour into one pixel, honouring this image's layout.</summary>
    public void SetPixel(Span<float> pixel, in PixelColor color)
    {
        if (ColorChannels == 1)
        {
            pixel[0] = (float)(color.IsGray ? color.Red
                : 0.212656 * color.Red + 0.715158 * color.Green + 0.072186 * color.Blue);
        }
        else
        {
            pixel[0] = (float)color.Red;
            pixel[1] = (float)color.Green;
            pixel[2] = (float)color.Blue;
            if (ColorChannels == 4) pixel[3] = (float)color.Black;
        }
        if (HasAlpha) pixel[ColorChannels] = (float)color.Alpha;
    }

    public PixelColor GetPixel(int x, int y)
    {
        ReadOnlySpan<float> p = Row(y).Slice(x * Channels, Channels);
        double a = HasAlpha ? p[ColorChannels] : Quantum.Range;
        return ColorChannels == 1
            ? new(p[0], p[0], p[0], a, 0, Colorspace, HasAlpha)
            : new(p[0], p[1], p[2], a, ColorChannels == 4 ? p[3] : 0, Colorspace, HasAlpha);
    }

    public void Dispose()
    {
        Interlocked.Exchange(ref _before, null)?.Release();
        TakeIndexed();
        Interlocked.Exchange(ref _buffer, PixelBuffer.Gone).Release();
        SetMetaChannels(0);
        ReleaseHeldMeta();
    }
}
