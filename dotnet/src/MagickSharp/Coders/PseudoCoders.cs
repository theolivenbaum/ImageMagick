using System.Buffers;
using MagickSharp.Operators;

namespace MagickSharp.Coders;

internal static partial class BuiltinCoders
{
    static partial void RegisterPseudo(List<IImageCoder> coders)
    {
        coders.Add(new CanvasCoder());
        GradientCoder gradient = new();
        coders.Add(gradient);
        coders.Add(new PlasmaCoder(gradient));
        coders.Add(new HaldCoder());
        coders.Add(new PatternCoder());
        coders.Add(new TileCoder());
        coders.Add(new BuiltInCoder());
        coders.Add(new LabelCoder());
        coders.Add(new CaptionCoder());
        coders.Add(new TextFileCoder());
        coders.Add(new MvgCoder());
        coders.Add(new SvgCoder());
    }
}

/// <summary>Images that are made from a specification and the -size setting.</summary>
internal abstract class PseudoCoder : IPseudoCoder
{
    public abstract IReadOnlyList<string> Formats { get; }
    public bool CanWrite => false;
    public bool Matches(ReadOnlySpan<byte> header) => false;

    public List<Image> Read(ReadOnlyMemory<byte> data, string format, MagickSettings settings)
        => throw new MagickException($"'{format}' makes an image and cannot be read from data");

    public void Write(IReadOnlyList<Image> images, IBufferWriter<byte> output, string format, MagickSettings settings)
        => throw new MagickException($"no encode delegate for this image format '{format}'");

    public List<Image> Read(string specification, string format, MagickSettings settings)
    {
        Rect size = default;
        Geometry.ParseRect(settings.Size, ref size);
        Image image = Create(specification, format.ToUpperInvariant(), size.Width, size.Height, settings);
        ImageAttributes a = image.Attributes;
        settings.ApplyTo(image);
        if (settings.Size is not null || format != "PATTERN" || a.Format.Length == 0) a.Format = format.ToUpperInvariant();
        a.FileName = specification;
        return [image];
    }

    /// <param name="width">From -size; 0 when not given.</param>
    protected abstract Image Create(string specification, string format, int width, int height, MagickSettings settings);

    protected static Image NewImage(int width, int height, Colorspace colorspace, bool alpha, bool clear = false)
        => CoderSupport.NewImage(Math.Max(width, 1), Math.Max(height, 1), colorspace, alpha, 0, double.PositiveInfinity, clear);

    /// <summary>Whether a texture simply covers the canvas.</summary>
    protected static bool IsPlain(MagickSettings settings)
        => settings.Option("tile-offset") is null && settings.Compose is null or "" || settings.Compose is { } name && ComposeOperators.Parse(name) == ComposeOperator.Copy;

    /// <summary>TextureImage(): <paramref name="tile"/>, which must have the same channels, composed again and again onto the canvas.</summary>
    /// <param name="offset">The -tile-offset.</param>
    /// <param name="alpha">Whether the original gives the canvas or the tile an alpha channel.</param>
    protected static void Texture(Image image, Image tile, MagickSettings settings, string? offset, bool alpha)
    {
        Rect place = default;
        if (offset is not null) Geometry.ParseRect(offset, ref place);
        ComposeOperator compose = string.IsNullOrEmpty(settings.Compose) ? ComposeOperator.Over : ComposeOperators.Parse(settings.Compose);
        if (compose == ComposeOperator.Copy || compose == ComposeOperator.Over && (!alpha || place == default))
        {
            if (place == default) { Tile(image, tile); return; }
            using Image rolled = tile.Clone();
            Transform.Roll(rolled, -(place.X % tile.Width), -(place.Y % tile.Height));
            Tile(image, rolled);
            return;
        }
        for (int y = 0; y < image.Height; y += tile.Height)
            for (int x = 0; x < image.Width; x += tile.Width)
                Compositor.Composite(image, tile, compose, true, (int)Math.Clamp((long)x + place.X, int.MinValue, int.MaxValue), (int)Math.Clamp((long)y + place.Y, int.MinValue, int.MaxValue));
    }

    /// <summary>Repeats the pixels of <paramref name="tile"/>, which must have the same channels.</summary>
    protected static void Tile(Image image, Image tile)
    {
        int step = tile.Stride;
        RowParallel.For(image.Height, image.Stride, y =>
        {
            ReadOnlySpan<float> s = tile.Row(y % tile.Height);
            for (Span<float> t = image.MutableRow(y); !t.IsEmpty; t = t[Math.Min(step, t.Length)..]) s[..Math.Min(step, t.Length)].CopyTo(t);
        });
    }
}

