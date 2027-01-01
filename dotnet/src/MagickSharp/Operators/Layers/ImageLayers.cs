namespace MagickSharp.Operators;

/// <summary>Methods for merging an image list into one canvas.</summary>
public enum MergeMethod { Merge, Flatten, Mosaic, TrimBounds }

/// <summary>Port of MagickCore/layer.c: operations on animation frames and layered images. Inputs are not consumed.</summary>
public static partial class ImageLayers
{
    /// <summary>CoalesceImages(): plays the animation, giving every frame the full canvas.</summary>
    public static List<Image> Coalesce(IReadOnlyList<Image> images)
    {
        Image first = images[0];
        Rect canvas = first.Attributes.Page;
        if (canvas.Width == 0) canvas.Width = first.Width + Math.Max(canvas.X, 0);
        if (canvas.Height == 0) canvas.Height = first.Height + Math.Max(canvas.Y, 0);
        canvas.X = canvas.Y = 0;

        Image current = TransparentCanvas(first, canvas.Width, canvas.Height);
        if (!first.HasAlpha) current.RemoveAlphaChannel();
        current.Attributes.Page = canvas;
        current.Attributes.Dispose = DisposeMethod.None;
        Image kept = current.Clone();
        Compositor.Composite(current, first, ComposeOperator.Copy, true, first.Attributes.Page.X, first.Attributes.Page.Y);
        current.Attributes.Type = ImageType.Undefined;
        List<Image> result = [current];
        for (int i = 1; i < images.Count; i++)
        {
            Image next = images[i], before = images[i - 1], previous = current;
            Rect bounds = Clip(before, current.Width, current.Height);
            if (before.Attributes.Dispose != DisposeMethod.Previous)
            {
                kept.Dispose();
                kept = current.Clone();
            }
            if (before.Attributes.Dispose == DisposeMethod.Background) LayerBounds.Clear(kept, bounds);
            current = kept.Clone();
            current.Attributes.Type = ImageType.Undefined;
            result.Add(current);
            ComposeOperator compose = next.HasAlpha ? ComposeOperator.Over : ComposeOperator.Copy;
            if (next.Attributes.Properties.TryGetValue("webp:mux-blend", out string? blend))
            {
                compose = blend.Equals("AtopBackgroundAlphaBlend", StringComparison.OrdinalIgnoreCase)
                    ? ComposeOperator.Over : ComposeOperator.Copy;
                if (compose == ComposeOperator.Copy && next.Blends) AlphaChannel.Require(current);
            }
            Compositor.Composite(current, next, compose, true, next.Attributes.Page.X, next.Attributes.Page.Y);
            CopyMetadata(next, current);
            current.Attributes.Page = previous.Attributes.Page;
            current.Attributes.Dispose = LayerBounds.IsCleared(previous, current, bounds) ? DisposeMethod.Background : DisposeMethod.None;
            previous.Attributes.Dispose = current.Attributes.Dispose;
        }
        kept.Dispose();
        return result;
    }

    /// <summary>DisposeImages(): the canvas as it looks after each frame's dispose method was applied.</summary>
    public static List<Image> DisposeFrames(IReadOnlyList<Image> images)
    {
        Image kept = PageCanvas(images[0]);
        List<Image> result = [];
        foreach (Image next in images)
        {
            Play(ref kept, next);
            Image frame = kept.Clone();
            CopyMetadata(next, frame);
            frame.Attributes.Page = frame.Attributes.Page with { X = 0, Y = 0 };
            result.Add(frame);
        }
        kept.Dispose();
        return result;
    }

    /// <summary>CompareImagesLayers(): the first frame, then the changed part of each later one.</summary>
    internal static List<Image> Compare(IReadOnlyList<Image> images, LayerDifference kind)
    {
        Image canvas = PageCanvas(images[0]);
        Compositor.Composite(canvas, images[0], ComposeOperator.Copy, true, images[0].Attributes.Page.X, images[0].Attributes.Page.Y);
        List<Image> result = [images[0].Clone()];
        MarkBackground(result[0]);
        foreach (Image next in images.Skip(1))
        {
            using Image before = canvas.Clone();
            Compositor.Composite(canvas, next, ComposeOperator.Copy, true, next.Attributes.Page.X, next.Attributes.Page.Y);
            Rect bounds = LayerBounds.Compare(before, canvas, kind);
            if (bounds == LayerBounds.None) continue;
            using Image source = next.Clone();
            MarkBackground(source);
            result.Add(Cropper.Crop(source, bounds));
        }
        canvas.Dispose();
        return result;
    }

    /// <summary>OptimizeImageTransparency(): in place, hides pixels that repeat what is already on screen.</summary>
    public static void OptimizeTransparency(IReadOnlyList<Image> images)
    {
        Image kept = PageCanvas(images[0]);
        for (int i = 0; i < images.Count; i++)
        {
            if (i > 0)
            {
                Rect page = images[i].Attributes.Page;
                Compositor.Composite(images[i], kept, ComposeOperator.ChangeMask, true, -page.X, -page.Y);
            }
            Play(ref kept, images[i]);
        }
        kept.Dispose();
    }

