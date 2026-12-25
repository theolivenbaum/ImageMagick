namespace MagickSharp.Operators;

public static partial class ImageLayers
{
    /// <summary>What happens to a frame before the next one is drawn, including two outcomes private to the optimizer.</summary>
    private enum Disposal
    {
        None = DisposeMethod.None, Background = DisposeMethod.Background, Previous = DisposeMethod.Previous,
        /// <summary>The frame repeats its predecessor and goes away.</summary>
        Delete,
        /// <summary>An extra copy of the frame follows, which clears pixels.</summary>
        Duplicate,
    }

    /// <summary>
    /// OptimizeLayerFrames(): crops coalesced frames to what changes, choosing the dispose method that needs the fewest
    /// pixels. With <paramref name="addFrames"/> extra frames may be inserted or dropped where that saves more.
    /// </summary>
    public static List<Image> OptimizeFrames(IReadOnlyList<Image> images, bool addFrames)
    {
        Rect page = images[0].Attributes.Page;
        foreach (Image i in images)
        {
            if (i.Width != images[0].Width || i.Height != images[0].Height) throw new MagickException("images are not the same size");
            if (i.Attributes.Page.X != 0 || i.Attributes.Page.Y != 0 || i.Attributes.Page.Width != page.Width || i.Attributes.Page.Height != page.Height)
                throw new MagickException("image pages are not coalesced");
        }
        // One spare entry, since an inserted frame writes ahead.
        Rect[] bounds = new Rect[images.Count * 2 + 1];
        Disposal[] disposals = new Disposal[images.Count * 2 + 1];
        Image previous = TransparentCanvas(images[0], images[0].Width, images[0].Height);
        disposals[0] = Disposal.None;
        bounds[0] = LayerBounds.Compare(previous, images[0], LayerDifference.Any);
        int n = 1;
        for (int k = 1; k < images.Count; k++)
        {
            Image current = images[k], before = images[k - 1];
            Image? duplicate = null, background = null;
            bounds[n] = LayerBounds.Compare(before, current, LayerDifference.Any);
            bool cleared = LayerBounds.IsCleared(before, current, bounds[n]);
            disposals[n - 1] = Disposal.None;
            if (bounds[n].X < 0)
            {
                if (addFrames && n >= 2)
                {
                    disposals[n - 1] = Disposal.Delete;
                    disposals[n] = Disposal.None;
                    bounds[n] = bounds[n - 1];
                    n++;
                    continue;
                }
            }
            else
            {
                // Would going back to the frame before the previous one help?
                Rect attempt = LayerBounds.Compare(previous, current, LayerDifference.Any);
                bool attemptClears = LayerBounds.IsCleared(previous, current, attempt);
                if ((!attemptClears && cleared) || Area(attempt) < Area(bounds[n]))
                {
                    cleared = attemptClears;
                    bounds[n] = attempt;
                    disposals[n - 1] = Disposal.Previous;
                }
                // Would an extra frame that clears pixels help?
                Rect extra = default;
                if (addFrames)
                {
                    duplicate = before.Clone();
                    MarkBackground(duplicate);
                    extra = LayerBounds.Compare(duplicate, current, LayerDifference.Clear);
                    LayerBounds.Clear(duplicate, extra);
                    attempt = LayerBounds.Compare(duplicate, current, LayerDifference.Any);
                    if (cleared || Area(extra) + Area(attempt) < Area(bounds[n]))
                    {
                        cleared = false;
                        bounds[n] = attempt;
                        disposals[n - 1] = Disposal.Duplicate;
                    }
                    else extra = default;
                }
                // Would clearing the previous frame, enlarged to cover all pixels to clear, help?
                background = before.Clone();
                MarkBackground(background);
                Rect erased = bounds[n - 1];
                LayerBounds.Clear(background, erased);
                attempt = LayerBounds.Compare(background, current, LayerDifference.Any);
                if (LayerBounds.IsCleared(background, current, attempt))
                {
                    attempt = LayerBounds.Compare(before, current, LayerDifference.Clear);
                    if (erased.X < 0) erased = attempt;
                    else
                    {
                        (erased.X, erased.Width) = Enlarge(erased.X, erased.Width, attempt.X, attempt.Width);
                        (erased.Y, erased.Height) = Enlarge(erased.Y, erased.Height, attempt.Y, attempt.Height);
                    }
                    LayerBounds.Clear(background, erased);
                    attempt = LayerBounds.Compare(background, current, LayerDifference.Overlay);
                }
                if (cleared || Area(erased) + Area(attempt) < Area(bounds[n - 1]) + Area(extra) + Area(bounds[n]))
                {
                    bounds[n - 1] = erased;
                    bounds[n] = attempt;
                    disposals[n - 1] = Disposal.Background;
                }
                if (disposals[n - 1] == Disposal.Duplicate)
                {
                    background.Dispose();
                    previous.Dispose();
                    previous = duplicate!;
                    bounds[n + 1] = bounds[n];
                    bounds[n] = extra;
                    disposals[n] = Disposal.Background;
                    n++;
                    disposals[n] = disposals[n - 1];
                    n++;
                    continue;
                }
            }
            duplicate?.Dispose();
            if (disposals[n - 1] == Disposal.Background)
            {
                previous.Dispose();
                previous = background!;
            }
            else
            {
                background?.Dispose();
                if (disposals[n - 1] == Disposal.None)
                {
                    previous.Dispose();
                    previous = before.Clone();
                }
            }
            disposals[n] = disposals[n - 1];
            n++;
        }
        previous.Dispose();

        List<Image> result = [];
        for (int i = 0, k = 0; k < images.Count; i++)
        {
            using Image frame = images[k].Clone();
            MarkBackground(frame);
            if (disposals[i] == Disposal.Delete)
            {
                long duration = 0;
                for (; disposals[i] == Disposal.Delete; i++) duration += Milliseconds(images[k++]);
                duration += Milliseconds(images[k]);
                frame.Attributes.TicksPerSecond = 100;
                frame.Attributes.Delay = (int)(duration * 100 / 1000);
            }
            Image part = Cropper.Crop(frame, bounds[i]);
            if (disposals[i] == Disposal.Duplicate)
            {
                part.Attributes.Delay = 0;
                part.Attributes.Dispose = DisposeMethod.None;
            }
            else
            {
                part.Attributes.Dispose = (DisposeMethod)disposals[i];
                k++;
            }
            result.Add(part);
        }
        return result;
    }

    private static long Area(Rect r) => (long)r.Width * r.Height;

    /// <summary>Extends one axis of an area so that it covers another.</summary>
    private static (int Start, int Length) Enlarge(int start, int length, int other, int otherLength)
        => other < start ? (other, Math.Max(length + start - other, otherLength))
            : (start, Math.Max(length, otherLength + other - start));
}