/// <summary>One colour (coders/xc.c), or transparent background (coders/null.c).</summary>
internal sealed class CanvasCoder : PseudoCoder
{
    public override IReadOnlyList<string> Formats { get; } = ["XC", "CANVAS", "NULL"];

    protected override Image Create(string specification, string format, int width, int height, MagickSettings settings)
    {
        PixelColor background = settings.Background ?? new ImageAttributes().Background;
        // The original gives null: an alpha channel, but only a background that has alpha itself makes it transparent.
        PixelColor color = format == "NULL" ? background with { Alpha = background.HasAlpha ? 0 : Quantum.Range, HasAlpha = true, Colorspace = Colorspace.sRGB }
            : specification.Length == 0 ? background : ColorParser.Parse(specification);
        // The one sample of a gray image is written for red, green and blue in turn. "gray (50%)" makes them differ.
        if (color.Colorspace is Colorspace.Gray or Colorspace.LinearGray) color = color with { Red = color.Blue, Green = color.Blue };
        Image image = NewImage(width, height, color.Colorspace, color.HasAlpha);
        Fill(image, color);
        return image;
    }

    public static void Fill(Image image, PixelColor color)
    {
        image.SetPixel(image.MutableRow(0), color);
        int n = image.Channels;
        Span<float> row = image.MutableRow(0);
        for (int done = n; done < row.Length; done *= 2) row[..Math.Min(done, row.Length - done)].CopyTo(row[done..]);
        RowParallel.For(image.Height - 1, image.Stride, y => image.Row(0).CopyTo(image.MutableRow(y + 1)));
    }
}

/// <summary>Linear and radial blends of two colours (coders/gradient.c, GradientImage() and DrawGradientImage()).</summary>
internal sealed class GradientCoder : PseudoCoder
{
    public override IReadOnlyList<string> Formats { get; } = ["GRADIENT", "RADIAL-GRADIENT"];

    protected override Image Create(string specification, string format, int width, int height, MagickSettings settings)
    {
        // The dash that separates the colours, outside of parentheses.
        int dash = 0;
        for (; dash < specification.Length && specification[dash] != '-'; dash++)
            if (specification[dash] == '(')
            {
                dash = specification.IndexOf(')', dash);
                if (dash < 0) { dash = specification.Length; break; }
            }
        string first = specification[..dash], last = dash < specification.Length ? specification[(dash + 1)..] : "";
        PixelColor start = ColorParser.Parse(first.Length == 0 ? "white" : first), stop = ColorParser.Parse(last.Length == 0 ? "black" : last);
        Image image = NewImage(width, height, start.Colorspace, start.HasAlpha || stop.HasAlpha);
        try
        {
            Vector v = new(image, format != "GRADIENT", settings);
            v.Draw(image, start, stop);
            return image;
        }
        catch { image.Dispose(); throw; }
    }

    /// <summary>Where the gradient runs, from the gradient:* defines.</summary>
    private sealed class Vector
    {
        private readonly bool _radial;
        private readonly double _x1, _y1, _x2, _y2, _centerX, _centerY, _radiusX, _radiusY, _angle;
        private readonly Rect _box;