    /// <summary>RemoveDuplicateLayers(): drops frames equal to their successor, adding up the delays.</summary>
    public static List<Image> RemoveDuplicates(IReadOnlyList<Image> images)
    {
        List<Image> result = [];
        for (int i = 0; i < images.Count; i++)
        {
            Image image = images[i];
            if (i + 1 < images.Count)
            {
                Image next = images[i + 1];
                Rect p = image.Attributes.Page, q = next.Attributes.Page;
                if (image.Width == next.Width && image.Height == next.Height && p.X == q.X && p.Y == q.Y
                    && LayerBounds.Compare(image, next, LayerDifference.Any) == LayerBounds.None)
                {
                    long duration = Milliseconds(image) + Milliseconds(next);
                    next.Attributes.TicksPerSecond = 100;
                    next.Attributes.Delay = (int)(duration * 100 / 1000);
                    next.Attributes.Iterations = image.Attributes.Iterations;
                    continue;
                }
            }
            result.Add(image);
        }
        return result;
    }

    /// <summary>RemoveZeroDelayLayers(): keeps the list as it is when no frame has a delay.</summary>
    public static List<Image> RemoveZeroDelay(IReadOnlyList<Image> images)
    {
        List<Image> kept = [.. images.Where(i => i.Attributes.Delay != 0)];
        return kept.Count == 0 ? [.. images] : kept;
    }

    /// <summary>
    /// CompositeLayers(): composites two lists pairwise; a list of one is combined with every image of the other.
    /// Changes <paramref name="destination"/> and returns the resulting list.
    /// </summary>
    public static List<Image> Composite(IReadOnlyList<Image> destination, ComposeOperator compose, IReadOnlyList<Image> source, int x, int y)
    {
        List<Image> result = [.. destination];
        if (source.Count == 1)
        {
            foreach (Image image in result) Overlay(image, source[0]);
        }
        else if (destination.Count == 1)
        {
            using Image original = destination[0].Clone();
            MarkBackground(original);
            for (int i = 0; i < source.Count; i++)
            {
                if (i > 0) result.Add(original.Clone());
                Overlay(result[i], source[i]);
                result[i].Attributes.Delay = source[i].Attributes.Delay;
                result[i].Attributes.Iterations = source[i].Attributes.Iterations;
            }
        }
        else
        {
            for (int i = 0; i < Math.Min(destination.Count, source.Count); i++) Overlay(result[i], source[i]);
        }
        return result;

        void Overlay(Image image, Image layer)
        {
            Rect p = image.Attributes.Page, q = layer.Attributes.Page;
            bool outside = Compositor.IsTrue(layer.Attributes.Artifacts.GetValueOrDefault("compose:outside-overlay"));
            Compositor.Composite(image, layer, compose, !outside, x + q.X - p.X, y + q.Y - p.Y);
        }
    }

    /// <summary>
    /// MergeImageLayers(): draws all images on one canvas of the background colour, each with its own compose method.
    /// For <see cref="MergeMethod.TrimBounds"/> the pages are changed in place instead and the result is null.
    /// </summary>
    public static Image? Merge(IReadOnlyList<Image> images, MergeMethod method)
    {
        Image first = images[0];
        Rect page = first.Attributes.Page;
        int width = first.Width, height = first.Height;
        if (method is MergeMethod.Merge or MergeMethod.TrimBounds)
        {
            foreach (Image next in images.Skip(1))
            {
                Rect p = next.Attributes.Page;
                if (page.X > p.X) { width += page.X - p.X; page.X = p.X; }
                if (page.Y > p.Y) { height += page.Y - p.Y; page.Y = p.Y; }
                width = Math.Max(width, p.X + next.Width - page.X);
                height = Math.Max(height, p.Y + next.Height - page.Y);
            }
        }
        else
        {
            if (page.Width > 0) width = page.Width;
            if (page.Height > 0) height = page.Height;
            if (method == MergeMethod.Mosaic)
            {
                foreach (Image next in images)
                {
                    width = Math.Max(width, next.Attributes.Page.X + next.Width);
                    height = Math.Max(height, next.Attributes.Page.Y + next.Height);
                }
                (page.Width, page.Height) = (width, height);
            }
            page.X = page.Y = 0;
        }
        if (page.Width == 0) page.Width = width + Math.Max(page.X, 0);
        if (page.Height == 0) page.Height = height + Math.Max(page.Y, 0);
        if (method == MergeMethod.TrimBounds)
        {
            foreach (Image next in images)
            {
                Rect p = next.Attributes.Page;
                next.Attributes.Page = new(p.X - page.X, p.Y - page.Y, width, height);
            }
            return null;
        }
        Image canvas = Canvas.Create(first, width, height, first.Attributes.Background with { HasAlpha = true });
        canvas.Attributes.Page = page;
        canvas.Attributes.Dispose = DisposeMethod.Undefined;
        canvas.Attributes.Type = ImageType.Undefined;
        foreach (Image next in images)
        {
            Rect p = next.Attributes.Page;
            Compositor.Composite(canvas, next, ComposeOperators.Parse(next.Attributes.Compose), true, p.X - page.X, p.Y - page.Y);
        }
        return canvas;
    }

