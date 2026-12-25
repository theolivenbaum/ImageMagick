using System.Runtime.CompilerServices;

namespace MagickSharp;

/// <summary>
/// An image frame. Samples are interleaved floats in quantum units, row by row, in the channel order
/// Gray|RGB|CMY then K (CMYK only) then alpha (if present), matching MagickCore's pixel cache layout.
/// Clone() is O(1): storage is shared until either side writes.
/// </summary>
public sealed class Image : IDisposable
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
        Stride = checked(width * Channels);
        _buffer = new PixelBuffer(checked(Stride * height), clear);
        if (ColorChannels == 1 && !hasAlpha) Attributes.Type = ImageType.Grayscale;
        if (colorspace != Colorspace.sRGB) Attributes.Describe(colorspace);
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
    internal bool IsShared => _buffer.IsShared;

    internal (int X, int Y) RandomPosition() => _buffer.RandomPosition(Attributes.Seed, Width, Height);

    /// <summary>Whether nothing has been written to either image since one was cloned from the other.</summary>
    internal bool SharesPixels(Image other) => ReferenceEquals(_buffer, other._buffer);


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
        Image clone = (Image)MemberwiseCloneShell();
        clone._buffer = _buffer.AddReference();
        return clone;
    }

    /// <summary>
    /// New image with uninitialised pixels but this image's attributes. Every sample must be written by the caller.
    /// </summary>
    public Image CloneEmpty(int width, int height, Colorspace? colorspace = null, bool? hasAlpha = null, bool clear = false)
    {
        Image image = new(width, height, colorspace ?? Colorspace, hasAlpha ?? HasAlpha, clear) { Attributes = Attributes.Clone() };
        image.Attributes.FileMode = 0;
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
    /// this instance's attributes. Lets out-of-place kernels back an in-place operation.
    /// </summary>
    public void ReplacePixels(Image result)
    {
        // The original forgets the type when the layout of the pixel cache changes.
        if (result.Colorspace != Colorspace || result.HasAlpha != HasAlpha) Attributes.Type = ImageType.Undefined;
        // A new image forgets what kind of file it came from; one converted to another layout is still the same.
        if (result.Width != Width || result.Height != Height || result.Channels == Channels) Attributes.FileMode = 0;
        if (result.Colorspace != Colorspace) Attributes.Describe(result.Colorspace);
        IsTainted = true;
        PixelBuffer old = _buffer;
        _buffer = result._buffer.AddReference();
        ColorChannels = 0;
        Colorspace = result.Colorspace;
        (Width, Height, Channels, ColorChannels, HasAlpha, Stride) =
            (result.Width, result.Height, result.Channels, result.ColorChannels, result.HasAlpha, result.Stride);
        old.Release();
        result.Dispose();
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
        ReplacePixels(r);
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
        ReplacePixels(r);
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
        PixelBuffer? b = Interlocked.Exchange(ref _buffer!, null);
        b?.Release();
    }
}