        public Vector(Image image, bool radial, MagickSettings settings)
        {
            _radial = radial;
            double w = image.Width - 1.0, h = image.Height - 1.0;
            _box = new(0, 0, image.Width, image.Height);
            string? angle = settings.Option("gradient:angle"), direction = settings.Option("gradient:direction"),
                extent = settings.Option("gradient:extent"), vector = settings.Option("gradient:vector");
            if (settings.Option("gradient:bounding-box") is { } box) Geometry.ParseRect(box, ref _box);
            (_x2, _y2) = (w, h);
            if (direction is not null && OptionParser.TryEnum(direction, out Gravity gravity))
                (_x1, _y1, _x2, _y2) = gravity switch
                {
                    Gravity.NorthWest => (w, h, 0, 0),
                    Gravity.North => (0, h, 0, 0),
                    Gravity.NorthEast => (0, h, w, 0),
                    Gravity.West => (w, 0, 0, 0),
                    Gravity.East => (0, 0, w, 0),
                    Gravity.SouthWest => (w, 0, 0, h),
                    Gravity.South => (0, 0, 0, h),
                    _ => (0.0, 0.0, w, h),
                };
            if (angle is not null) _angle = OptionParser.Number(angle);
            if (vector is not null && OptionParser.Numbers(vector) is { Length: >= 4 } n) (_x1, _y1, _x2, _y2) = (n[0], n[1], n[2], n[3]);
            if (angle is null && direction is null && extent is null && vector is null && !radial && _y2 != 0) _x2 = 0;
            (_centerX, _centerY) = (_x2 / 2, _y2 / 2);
            if (settings.Option("gradient:center") is { } center && OptionParser.Numbers(center) is { Length: >= 2 } c) (_centerX, _centerY) = (c[0], c[1]);
            if (!radial && angle is not null)
            {
                (double sine, double cosine) = Math.SinCos(Math.PI * (_angle - 90) / 180);
                double distance = Math.Abs(w * cosine) + Math.Abs(h * sine);
                (_x1, _y1, _x2, _y2) = (0.5 * (w - distance * cosine), 0.5 * (h - distance * sine), 0.5 * (w + distance * cosine), 0.5 * (h + distance * sine));
            }
            _radiusX = _radiusY = Math.Max(w, h) / 2;
            switch (extent?.ToUpperInvariant())
            {
                case "DIAGONAL": _radiusX = _radiusY = Math.Sqrt(w * w + h * h) / 2; break;
                case "ELLIPSE": (_radiusX, _radiusY) = (w / 2, h / 2); break;
                case "MINIMUM": _radiusX = _radiusY = Math.Min(w, h) / 2; break;
            }
            if (settings.Option("gradient:radii") is { } radii && OptionParser.Numbers(radii) is { Length: >= 2 } r) (_radiusX, _radiusY) = (r[0], r[1]);
        }

        public void Draw(Image image, PixelColor start, PixelColor stop)
        {
            CanvasCoder.Fill(image, start with { Alpha = 0 });
            int left = Math.Max(_box.X, 0), right = (int)Math.Min((long)_box.X + _box.Width, image.Width), top = Math.Max(_box.Y, 0), bottom = (int)Math.Min((long)_box.Y + _box.Height, image.Height);
            if (!image.HasAlpha && (left > 0 || top > 0 || right < image.Width || bottom < image.Height)) CanvasCoder.Fill(image, start);
            if (right <= left || bottom <= top) return;
            double dx = _x2 - _x1, dy = _y2 - _y1, length = Math.Sqrt(dx * dx + dy * dy), scale = Quantum.SafeReciprocal(length);
            (double sine, double cosine) = Math.SinCos(Math.PI * _angle / 180);
            double rx = Quantum.SafeReciprocal(_radiusX), ry = Quantum.SafeReciprocal(_radiusY);
            double firstX = Math.Ceiling(_x1 - 0.5), firstY = Math.Ceiling(_y1 - 0.5);
            RowParallel.For(bottom - top, 4L * image.Stride, row =>
            {
                int y = top + row, n = image.Channels;
                Span<float> t = image.MutableRow(y).Slice(left * n, (right - left) * n);
                double offset = Offset(0, y), black = 0;
                // Without a horizontal component the whole row has one colour.
                if (!_radial && dx == 0)
                {
                    Blend(t[..n], offset, start, stop, image, ref black);
                    for (int done = n; done < t.Length; done *= 2) t[..Math.Min(done, t.Length - done)].CopyTo(t[done..]);
                    return;
                }
                for (int x = left; x < right; x++, t = t[n..])
                {
                    // The original keeps the previous offset at the very start of the vector.
                    if (x != firstX || y != firstY) offset = Offset(x, y);
                    Blend(t[..n], offset, start, stop, image, ref black);
                }
            });

            double Offset(int x, int y)
            {
                if (!_radial)
                {
                    double qx = x - _x1, qy = y - _y1;
                    return (dx * qx + dy * qy) * scale * scale;
                }
                double cx = x - _centerX, cy = y - _centerY, vx = (cx * cosine + cy * sine) * rx, vy = (cx * sine - cy * cosine) * ry;
                return Math.Sqrt(vx * vx + vy * vy);
            }
        }