    /// <summary>Draws a frame on the canvas and applies its dispose method.</summary>
    private static void Play(ref Image canvas, Image frame)
    {
        Image current = canvas.Clone();
        Compositor.Composite(current, frame, frame.HasAlpha ? ComposeOperator.Over : ComposeOperator.Copy, true,
            frame.Attributes.Page.X, frame.Attributes.Page.Y);
        if (frame.Attributes.Dispose == DisposeMethod.Background) LayerBounds.Clear(current, Clip(frame, current.Width, current.Height));
        if (frame.Attributes.Dispose == DisposeMethod.Previous)
        {
            current.Dispose();
            return;
        }
        canvas.Dispose();
        canvas = current;
    }

    /// <summary>The frame's area on a canvas.</summary>
    private static Rect Clip(Image frame, int width, int height)
    {
        Rect b = frame.Attributes.Page with { Width = frame.Width, Height = frame.Height };
        if (b.X < 0) { b.Width += b.X; b.X = 0; }
        if (b.X + b.Width > width) b.Width = width - b.X;
        if (b.Y < 0) { b.Height += b.Y; b.Y = 0; }
        if (b.Y + b.Height > height) b.Height = height - b.Y;
        return b;
    }

    /// <summary>A transparent canvas of the image's page size, or of the image size when it has no page.</summary>
    private static Image PageCanvas(Image image)
    {
        Rect page = image.Attributes.Page;
        if ((page.Width == 0 || page.Height == 0) && image.IsMasked) return MaskedCanvas(image);
        Image canvas = page.Width == 0 || page.Height == 0 ? TransparentCanvas(image, image.Width, image.Height)
            : TransparentCanvas(image, page.Width, page.Height);
        canvas.Attributes.Page = page with { X = 0, Y = 0 };
        canvas.Attributes.Dispose = DisposeMethod.None;
        return canvas;
    }

    /// <summary>
    /// Asked for a clone of 0x0 pixels the original makes one of the same size, but then with masks. They act on the
    /// background and are empty after that.
    /// </summary>
    private static Image MaskedCanvas(Image image)
    {
        PixelColor background = image.Attributes.Background with { Alpha = 0, HasAlpha = true };
        Image canvas = image.Clone();
        AlphaChannel.Require(canvas);
        if (canvas.IsGray && !background.IsGray) ColorspaceTransform.Convert(canvas, Colorspace.sRGB);
        canvas.Attributes.Background = background;
        canvas.Attributes.Page = image.Attributes.Page with { X = 0, Y = 0 };
        canvas.Attributes.Dispose = DisposeMethod.None;
        canvas.Attributes.StorageClass = StorageClass.Direct;
        Canvas.Fill(canvas, background);
        canvas.LoseMaskSamples();
        return canvas;
    }

    private static Image TransparentCanvas(Image image, int width, int height)
        => Canvas.Create(image, width, height, image.Attributes.Background with { Alpha = 0, HasAlpha = true });

    /// <summary>Frames made here get a background colour with an alpha channel, which later operators can see.</summary>
    private static void MarkBackground(Image image) => image.Attributes.Background = image.Attributes.Background with { HasAlpha = true };

    /// <summary>CloneImageProfiles(), CloneImageProperties() and CloneImageArtifacts().</summary>
    private static void CopyMetadata(Image from, Image to)
    {
        ImageAttributes f = from.Attributes, t = to.Attributes;
        (t.FileName, t.SourceName, t.Endian) = (f.FileName, f.SourceName, f.Endian);
        (t.Quality, t.Depth, t.Gamma, t.Units, t.ResolutionX, t.ResolutionY) =
            (f.Quality, f.Depth, f.Gamma, f.Units, f.ResolutionX, f.ResolutionY);
        (t.Compression, t.Chromaticity, t.RenderingIntent) = (f.Compression, f.Chromaticity, f.RenderingIntent);
        (t.Background, t.BorderColor, t.MatteColor, t.TransparentColor) = (f.Background, f.BorderColor, f.MatteColor, f.TransparentColor);
        (t.Filter, t.Fuzz, t.Intensity, t.Interlace, t.Interpolate, t.Gravity, t.Compose, t.Orientation) =
            (f.Filter, f.Fuzz, f.Intensity, f.Interlace, f.Interpolate, f.Gravity, f.Compose, f.Orientation);
        (t.Page, t.Scene, t.Dispose, t.Delay, t.TicksPerSecond, t.Iterations) =
            (f.Page, f.Scene, f.Dispose, f.Delay, f.TicksPerSecond, f.Iterations);
        foreach ((string k, byte[] v) in f.Profiles) t.Profiles[k] = v;
        t.Properties.Clear();
        foreach ((string k, string v) in f.Properties) t.Properties[k] = v;
        if (f.Artifacts.Count > 0) t.Artifacts.Clear();
        foreach ((string k, string v) in f.Artifacts) t.Artifacts[k] = v;
    }

    private static long Milliseconds(Image image)
        => (long)(1000.0 * image.Attributes.Delay * Quantum.SafeReciprocal(image.Attributes.TicksPerSecond));
}