        /// <summary>CompositePixelInfoBlend() of the stops, then CompositePixelInfoOver() the canvas, which is transparent or absent.</summary>
        /// <param name="black">Is only blended towards a CMYK colour, and stays as it was before otherwise.</param>
        private static void Blend(Span<float> t, double offset, in PixelColor start, in PixelColor stop, Image image, ref double black)
        {
            double b = offset < 0 ? 0 : offset >= 1 ? 1 : offset, a = 1 - b;
            double wa = a, wb = b;
            if (image.HasAlpha)
            {
                (wa, wb) = (Quantum.Scale * a * start.Alpha, Quantum.Scale * b * stop.Alpha);
                double sum = Math.Min(wa + wb, 1);
                t[^1] = (float)(Quantum.Range * sum);
                sum = sum == 0 ? 0 : 1 / sum;
                wa *= sum;
                wb *= sum;
            }
            // Of the three values written to the only channel the last one stays.
            if (image.ColorChannels == 1) { t[0] = (float)(wa * start.Blue + wb * stop.Blue); return; }
            t[0] = (float)(wa * start.Red + wb * stop.Red);
            t[1] = (float)(wa * start.Green + wb * stop.Green);
            t[2] = (float)(wa * start.Blue + wb * stop.Blue);
            if (image.ColorChannels != 4) return;
            if (offset < 0) black = start.Black;
            else if (offset >= 1) black = stop.Black;
            else if (stop.Colorspace == Colorspace.CMYK) black = wa * start.Black + wb * stop.Black;
            t[3] = (float)black;
        }
    }
}

/// <summary>Built-in patterns, tiled when there is a size (coders/pattern.c).</summary>
internal sealed class PatternCoder : PseudoCoder
{
    public override IReadOnlyList<string> Formats { get; } = ["PATTERN"];

    protected override Image Create(string specification, string format, int width, int height, MagickSettings settings)
    {
        byte[] file = Patterns.Find(specification) ?? throw new MagickException($"unrecognized pattern '{specification}'");
        Image pattern = ImageFile.Read(file)[0];
        if (settings.Size is null)
        {
            // It is read like a file, so -page places it.
            pattern.Attributes.Page = default;
            return pattern;
        }
        if (settings.IsVerbose) ImageFile.Announce(pattern, specification, 1, settings);
        using (pattern)
        using (Image rgb = CoderSupport.ToRgbCompatible(pattern))
        {
            // The canvas is the background, which the opaque pattern covers entirely.
            PixelColor background = settings.Background ?? new ImageAttributes().Background;
            Image image = NewImage(width, height, Colorspace.sRGB, background.HasAlpha);
            using Image tile = new(rgb.Width, rgb.Height, Colorspace.sRGB, background.HasAlpha);
            for (int y = 0; y < tile.Height; y++)
                for (int x = 0; x < tile.Width; x++) tile.SetPixel(tile.MutableRow(y)[(x * tile.Channels)..], rgb.GetPixel(x, y) with { Alpha = Quantum.Range });
            try
            {
                // Everywhere but under a plain copy the background can show.
                if (!IsPlain(settings)) CanvasCoder.Fill(image, background with { Colorspace = Colorspace.sRGB });
                Texture(image, tile, settings, settings.Option("tile-offset"), alpha: true);
                return image;
            }
            catch { image.Dispose(); throw; }
        }
    }
}

/// <summary>Any other image, repeated over the canvas (coders/tile.c).</summary>
internal sealed class TileCoder : PseudoCoder
{
    public override IReadOnlyList<string> Formats { get; } = ["TILE"];

    protected override Image Create(string specification, string format, int width, int height, MagickSettings settings)
    {
        if (width == 0 || height == 0) throw new MagickException("must specify image size");
        if (specification.Length == 0) throw new MagickException("must specify an image name");
        if (specification.StartsWith("tile:", StringComparison.OrdinalIgnoreCase)) throw new MagickException("nested tile images are not permitted");
        MagickSettings inner = settings.Clone();
        inner.Size = null;
        List<Image> tiles = ImageFile.ReadFile(specification, inner);
        try
        {
            Image image = NewImage(width, height, tiles[0].Colorspace, tiles[0].HasAlpha, clear: !IsPlain(settings));
            try
            {
                Texture(image, tiles[0], settings, tiles[0].Attributes.Format == "PATTERN" ? null : settings.Option("tile-offset"), tiles[0].HasAlpha);
                if (image.IsGray) image.Attributes.Type = ImageType.Grayscale;
                return image;
            }
            catch { image.Dispose(); throw; }
        }
        finally { foreach (Image t in tiles) t.Dispose(); }
    }
}
